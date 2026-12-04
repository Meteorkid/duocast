// swift-tools-version: 5.9
import PackageDescription

let package = Package(
    name: "DuoCast",
    // 14.2 是 Process Tap（AudioHardwareCreateProcessTap）的最低版本，
    // 系统音频采集靠它实现，低于这个版本无法做产品主路径。
    platforms: [.macOS("14.2")],
    targets: [
        // 无锁环形缓冲用 C11 原子实现：Swift 标准库在 14.2 上没有公开的原子类型，
        // 引第三方包会让离线构建多一个网络依赖，所以放一个纯 C target。
        .target(
            name: "DuoCastRing",
            path: "Sources/DuoCastRing",
            publicHeadersPath: "include"
        ),
        .executableTarget(
            name: "DuoCast",
            dependencies: ["DuoCastRing"],
            path: "Sources/DuoCast"
        ),
        .testTarget(
            name: "DuoCastTests",
            dependencies: ["DuoCast"],
            path: "Tests/DuoCastTests"
        )
    ]
)
