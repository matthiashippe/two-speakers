import CoreAudio
import Foundation

/// State shared with the real-time IO thread. Plain memory, no locks: the main thread only writes
/// single word-sized values, and a calibration signal is fully written before `calibrationLength` is set.
final class IOState {
  let ringFrames: Int
  let ring: UnsafeMutablePointer<Float>
  var writePos = 0
  var delay = (0, 0)
  var calibration: (UnsafeMutablePointer<Float>, UnsafeMutablePointer<Float>)?
  var calibrationLength = 0
  var calibrationPos = 0
  var renderedFrames = 0
  let keepAwake: KeepAwakeTone

  init(sampleRate: Double) {
    keepAwake = KeepAwakeTone(sampleRate: sampleRate)
    ringFrames = Int(sampleRate * 3)
    ring = .allocate(capacity: ringFrames * 2)
    ring.initialize(repeating: 0, count: ringFrames * 2)
  }

  deinit {
    ring.deallocate()
    calibration?.0.deallocate()
    calibration?.1.deallocate()
  }
}

/// A quiet 20 Hz tone, below what small speakers can reproduce. Some speakers mute their amplifier during
/// silence and swallow the start of the next sound; a constant signal keeps them awake without hiss.
struct KeepAwakeTone {
  private let period: Int

  init(sampleRate: Double) { period = Int(sampleRate / 20) }

  func value(at frame: Int) -> Float {
    0.004 * sin(2 * .pi * Float(frame % period) / Float(period))
  }
}

enum RouterError: LocalizedError {
  case tap(OSStatus), aggregate(OSStatus), ioProc(OSStatus)
  var errorDescription: String? {
    switch self {
    case .tap(let s): String(localized: "Der Mac-Ton lässt sich nicht abgreifen (Fehler \(Int(s))).")
    case .aggregate(let s): String(localized: "Die Boxen lassen sich nicht zusammenschalten (Fehler \(Int(s))).")
    case .ioProc(let s): String(localized: "Die Wiedergabe startet nicht (Fehler \(Int(s))).")
    }
  }
}

/// Captures all system audio with a process tap and plays it on two speakers at once through a private
/// aggregate device, each speaker with its own delay.
final class Router {
  private var tap = AudioObjectID(kAudioObjectUnknown)
  private var aggregate = AudioObjectID(kAudioObjectUnknown)
  private var procID: AudioDeviceIOProcID?
  private var state: IOState?
  private(set) var sampleRate = 44100.0

  var isRunning: Bool { procID != nil }
  /// Grows only while the speakers actually take audio; Bluetooth speakers can take seconds to start.
  var renderedFrames: Int { state?.renderedFrames ?? 0 }
  var isPlayingCalibration: Bool { (state?.calibrationLength ?? 0) > 0 }

  /// `clock` must be one of the two speakers; the other one and the tap are resampled to it.
  func start(_ first: Speaker, _ second: Speaker, clock: Speaker) throws {
    stop()
    sampleRate = clock.sampleRate

    let description = CATapDescription(stereoGlobalTapButExcludeProcesses: [HAL.processObject(pid: getpid())].filter { $0 != 0 })
    description.uuid = UUID()
    description.name = "Zwei Boxen"
    description.isPrivate = true
    description.muteBehavior = .muted
    var status = AudioHardwareCreateProcessTap(description, &tap)
    guard status == noErr else { throw RouterError.tap(status) }

    let sub = { (speaker: Speaker) -> [String: Any] in
      [kAudioSubDeviceUIDKey: speaker.uid, kAudioSubDeviceDriftCompensationKey: speaker == clock ? 0 : 1]
    }
    let config: [String: Any] = [
      kAudioAggregateDeviceNameKey: "Zwei Boxen",
      kAudioAggregateDeviceUIDKey: "zwei-boxen-\(UUID().uuidString)",
      kAudioAggregateDeviceIsPrivateKey: true,
      kAudioAggregateDeviceMainSubDeviceKey: clock.uid,
      kAudioAggregateDeviceSubDeviceListKey: [sub(first), sub(second)],
      kAudioAggregateDeviceTapListKey: [[kAudioSubTapUIDKey: description.uuid.uuidString, kAudioSubTapDriftCompensationKey: true]],
    ]
    status = AudioHardwareCreateAggregateDevice(config as CFDictionary, &aggregate)
    guard status == noErr else { stop(); throw RouterError.aggregate(status) }
    HAL.set(aggregate, kAudioDevicePropertyNominalSampleRate, Float64(sampleRate))
    // Large buffers cost latency, which both speakers share, and protect against dropouts.
    HAL.set(aggregate, kAudioDevicePropertyBufferFrameSize, UInt32(1024))

    let state = IOState(sampleRate: sampleRate)
    self.state = state
    status = AudioDeviceCreateIOProcIDWithBlock(&procID, aggregate, nil) { _, input, _, output, _ in
      Router.render(state, UnsafeMutableAudioBufferListPointer(UnsafeMutablePointer(mutating: input)),
                    UnsafeMutableAudioBufferListPointer(output))
    }
    guard status == noErr, let procID else { stop(); throw RouterError.ioProc(status) }
    status = AudioDeviceStart(aggregate, procID)
    guard status == noErr else { stop(); throw RouterError.ioProc(status) }
  }

