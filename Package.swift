// swift-tools-version:5.10
import PackageDescription

let package = Package(
  name: "TwoSpeakers",
  platforms: [.macOS("14.2")],
  targets: [
    .executableTarget(name: "TwoSpeakers", path: "Sources")
  ]
)
