import SwiftUI

@main
enum Main {
  @MainActor static func main() {
    #if DEBUG
    if let index = CommandLine.arguments.firstIndex(of: "--snapshots"), index + 1 < CommandLine.arguments.count {
      Snapshots.render(to: URL(fileURLWithPath: CommandLine.arguments[index + 1]))
      return
    }
    #endif
    TwoSpeakersApp.main()
  }
}

struct TwoSpeakersApp: App {
  @StateObject private var model = Model()

  var body: some Scene {
    Window("Two Speakers", id: "main") {
      ContentView()
        .environmentObject(model)
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.willTerminateNotification)) { _ in
          model.turnOff()
        }
    }
    .windowStyle(.hiddenTitleBar)
    .windowResizability(.contentSize)
  }
}

struct ContentView: View {
  @EnvironmentObject private var model: Model

  var body: some View {
    VStack(spacing: 24) {
      VStack(spacing: 10) {
        AppIcon().frame(width: 72, height: 72)
        Text("Two Speakers").font(.largeTitle.weight(.bold))
        Text("Plays your Mac's sound on two Bluetooth speakers at once.")
          .foregroundStyle(.secondary)
          .multilineTextAlignment(.center)
      }

      HStack(spacing: 10) {
        SpeakerCard(number: 1, speaker: model.speakers.first, delayMs: model.isSynced ? model.delaysMs.first : nil)
        SyncIndicator()
        SpeakerCard(number: 2, speaker: model.speakers.dropFirst().first, delayMs: model.isSynced ? model.delaysMs.second : nil)
      }

      if model.pair == nil {
        VStack(spacing: 12) {
          Text("Connect two Bluetooth speakers to your Mac.")
          Button("Open Bluetooth Settings") {
            NSWorkspace.shared.open(URL(string: "x-apple.systempreferences:com.apple.BluetoothSettings")!)
          }
          .controlSize(.large)
        }
      } else {
        PowerButton()
        StatusView()
        if model.isOn {
          Controls().transition(.opacity.combined(with: .move(edge: .top)))
        }
      }
    }
    .padding(.horizontal, 32)
    .padding(.top, 36)
    .padding(.bottom, 32)
    .frame(width: 520)
    .animation(.smooth, value: model.isOn)
    .animation(.smooth, value: model.phase)
  }
}

struct SpeakerCard: View {
  let number: Int
  let speaker: Speaker?
  /// Shown once the offset is measured; the speaker that plays earlier waits this long.
  let delayMs: Double?

  var body: some View {
    VStack(spacing: 6) {
      Image(systemName: "hifispeaker.fill")
        .font(.system(size: 36))
        .foregroundStyle(speaker == nil ? AnyShapeStyle(.tertiary) : AnyShapeStyle(Color.accentColor))
        .padding(.bottom, 4)
      Text("Speaker \(number)").font(.headline)
      Group {
        if let name = speaker?.name { Text(verbatim: name) } else { Text("not connected") }
      }
      .font(.subheadline)
      .foregroundStyle(.secondary)
      .lineLimit(1)

      let waits = (delayMs ?? 0) >= 0.05
      Text("waits \((delayMs ?? 0).formatted(.number.precision(.fractionLength(1)))) ms")
        .font(.caption.weight(.medium))
        .monospacedDigit()
        .padding(.horizontal, 8)
        .padding(.vertical, 3)
        .background(Color.accentColor.opacity(0.15), in: Capsule())
        .foregroundStyle(Color.accentColor)
        .opacity(waits ? 1 : 0)
        .accessibilityHidden(!waits)
    }
    .frame(maxWidth: .infinity)
    .padding(.vertical, 18)
    .background(.quaternary.opacity(speaker == nil ? 0.25 : 0.6), in: RoundedRectangle(cornerRadius: 16, style: .continuous))
    .overlay {
      if speaker == nil {
        RoundedRectangle(cornerRadius: 16, style: .continuous)
          .strokeBorder(.tertiary, style: StrokeStyle(lineWidth: 1, dash: [5, 4]))
      }
    }
    .accessibilityElement(children: .combine)
  }
}

/// Shows between the two cards whether the speakers are in sync.
struct SyncIndicator: View {
  @EnvironmentObject private var model: Model