  func stop() {
    if let procID {
      AudioDeviceStop(aggregate, procID)
      AudioDeviceDestroyIOProcID(aggregate, procID)
    }
    procID = nil
    if aggregate != kAudioObjectUnknown { AudioHardwareDestroyAggregateDevice(aggregate) }
    if tap != kAudioObjectUnknown { AudioHardwareDestroyProcessTap(tap) }
    aggregate = AudioObjectID(kAudioObjectUnknown)
    tap = AudioObjectID(kAudioObjectUnknown)
    state = nil
  }

  /// Delays in milliseconds for the first and second speaker.
  func setDelays(_ first: Double, _ second: Double) {
    guard let state else { return }
    let limit = state.ringFrames - 4096
    state.delay = (min(Int((first * sampleRate / 1000).rounded()), limit), min(Int((second * sampleRate / 1000).rounded()), limit))
  }

  /// Plays one mono signal per speaker instead of the system audio, then returns to normal playback.
  func play(first: [Float], second: [Float]) {
    guard let state, state.calibrationLength == 0 else { return }
    let length = min(first.count, second.count)
    let a = UnsafeMutablePointer<Float>.allocate(capacity: length)
    let b = UnsafeMutablePointer<Float>.allocate(capacity: length)
    a.initialize(from: first, count: length)
    b.initialize(from: second, count: length)
    state.calibration?.0.deallocate()
    state.calibration?.1.deallocate()
    state.calibration = (a, b)
    state.calibrationPos = 0
    state.calibrationLength = length
  }

  private static func render(_ s: IOState, _ input: UnsafeMutableAudioBufferListPointer, _ output: UnsafeMutableAudioBufferListPointer) {
    var frames = 0
    if let first = input.first, let src = first.mData?.assumingMemoryBound(to: Float.self), first.mNumberChannels > 0 {
      let channels = Int(first.mNumberChannels)
      frames = Int(first.mDataByteSize) / (4 * channels)
      for f in 0..<frames {
        let p = (s.writePos + f) % s.ringFrames
        s.ring[p * 2] = src[f * channels]
        s.ring[p * 2 + 1] = src[f * channels + min(1, channels - 1)]
      }
    }

    let calibrating = s.calibrationLength > 0
    var produced = 0
    for (index, buffer) in output.enumerated() where index < 2 {
      guard let dst = buffer.mData?.assumingMemoryBound(to: Float.self), buffer.mNumberChannels > 0 else { continue }
      let channels = Int(buffer.mNumberChannels)
      let count = Int(buffer.mDataByteSize) / (4 * channels)
      produced = count
      let delay = index == 0 ? s.delay.0 : s.delay.1
      for f in 0..<count {
        let keepAwake = s.keepAwake.value(at: s.writePos + f)
        if calibrating, let signal = s.calibration {
          let pos = s.calibrationPos + f
          let sample = pos < s.calibrationLength ? (index == 0 ? signal.0[pos] : signal.1[pos]) : 0
          for c in 0..<channels { dst[f * channels + c] = sample + keepAwake }
        } else {
          let p = ((s.writePos + f - delay) % s.ringFrames + s.ringFrames) % s.ringFrames
          for c in 0..<channels { dst[f * channels + c] = s.ring[p * 2 + min(c, 1)] + keepAwake }
        }
      }
    }
    s.writePos = (s.writePos + (frames > 0 ? frames : produced)) % s.ringFrames
    s.renderedFrames += produced
    if calibrating {
      s.calibrationPos += produced
      if s.calibrationPos >= s.calibrationLength { s.calibrationLength = 0 }
    }
  }
}
