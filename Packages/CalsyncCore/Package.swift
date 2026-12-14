// swift-tools-version: 6.2
import PackageDescription

let package = Package(
    name: "CalsyncCore",
    platforms: [.macOS(.v26), .iOS(.v26)],
    products: [
        .library(name: "CalsyncCore", targets: ["CalsyncCore"]),
    ],
    targets: [
        .target(name: "CalsyncCore"),
        .testTarget(name: "CalsyncCoreTests", dependencies: ["CalsyncCore"]),
    ]
)