  var body: some View {
    Group {
      switch model.phase {
      case .calibrating, .starting:
        Image(systemName: "waveform")
          .foregroundStyle(Color.accentColor)
          .symbolEffect(.variableColor.iterative)
      case .synced(let result):
        Image(systemName: "checkmark.circle.fill")
          .foregroundStyle(.green)
          .symbolEffect(.bounce, value: result.offsetMs)
      default:
        Image(systemName: "link").foregroundStyle(.tertiary)
      }
    }
    .font(.title2)
    .frame(width: 28)
    .accessibilityHidden(true)
  }
}

struct PowerButton: View {
  @EnvironmentObject private var model: Model

  var body: some View {
    if model.isOn {
      Button(action: model.turnOff) {
        Label("Turn Off", systemImage: "power").frame(maxWidth: .infinity)
      }
      .buttonStyle(.bordered)
      .controlSize(.extraLarge)
      .accessibilityIdentifier("power")
    } else {
      Button(action: model.turnOn) {
        Label("Turn On", systemImage: "power").frame(maxWidth: .infinity)
      }
      .buttonStyle(.borderedProminent)
      .controlSize(.extraLarge)
      .accessibilityIdentifier("power")
    }
  }
}

struct StatusView: View {
  @EnvironmentObject private var model: Model

  var body: some View {
    Group {
      switch model.phase {
      case .off:
        Text("Once you turn it on, the app measures the delay between the speakers by itself.")
          .foregroundStyle(.secondary)
      case .starting:
        Label { Text("Starting …") } icon: { ProgressView().controlSize(.small) }
      case .calibrating:
        Label { Text("Syncing the speakers. Please keep quiet for a moment.") } icon: { ProgressView().controlSize(.small) }
      case .synced(let result):
        VStack(spacing: 4) {
          Text("Both speakers play in sync").font(.title3.weight(.semibold))
          Text(Self.describe(result)).foregroundStyle(.secondary)
        }
      case .failed(let message):
        Label(message, systemImage: "exclamationmark.triangle.fill")
          .foregroundStyle(.orange)
      }
    }
    .multilineTextAlignment(.center)
    .frame(maxWidth: .infinity, minHeight: 48)
  }

  static func describe(_ result: Calibration.Result) -> String {
    let ms = abs(result.offsetMs).formatted(.number.precision(.fractionLength(1)))
    let (later, earlier) = result.offsetMs >= 0 ? (2, 1) : (1, 2)
    return String(localized: "Speaker \(later) was \(ms) ms behind. Speaker \(earlier) now waits just as long.")
  }
}

struct Controls: View {
  @EnvironmentObject private var model: Model

  var body: some View {
    VStack(alignment: .leading, spacing: 16) {
      Button {
        Task { await model.calibrate() }
      } label: {
        Label("Sync Again", systemImage: "waveform").frame(maxWidth: .infinity)
      }
      .controlSize(.large)
      .accessibilityIdentifier("calibrate")
      .disabled(model.phase == .calibrating || model.phase == .starting)

      Divider()

      VStack(alignment: .leading, spacing: 6) {
        HStack {
          Text("Fine-Tuning")
          Spacer()
          Text(verbatim: model.fineTuneMs.formatted(.number.precision(.fractionLength(1)).sign(strategy: .always())) + " ms")
            .monospacedDigit()
            .foregroundStyle(.secondary)
        }
        // A stepped Slider draws a tick for every step on macOS, so round in the binding instead.
        Slider(value: Binding(get: { model.fineTuneMs }, set: { model.fineTuneMs = ($0 * 2).rounded() / 2 }), in: -20...20)
        Text("Still hear an echo? Move the slider until it's gone.")
          .font(.caption)
          .foregroundStyle(.secondary)
      }

      Divider()

      VStack(alignment: .leading, spacing: 6) {
        Text("Volume")
        HStack {
          Image(systemName: "speaker.fill").foregroundStyle(.secondary)
          Slider(value: $model.volume, in: 0...1)
          Image(systemName: "speaker.wave.3.fill").foregroundStyle(.secondary)
        }
      }
    }
    .padding(20)
    .background(.quaternary.opacity(0.6), in: RoundedRectangle(cornerRadius: 16, style: .continuous))
  }
}
