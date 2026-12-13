#if DEBUG
import AppKit
import SwiftUI

/// Renders every screen state and the app icon as PNGs, for the README and for design reviews.
/// `snapshots.sh` runs it; started straight from a terminal the app is not active and buttons render gray.
@MainActor
enum Snapshots {
  static func render(to folder: URL) {
    NSApplication.shared.setActivationPolicy(.accessory)
    try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)

    let speakers = [Speaker(id: 0, uid: "a", name: "Soundcore 2"), Speaker(id: 0, uid: "b", name: "Soundcore 2")]
    let synced = Calibration.Result(offsetMs: -472.3, spreadMs: 0.4, pairs: 5)
    let states: [(String, Model)] = [
      ("no-speakers", Model(preview: [], phase: .off)),
      ("off", Model(preview: speakers, phase: .off)),
      ("calibrating", Model(preview: speakers, phase: .calibrating)),
      ("synced", Model(preview: speakers, phase: .synced(synced), measuredMs: synced.offsetMs)),
      ("failed", Model(preview: speakers, phase: .failed(String(localized: "Das Mikrofon hat nicht beide Boxen gehört. Stell sie näher an den Mac oder dreh lauter und gleich neu ab."))))
    ]
    for (appearance, suffix) in [(NSAppearance.Name.aqua, "light"), (.darkAqua, "dark")] {
      for (name, model) in states {
        let view = ContentView()
          .environmentObject(model)
          .background(Color(nsColor: .windowBackgroundColor))
        save(view, appearance: appearance, to: folder.appending(path: "\(name)-\(suffix).png"))
      }
    }

    // macOS icons leave a margin around the shape and cast a soft shadow.
    let icon = AppIcon()
      .frame(width: 824, height: 824)
      .compositingGroup()
      .shadow(color: .black.opacity(0.3), radius: 12, y: 8)
      .frame(width: 1024, height: 1024)
    let renderer = ImageRenderer(content: icon)
    renderer.scale = 1
    if let image = renderer.cgImage { write(NSBitmapImageRep(cgImage: image), to: folder.appending(path: "icon-1024.png")) }
  }

  private static func save(_ view: some View, appearance: NSAppearance.Name, to url: URL) {
    let host = NSHostingView(rootView: view)
    host.appearance = NSAppearance(named: appearance)
    host.setFrameSize(host.fittingSize)
    let window = KeyWindow(contentRect: host.frame, styleMask: .borderless, backing: .buffered, defer: false)
    window.appearance = host.appearance
    window.contentView = host
    window.setFrameOrigin(NSPoint(x: -10_000, y: -10_000))
    window.makeKeyAndOrderFront(nil)
    RunLoop.main.run(until: Date().addingTimeInterval(0.5))
    if let rep = host.bitmapImageRepForCachingDisplay(in: host.bounds) {
      host.cacheDisplay(in: host.bounds, to: rep)
      write(rep, to: url)
    }
    window.orderOut(nil)
  }

  private final class KeyWindow: NSWindow {
    override var canBecomeKey: Bool { true }
  }

  private static func write(_ rep: NSBitmapImageRep, to url: URL) {
    try? rep.representation(using: .png, properties: [:])?.write(to: url)
  }
}
#endif
