import CoreAudio
import Foundation

/// Thin helpers around the Core Audio object property API.
enum HAL {
  static func address(
    _ selector: AudioObjectPropertySelector,
    _ scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal,
    _ element: AudioObjectPropertyElement = kAudioObjectPropertyElementMain
  ) -> AudioObjectPropertyAddress {
    AudioObjectPropertyAddress(mSelector: selector, mScope: scope, mElement: element)
  }

  static func get<T>(_ id: AudioObjectID, _ selector: AudioObjectPropertySelector,
                     scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal, default value: T) -> T {
    var address = address(selector, scope)
    var result = value
    var size = UInt32(MemoryLayout<T>.size)
    let status = withUnsafeMutablePointer(to: &result) { AudioObjectGetPropertyData(id, &address, 0, nil, &size, $0) }
    return status == noErr ? result : value
  }

  @discardableResult
  static func set<T>(_ id: AudioObjectID, _ selector: AudioObjectPropertySelector, _ value: T,
                     scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal,
                     element: AudioObjectPropertyElement = kAudioObjectPropertyElementMain) -> OSStatus {
    var address = address(selector, scope, element)
    var copy = value
    return withUnsafeMutablePointer(to: &copy) {
      AudioObjectSetPropertyData(id, &address, 0, nil, UInt32(MemoryLayout<T>.size), $0)
    }
  }

  static func string(_ id: AudioObjectID, _ selector: AudioObjectPropertySelector) -> String {
    var address = address(selector)
    var value: Unmanaged<CFString>?
    var size = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
    guard AudioObjectGetPropertyData(id, &address, 0, nil, &size, &value) == noErr, let value else { return "" }
    return value.takeRetainedValue() as String
  }

  static func deviceIDs() -> [AudioDeviceID] {
    var address = address(kAudioHardwarePropertyDevices)
    var size: UInt32 = 0
    let system = AudioObjectID(kAudioObjectSystemObject)
    guard AudioObjectGetPropertyDataSize(system, &address, 0, nil, &size) == noErr else { return [] }
    var ids = [AudioDeviceID](repeating: 0, count: Int(size) / MemoryLayout<AudioDeviceID>.size)
    guard AudioObjectGetPropertyData(system, &address, 0, nil, &size, &ids) == noErr else { return [] }
    return ids
  }

  static func device(uid: String) -> AudioDeviceID? {
    deviceIDs().first { string($0, kAudioDevicePropertyDeviceUID) == uid }
  }

  static func channelCount(_ id: AudioDeviceID, scope: AudioObjectPropertyScope) -> Int {
    var address = address(kAudioDevicePropertyStreamConfiguration, scope)
    var size: UInt32 = 0
    guard AudioObjectGetPropertyDataSize(id, &address, 0, nil, &size) == noErr, size > 0 else { return 0 }
    let raw = UnsafeMutableRawPointer.allocate(byteCount: Int(size), alignment: MemoryLayout<AudioBufferList>.alignment)
    defer { raw.deallocate() }
    guard AudioObjectGetPropertyData(id, &address, 0, nil, &size, raw) == noErr else { return 0 }
    let list = UnsafeMutableAudioBufferListPointer(raw.assumingMemoryBound(to: AudioBufferList.self))
    return list.reduce(0) { $0 + Int($1.mNumberChannels) }
  }

  static func transport(_ id: AudioDeviceID) -> UInt32 {
    get(id, kAudioDevicePropertyTransportType, default: UInt32(0))
  }

  static var defaultInput: AudioDeviceID {
    get { get(AudioObjectID(kAudioObjectSystemObject), kAudioHardwarePropertyDefaultInputDevice, default: AudioDeviceID(0)) }
    set { set(AudioObjectID(kAudioObjectSystemObject), kAudioHardwarePropertyDefaultInputDevice, newValue) }
  }

  static func processObject(pid: pid_t) -> AudioObjectID {
    var address = address(kAudioHardwarePropertyTranslatePIDToProcessObject)
    var pid = pid
    var object = AudioObjectID(kAudioObjectUnknown)
    var size = UInt32(MemoryLayout<AudioObjectID>.size)
    AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &address,
                               UInt32(MemoryLayout<pid_t>.size), &pid, &size, &object)
    return object
  }
}

struct Speaker: Identifiable, Hashable {
  let id: AudioDeviceID
  let uid: String
  let name: String

  var latency: UInt32 { HAL.get(id, kAudioDevicePropertyLatency, scope: kAudioObjectPropertyScopeOutput, default: UInt32(0)) }
  var sampleRate: Double { HAL.get(id, kAudioDevicePropertyNominalSampleRate, default: Float64(44100)) }

  /// Sets the speaker's own volume on every output element that has one (Bluetooth boxes use the channels).
  func setVolume(_ value: Float) {
    for element: UInt32 in 0...2 {
      var address = HAL.address(kAudioDevicePropertyVolumeScalar, kAudioObjectPropertyScopeOutput, element)
      if AudioObjectHasProperty(id, &address) {
        HAL.set(id, kAudioDevicePropertyVolumeScalar, Float32(value), scope: kAudioObjectPropertyScopeOutput, element: element)
      }
    }
  }

  var volume: Float {
    for element: UInt32 in 0...2 {
      var address = HAL.address(kAudioDevicePropertyVolumeScalar, kAudioObjectPropertyScopeOutput, element)
      guard AudioObjectHasProperty(id, &address) else { continue }
      var value: Float32 = 0
      var size = UInt32(MemoryLayout<Float32>.size)
      if AudioObjectGetPropertyData(id, &address, 0, nil, &size, &value) == noErr { return value }
    }
    return 0.5
  }

  static func bluetooth() -> [Speaker] {
    HAL.deviceIDs()
      .filter {
        let transport = HAL.transport($0)
        return (transport == kAudioDeviceTransportTypeBluetooth || transport == kAudioDeviceTransportTypeBluetoothLE)
          && HAL.channelCount($0, scope: kAudioObjectPropertyScopeOutput) > 0
      }
      .map { Speaker(id: $0, uid: HAL.string($0, kAudioDevicePropertyDeviceUID), name: HAL.string($0, kAudioObjectPropertyName)) }
      .sorted { $0.uid < $1.uid }
  }

  /// A Bluetooth speaker that has been used as a microphone stays in call mode (mono, 16 kHz, quiet).
  /// Asking for its highest sample rate switches it back to music mode.
  func useMusicMode() {
    var address = HAL.address(kAudioDevicePropertyAvailableNominalSampleRates)
    var size: UInt32 = 0
    guard AudioObjectGetPropertyDataSize(id, &address, 0, nil, &size) == noErr, size > 0 else { return }
    var ranges = [AudioValueRange](repeating: AudioValueRange(), count: Int(size) / MemoryLayout<AudioValueRange>.size)
    guard AudioObjectGetPropertyData(id, &address, 0, nil, &size, &ranges) == noErr,
          let best = ranges.map(\.mMaximum).max(), best > sampleRate else { return }
    HAL.set(id, kAudioDevicePropertyNominalSampleRate, Float64(best))
  }

  static func builtInMicrophone() -> AudioDeviceID? {
    HAL.deviceIDs().first {
      HAL.transport($0) == kAudioDeviceTransportTypeBuiltIn && HAL.channelCount($0, scope: kAudioObjectPropertyScopeInput) > 0
    }
  }
}
