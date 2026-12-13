import SwiftUI

/// The app icon as a vector view: the header shows it, and `--snapshots` renders the .icns from it.
struct AppIcon: View {
  private static let top = Color(red: 0.22, green: 0.55, blue: 1.0)
  private static let bottom = Color(red: 0.38, green: 0.27, blue: 0.93)

  var body: some View {
    GeometryReader { geometry in
      let s = min(geometry.size.width, geometry.size.height)
      ZStack {
        RoundedRectangle(cornerRadius: s * 0.225, style: .continuous)
          .fill(LinearGradient(colors: [Self.top, Self.bottom], startPoint: .top, endPoint: .bottom))
        Wave()
          .stroke(.white.opacity(0.55), style: StrokeStyle(lineWidth: s * 0.03, lineCap: .round))
          .frame(width: s * 0.5, height: s * 0.1)
          .offset(y: -s * 0.33)
        HStack(spacing: s * 0.08) {
          speaker(s)
          speaker(s)
        }
        .offset(y: s * 0.06)
      }
      .frame(width: s, height: s)
    }
    .aspectRatio(1, contentMode: .fit)
  }

  private func speaker(_ s: CGFloat) -> some View {
    RoundedRectangle(cornerRadius: s * 0.06, style: .continuous)
      .fill(.white)
      .frame(width: s * 0.28, height: s * 0.46)
      .overlay {
        VStack(spacing: s * 0.045) {
          Circle().fill(Self.top).frame(width: s * 0.075)
          Circle()
            .fill(LinearGradient(colors: [Self.top, Self.bottom], startPoint: .top, endPoint: .bottom))
            .frame(width: s * 0.18)
            .overlay(Circle().fill(.white.opacity(0.35)).frame(width: s * 0.06))
        }
      }
  }
}

/// One period of a sine wave across the frame.
private struct Wave: Shape {
  func path(in rect: CGRect) -> Path {
    Path { path in
      let steps = 48
      for step in 0...steps {
        let x = CGFloat(step) / CGFloat(steps)
        let point = CGPoint(x: rect.minX + x * rect.width, y: rect.midY - sin(x * 2 * .pi) * rect.height / 2)
        step == 0 ? path.move(to: point) : path.addLine(to: point)
      }
    }
  }
}
