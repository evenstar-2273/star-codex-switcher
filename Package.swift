// swift-tools-version: 6.2

import PackageDescription

let package = Package(
    name: "CodexAccountSwitcher",
    products: [
        .library(name: "SwitcherCore", targets: ["SwitcherCore"]),
        .executable(name: "SwitcherHost", targets: ["SwitcherHost"]),
    ],
    targets: [
        .target(name: "SwitcherPlatform", linkerSettings: [
            .linkedLibrary("advapi32", .when(platforms: [.windows])),
            .linkedLibrary("ole32", .when(platforms: [.windows])),
            .linkedLibrary("bcrypt", .when(platforms: [.windows])),
        ]),
        .target(name: "SwitcherCore", dependencies: [
            .target(name: "SwitcherPlatform", condition: .when(platforms: [.windows])),
        ]),
        .executableTarget(name: "SwitcherHost", dependencies: ["SwitcherCore"]),
        .testTarget(name: "SwitcherCoreTests", dependencies: ["SwitcherCore"]),
    ]
)

#if os(macOS)
package.platforms = [.macOS(.v15)]
package.dependencies.append(.package(url: "https://github.com/sparkle-project/Sparkle", exact: "2.9.6"))
package.products.append(.executable(name: "StarCodexSwitcher", targets: ["StarCodexSwitcher"]))
package.targets.append(.executableTarget(name: "StarCodexSwitcher", dependencies: [.product(name: "Sparkle", package: "Sparkle")], path: "macos/App"))
package.targets.append(.testTarget(name: "MacAppTests", dependencies: ["StarCodexSwitcher"], path: "macos/Tests"))
#endif
