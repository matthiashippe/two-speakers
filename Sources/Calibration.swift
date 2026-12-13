import Accelerate
import CoreAudio

/// Measures how much later the second speaker plays than the first: each speaker gets its own chirp
/// (rising for the first, falling for the second, one second apart), the built-in microphone records,
/// and cross-correlation finds each chirp's arrival.
enum Calibration {
  static let pairs = 5
  static let period = 2.0
  static let spacing = 1.0
  static let lead = 0.5
  static let chirpSeconds = 0.06
  static var duration: Double { lead + Double(pairs) * period }

  struct Result {
    /// Positive: the second speaker plays this many milliseconds later.
    let offsetMs: Double
    /// Largest deviation of a single pair from the mean.
    let spreadMs: Double
    let pairs: Int
  }

  enum Outcome {
    case measured(Result)
    /// The offset still moved during the measurement (Bluetooth settles for a while after a start).
    case drifting
    case notHeard
  }

  static func chirp(rising: Bool, rate: Double) -> [Float] {
    let n = Int(chirpSeconds * rate)
    let (f0, f1) = rising ? (300.0, 6000.0) : (6000.0, 300.0)
    let k = log(f1 / f0) / chirpSeconds
    return (0..<n).map { i in
      let t = Double(i) / rate
      let window = 0.5 - 0.5 * cos(2 * .pi * Double(i) / Double(n - 1))
      return Float(sin(2 * .pi * f0 * (exp(k * t) - 1) / k) * window)
    }
  }

  static func stimulus(rate: Double) -> (first: [Float], second: [Float]) {
    var first = [Float](repeating: 0, count: Int(duration * rate))
    var second = first
    let up = chirp(rising: true, rate: rate), down = chirp(rising: false, rate: rate)
    for i in 0..<pairs {
      let a = Int((lead + Double(i) * period) * rate), b = Int((lead + Double(i) * period + spacing) * rate)
      for j in up.indices { first[a + j] = 0.8 * up[j]; second[b + j] = 0.8 * down[j] }
    }
    return (first, second)
  }

  static func analyze(_ recording: [Float], rate: Double) -> Outcome {
    let up = correlate(recording, chirp(rising: true, rate: rate))
    let down = correlate(recording, chirp(rising: false, rate: rate))

    // The playback start is not known exactly, so take the strongest rising chirps anywhere in the recording.
    var search = up
    var starts: [Double] = []
    // Judge against the untouched correlation: once more than half of `search` is cleared, its own median is zero.
    let floor = up.sorted()[up.count / 2]
    while starts.count < pairs, let a = peak(search, 0, search.count, rate, floor: floor), a.quality > 8 {
      starts.append(a.time)
      let lo = max(0, Int((a.time - period * 0.75) * rate)), hi = min(search.count, Int((a.time + period * 0.75) * rate))
      for i in lo..<hi { search[i] = 0 }
    }

    // Real chirps sit on the fixed playback grid; loud room noise does not.
    let grid = starts.max { a, b in onGrid(a, starts) < onGrid(b, starts) } ?? 0
    let chirps = starts.filter { onGrid($0, [grid]) == 1 }

    var pairsFound: [(time: Double, offset: Double)] = []
    for start in chirps.sorted() {
      guard let a = peak(up, Int((start - 0.01) * rate), Int((start + 0.01) * rate), rate),
            let b = peak(down, Int((a.time + spacing - 0.9) * rate), Int((a.time + spacing + 0.9) * rate), rate),
            b.quality > 8 else { continue }
      pairsFound.append((a.time, (b.time - a.time - spacing) * 1000))
    }
    guard pairsFound.count >= 3 else { return .notHeard }

    let offsets = pairsFound.map(\.offset)
    let mean = offsets.reduce(0, +) / Double(offsets.count)
    let spread = offsets.map { abs($0 - mean) }.max() ?? 0
    guard spread < 1 else { return .drifting }
    return .measured(Result(offsetMs: mean, spreadMs: spread, pairs: offsets.count))
  }

  /// How many of `times` lie on the playback grid through `time` (multiples of `period`, within 20 ms).
  private static func onGrid(_ time: Double, _ times: [Double]) -> Int {
    times.filter { other in
      let steps = ((other - time) / period).rounded()
      return abs(other - time - steps * period) < 0.02
    }.count
  }

