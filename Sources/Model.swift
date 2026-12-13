import AVFoundation
import CoreAudio
import SwiftUI

@MainActor
final class Model: ObservableObject {
  enum Phase: Equatable {
    case off, starting, calibrating, synced(Calibration.Result), failed(String)

    static func == (a: Phase, b: Phase) -> Bool {
      switch (a, b) {
      case (.off, .off), (.starting, .starting), (.calibrating, .calibrating): true
      case let (.synced(x), .synced(y)): x.offsetMs == y.offsetMs
      case let (.failed(x), .failed(y)): x == y
      default: false
      }
    }
  }

  @Published private(set) var speakers: [Speaker] = []
  @Published private(set) var phase = Phase.off
  /// Manual correction added to the measured offset in milliseconds.
  @Published var fineTuneMs = 0.0 { didSet { applyDelays() } }
  @Published var volume: Float = 0.5 { didSet { pair?.forEach { $0.setVolume(volume) } } }

  @Published private(set) var isOn = false
  @Published private(set) var measuredMs = 0.0

  private let router = Router()
  private var deviceListener: AudioObjectPropertyListenerBlock?

  var pair: [Speaker]? { speakers.count >= 2 ? Array(speakers.prefix(2)) : nil }
  var isSynced: Bool { if case .synced = phase { true } else { false } }
  /// How long each speaker waits; only the one that plays earlier waits.
  var delaysMs: (first: Double, second: Double) {
    let total = measuredMs + fineTuneMs
    return (max(total, 0), max(-total, 0))
  }

  init() {
    refreshSpeakers()
    let listener: AudioObjectPropertyListenerBlock = { [weak self] _, _ in
      Task { @MainActor in self?.refreshSpeakers() }
    }
    deviceListener = listener
    var address = HAL.address(kAudioHardwarePropertyDevices)
    AudioObjectAddPropertyListenerBlock(AudioObjectID(kAudioObjectSystemObject), &address, .main, listener)
  }

  #if DEBUG
  /// Fixed state for rendering screenshots without speakers.
  init(preview speakers: [Speaker], phase: Phase, measuredMs: Double = 0) {
    self.speakers = speakers
    self.phase = phase
    self.isOn = phase != .off
    self.measuredMs = measuredMs
  }
  #endif

  func refreshSpeakers() {
    let found = Speaker.bluetooth()
    guard found != speakers else { return }
    speakers = found
    if let pair { volume = pair[0].volume }
    if isOn, pair == nil { turnOff() }
  }

  func turnOn() {
    guard let pair else { return }
    // Any app recording from a speaker's microphone would drop it into call mode.
    let speakerInputs = Set(pair.compactMap { HAL.device(uid: $0.uid.replacingOccurrences(of: ":output", with: ":input")) })
    if speakerInputs.contains(HAL.defaultInput), let mic = Speaker.builtInMicrophone() { HAL.defaultInput = mic }
    pair.forEach { $0.useMusicMode(); $0.setVolume(volume) }
    // The speaker that reports the lower latency was the steadier clock in our tests.
    let clock = pair.min { $0.latency < $1.latency } ?? pair[0]
    do {
      try router.start(pair[0], pair[1], clock: clock)
    } catch {
      phase = .failed(error.localizedDescription)
      return
    }
    isOn = true
    phase = .starting
    applyDelays()
    Task { await calibrate() }
  }

  func turnOff() {
    router.stop()
    isOn = false
    phase = .off
  }

  func calibrate() async {
    guard router.isRunning else { return }
    guard await AVCaptureDevice.requestAccess(for: .audio) else {
      phase = .failed(String(localized: "Zum Abgleichen braucht die App das Mikrofon. Erlaube es unter Systemeinstellungen › Datenschutz › Mikrofon."))
      return
    }
    phase = .calibrating
    let attempts = 4
    let recorder = MicRecorder()
    guard await audioFlows(within: 20) else {
      phase = .failed(String(localized: "Die Boxen nehmen keinen Ton an. Schalte sie aus und wieder ein."))
      return
    }
    do { try recorder.start(seconds: 4 + Double(attempts) * (Calibration.duration + 25)) } catch {
      phase = .failed(String(localized: "Das Mikrofon lässt sich nicht starten."))
      return
    }
    // Measure at a fixed level so a quietly set volume doesn't hide the chirps from the microphone.
    let listening = pair ?? []
    listening.forEach { $0.setVolume(max(volume, 0.85)) }
    defer {
      _ = recorder.stop()
      listening.forEach { $0.setVolume(volume) }
    }
    // Starting the microphone briefly stalls the Bluetooth output, and the offset moves for a few seconds afterwards.
    try? await Task.sleep(for: .seconds(4))

    var outcome = Calibration.Outcome.notHeard
    for attempt in 1...attempts {
      guard router.isRunning else { return }
      let mark = recorder.count
      let signal = Calibration.stimulus(rate: router.sampleRate)
      router.play(first: signal.first, second: signal.second)
      try? await Task.sleep(for: .seconds(Calibration.duration))
      for _ in 0..<100 where router.isPlayingCalibration { try? await Task.sleep(for: .milliseconds(200)) }
      // The last chirp still travels through the Bluetooth latency.
      try? await Task.sleep(for: .seconds(1.5))
      let recording = recorder.samples(from: mark)
      let rate = recorder.sampleRate
      outcome = await Task.detached { Calibration.analyze(recording, rate: rate) }.value
      if case .measured = outcome { break }
      guard attempt < attempts else { break }
      try? await Task.sleep(for: .seconds(3))
    }
    guard router.isRunning else { return }

    switch outcome {
    case .measured(let result):
      measuredMs = result.offsetMs
      fineTuneMs = 0
      applyDelays()
      phase = .synced(result)
    case .drifting:
      phase = .failed(String(localized: "Die Boxen laufen noch auseinander. Warte eine Minute und gleich dann neu ab."))
    case .notHeard:
      phase = .failed(String(localized: "Das Mikrofon hat nicht beide Boxen gehört. Stell sie näher an den Mac oder dreh lauter und gleich neu ab."))
    }
  }

  /// Waits until the speakers have taken a second of audio.
  private func audioFlows(within seconds: Double) async -> Bool {
    let start = router.renderedFrames
    let needed = Int(router.sampleRate)
    for _ in 0..<Int(seconds * 5) {
      if router.renderedFrames - start >= needed { return true }
      try? await Task.sleep(for: .milliseconds(200))
    }
    return false
  }

  private func applyDelays() {
    router.setDelays(delaysMs.first, delaysMs.second)
  }
}
