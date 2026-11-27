// swift-tools-version: 6.0
// DataSynxKit (F-8.18, D-66): the native macOS app's core. The agent's local API client and the screen models, with no
// SwiftUI in them, so `swift test` proves them without a window.
import PackageDescription

let package = Package(
    name: "DataSynxKit",
    platforms: [.macOS(.v15)],
    products: [
        .library(name: "DataSynxKit", targets: ["DataSynxKit"]),
    ],
    dependencies: [
        .package(url: "https://github.com/grpc/grpc-swift-2.git", exact: "2.4.4"),
        .package(url: "https://github.com/grpc/grpc-swift-nio-transport.git", exact: "2.13.3"),
        .package(url: "https://github.com/grpc/grpc-swift-protobuf.git", exact: "2.5.0"),
        .package(url: "https://github.com/apple/swift-protobuf.git", exact: "1.41.0"),
    ],
    targets: [
        // Generated from datasynx/agent/v1/agent.proto by generate-protos.sh (committed; CI checks it's current).
        .target(
            name: "DataSynxAgentAPI",
            dependencies: [
                .product(name: "GRPCCore", package: "grpc-swift-2"),
                .product(name: "GRPCProtobuf", package: "grpc-swift-protobuf"),
                .product(name: "SwiftProtobuf", package: "swift-protobuf"),
            ]
        ),
        .target(
            name: "DataSynxKit",
            dependencies: [
                "DataSynxAgentAPI",
                .product(name: "GRPCCore", package: "grpc-swift-2"),
                .product(name: "GRPCNIOTransportHTTP2Posix", package: "grpc-swift-nio-transport"),
            ]
        ),
        .testTarget(
            name: "DataSynxKitTests",
            dependencies: [
                "DataSynxKit",
                "DataSynxAgentAPI",
                .product(name: "GRPCCore", package: "grpc-swift-2"),
                .product(name: "GRPCNIOTransportHTTP2Posix", package: "grpc-swift-nio-transport"),
            ]
        ),
    ]
)