  /// Magnitude of the cross-correlation of `signal` with `template`, computed via FFT.
  static func correlate(_ signal: [Float], _ template: [Float]) -> [Float] {
    let count = signal.count + template.count
    let log2n = vDSP_Length(ceil(log2(Double(count))))
    let n = 1 << Int(log2n)
    guard let fft = vDSP.FFT(log2n: log2n, radix: .radix2, ofType: DSPSplitComplex.self) else { return [] }

    func spectrum(_ x: [Float]) -> ([Float], [Float]) {
      var padded = x + [Float](repeating: 0, count: n - x.count)
      var real = [Float](repeating: 0, count: n / 2), imag = real
      real.withUnsafeMutableBufferPointer { r in
        imag.withUnsafeMutableBufferPointer { i in
          var split = DSPSplitComplex(realp: r.baseAddress!, imagp: i.baseAddress!)
          padded.withUnsafeMutableBytes { $0.withMemoryRebound(to: DSPComplex.self) { vDSP_ctoz($0.baseAddress!, 2, &split, 1, vDSP_Length(n / 2)) } }
          fft.forward(input: split, output: &split)
        }
      }
      return (real, imag)
    }

    let (sr, si) = spectrum(signal), (tr, ti) = spectrum(template)
    // Packed real FFT: index 0 holds DC in real and Nyquist in imag; both multiply as plain reals.
    var pr = [Float](repeating: 0, count: n / 2), pi = pr
    pr[0] = sr[0] * tr[0]; pi[0] = si[0] * ti[0]
    for k in 1..<(n / 2) {
      pr[k] = sr[k] * tr[k] + si[k] * ti[k]
      pi[k] = si[k] * tr[k] - sr[k] * ti[k]
    }
    var out = [Float](repeating: 0, count: n)
    pr.withUnsafeMutableBufferPointer { r in
      pi.withUnsafeMutableBufferPointer { i in
        var split = DSPSplitComplex(realp: r.baseAddress!, imagp: i.baseAddress!)
        fft.inverse(input: split, output: &split)
        out.withUnsafeMutableBytes { $0.withMemoryRebound(to: DSPComplex.self) { vDSP_ztoc(&split, 1, $0.baseAddress!, 2, vDSP_Length(n / 2)) } }
      }
    }
    return vDSP.absolute(Array(out.prefix(signal.count - template.count)))
  }

  /// Strongest peak in [lo, hi) with parabolic interpolation, plus its height over the window's median.
  private static func peak(_ corr: [Float], _ lo: Int, _ hi: Int, _ rate: Double, floor: Float? = nil) -> (time: Double, quality: Float)? {
    let lo = max(1, lo), hi = min(corr.count - 1, hi)
    guard hi - lo > 2 else { return nil }
    let window = Array(corr[lo..<hi])
    var maxValue: Float = 0
    var maxIndex: vDSP_Length = 0
    vDSP_maxvi(window, 1, &maxValue, &maxIndex, vDSP_Length(window.count))
    let i = lo + Int(maxIndex)
    let (a, b, c) = (Double(corr[i - 1]), Double(corr[i]), Double(corr[i + 1]))
    let shift = a - 2 * b + c == 0 ? 0 : 0.5 * (a - c) / (a - 2 * b + c)
    let median = floor ?? window.sorted()[window.count / 2]
    return ((Double(i) + shift) / rate, median > 0 ? maxValue / median : 0)
  }
}

/// Records the built-in microphone, never a Bluetooth headset microphone (that would switch the speaker into call mode).
final class MicRecorder {
  private var device = AudioDeviceID(kAudioObjectUnknown)
  private var procID: AudioDeviceIOProcID?
  private var buffer: UnsafeMutablePointer<Float>?
  private var capacity = 0
  /// Number of samples recorded so far.
  private(set) var count = 0
  private(set) var sampleRate = 48000.0

  enum Failure: Error { case noMicrophone, start(OSStatus) }

  func start(seconds: Double) throws {
    guard let mic = Speaker.builtInMicrophone() else { throw Failure.noMicrophone }
    device = mic
    sampleRate = HAL.get(mic, kAudioDevicePropertyNominalSampleRate, default: Float64(48000))
    capacity = Int(seconds * sampleRate)
    count = 0
    let storage = UnsafeMutablePointer<Float>.allocate(capacity: capacity)
    buffer = storage
    let status = AudioDeviceCreateIOProcIDWithBlock(&procID, mic, nil) { [unowned self] _, input, _, _, _ in
      let list = UnsafeMutableAudioBufferListPointer(UnsafeMutablePointer(mutating: input))
      guard let first = list.first, let data = first.mData?.assumingMemoryBound(to: Float.self) else { return }
      let channels = Int(first.mNumberChannels)
      let frames = min(Int(first.mDataByteSize) / (4 * channels), capacity - count)
      for f in 0..<frames { storage[count + f] = data[f * channels] }
      count += frames
    }
    guard status == noErr, let procID else { throw Failure.start(status) }
    let started = AudioDeviceStart(mic, procID)
    guard started == noErr else { throw Failure.start(started) }
  }

  func samples(from start: Int) -> [Float] {
    guard let buffer, start < count else { return [] }
    return Array(UnsafeBufferPointer(start: buffer + start, count: count - start))
  }

  func stop() -> [Float] {
    if let procID {
      AudioDeviceStop(device, procID)
      AudioDeviceDestroyIOProcID(device, procID)
    }
    procID = nil
    defer { buffer?.deallocate(); buffer = nil }
    guard let buffer else { return [] }
    return Array(UnsafeBufferPointer(start: buffer, count: count))
  }
}
