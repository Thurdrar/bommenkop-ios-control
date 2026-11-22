// swift-tools-version: 5.9
import PackageDescription

let package = Package(
    name: "BommenkopCore",
    platforms: [.iOS(.v16), .macOS(.v13)],
    products: [.library(name: "BommenkopCore", targets: ["BommenkopCore"])],
    targets: [
        .target(name: "BommenkopCore"),
        .testTarget(name: "BommenkopCoreTests", dependencies: ["BommenkopCore"])
    ]
)
