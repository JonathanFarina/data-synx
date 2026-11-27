import DataSynxAgentAPI
@testable import DataSynxKit
import Foundation
import GRPCCore
import GRPCNIOTransportHTTP2Posix
import Testing

/// Refuses calls without the agent's token, as the real agent's `IpcEndpoint` does.
struct TokenCheck: ServerInterceptor {
    let expected: @Sendable () -> String

    func intercept<Input: Sendable, Output: Sendable>(
        request: StreamingServerRequest<Input>,
        context: ServerContext,
        next: (StreamingServerRequest<Input>, ServerContext) async throws -> StreamingServerResponse<Output>
    ) async throws -> StreamingServerResponse<Output> {
        guard request.metadata[stringValues: "x-dsx-agent-token"].first(where: { _ in true }) == expected() else {
            return StreamingServerResponse(error: RPCError(code: .unauthenticated, message: ""))
        }
        return try await next(request, context)
    }
}

/// A fake agent on a real Unix socket in a fresh data folder, with the app's real connection to it.
final class Harness: @unchecked Sendable {
    let fake = FakeAgent()
    let folder: URL
    let location: AgentLocation
    let connection: AgentConnection
    private let server: GRPCServer<HTTP2ServerTransport.Posix>
    private let token: TokenBox

    static let now = Date(timeIntervalSince1970: 1_800_000_000)

    init(token: String = "test-token-1") async throws {
        // Short: a Unix socket's path is limited to 104 bytes.
        folder = URL(filePath: NSTemporaryDirectory()).appending(path: "dsx-\(UUID().uuidString.prefix(8))", directoryHint: .isDirectory)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        location = AgentLocation(dataDirectory: folder)
        let box = TokenBox(token)
        self.token = box
        try Data(token.utf8).write(to: URL(filePath: location.tokenPath))
        let transport = HTTP2ServerTransport.Posix(address: .unixDomainSocket(path: location.socketPath), transportSecurity: .plaintext)
        server = GRPCServer(transport: transport, services: [fake], interceptors: [TokenCheck { box.value }])
        let server = self.server
        Task.detached { try? await server.serve() }
        _ = try await transport.listeningAddress
        connection = try AgentConnection(location: location)
    }

    /// Writes a new token (as an agent restart does), and makes the server expect it.
    func rotateToken(_ new: String, writeFile: Bool = true) throws {
        token.value = new
        if writeFile { try Data(new.utf8).write(to: URL(filePath: location.tokenPath)) }
    }

    var client: AgentClient { connection.client }

    func stop() {
        fake.endStatusStreams()
        connection.close()
        server.beginGracefulShutdown()
        try? FileManager.default.removeItem(at: folder)
    }

    deinit { stop() }
}

final class TokenBox: @unchecked Sendable {
    private let lock = NSLock()
    private var current: String
    init(_ value: String) { current = value }
    var value: String {
        get { lock.withLock { current } }
        set { lock.withLock { current = newValue } }
    }
}

/// A desktop that records what it was asked to do.
@MainActor
final class RecordingDesktop: Desktop {
    var opened: [String] = []
    var revealed: [String] = []
    var urls: [String] = []
    var copied: [String] = []
    func open(path: String) { opened.append(path) }
    func reveal(path: String) { revealed.append(path) }
    func openURL(_ url: String) { urls.append(url) }
    func copy(_ text: String) { copied.append(text) }
}

/// Waits (up to 5 s) until `condition` holds.
@MainActor
func eventually(_ condition: @MainActor () -> Bool, _ comment: Comment = "condition never held", sourceLocation: SourceLocation = #_sourceLocation) async {
    for _ in 0..<500 {
        if condition() { return }
        try? await Task.sleep(for: .milliseconds(10))
    }
    Issue.record(comment, sourceLocation: sourceLocation)
}

// Builders for the messages the tests use most.

func setup(_ change: (inout Datasynx_Agent_V1_Setup) -> Void = { _ in }) -> Datasynx_Agent_V1_Setup {
    var s = Datasynx_Agent_V1_Setup()
    s.defaultFolder = "/Users/test/DataSynx"
    change(&s)
    return s
}

func agentStatus(_ state: SyncState, _ change: (inout AgentStatus) -> Void = { _ in }) -> AgentStatus {
    var s = AgentStatus()
    s.state = state
    s.syncRoot = "/Users/test/DataSynx"
    s.accountEmail = "you@example.com"
    change(&s)
    return s
}

func remoteFolder(_ name: String, id: UInt8, excluded: Bool = false, hasFolders: Bool = false) -> Datasynx_Agent_V1_RemoteFolder {
    var f = Datasynx_Agent_V1_RemoteFolder()
    f.nodeID = Data([id])
    f.name = name
    f.excluded = excluded
    f.hasFolders_p = hasFolders
    return f
}
