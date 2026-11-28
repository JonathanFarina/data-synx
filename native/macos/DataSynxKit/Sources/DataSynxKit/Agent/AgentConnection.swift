import DataSynxAgentAPI
import Foundation
import GRPCCore
import GRPCNIOTransportHTTP2Posix

/// The generated client for the agent's local API, over the Unix socket.
public typealias AgentClient = Datasynx_Agent_V1_AgentService.Client<HTTP2ClientTransport.Posix>

/// Where this user's background agent keeps its files and listens (D-61): its data folder, holding `agent.sock` and the
/// `agent-ipc-token` file. The app reads nothing else there except the `diagnostics` folder it writes crashes into.
public struct AgentLocation: Sendable, Equatable {
    public static let socketFileName = "agent.sock"
    public static let tokenFileName = "agent-ipc-token"

    public let dataDirectory: URL

    public init(dataDirectory: URL) {
        self.dataDirectory = dataDirectory
    }

    /// `~/Library/Application Support/DataSynx`: what `datasynx-agent` uses without `--data`. `DATASYNX_DATA` points the
    /// app at another agent's folder instead (development: a scratch agent, never the user's own).
    public static func forCurrentUser(environment: [String: String] = ProcessInfo.processInfo.environment) -> AgentLocation {
        if let data = environment["DATASYNX_DATA"], !data.isEmpty {
            return AgentLocation(dataDirectory: URL(filePath: data, directoryHint: .isDirectory))
        }
        let support = FileManager.default.homeDirectoryForCurrentUser
            .appending(path: "Library/Application Support/DataSynx", directoryHint: .isDirectory)
        return AgentLocation(dataDirectory: support)
    }

    public var socketPath: String { dataDirectory.appending(path: Self.socketFileName).path(percentEncoded: false) }
    public var tokenPath: String { dataDirectory.appending(path: Self.tokenFileName).path(percentEncoded: false) }

    /// The token the running agent wrote, or nil if it isn't running. Read again for every call, so an agent restart
    /// (which writes a new token) is picked up.
    public func readToken() -> String? {
        guard let data = FileManager.default.contents(atPath: tokenPath),
              let text = String(data: data, encoding: .utf8)?.trimmingCharacters(in: .whitespacesAndNewlines),
              !text.isEmpty else { return nil }
        return text
    }
}

/// Adds the agent's token to every call (`x-dsx-agent-token`), read from the token file each time.
struct AgentTokenInterceptor: ClientInterceptor {
    static let header = "x-dsx-agent-token"
    let location: AgentLocation

    func intercept<Input: Sendable, Output: Sendable>(
        request: StreamingClientRequest<Input>,
        context: ClientContext,
        next: (StreamingClientRequest<Input>, ClientContext) async throws -> StreamingClientResponse<Output>
    ) async throws -> StreamingClientResponse<Output> {
        var request = request
        request.metadata.replaceOrAddString(location.readToken() ?? "", forKey: Self.header)
        return try await next(request, context)
    }
}

/// The app's line to the background agent (GUARDRAILS G3.5, D-61, D-66): gRPC over the agent's Unix socket. The app has
/// no other way to the user's data.
public final class AgentConnection: Sendable {
    public let location: AgentLocation
    public let client: AgentClient
    private let grpc: GRPCClient<HTTP2ClientTransport.Posix>

    public init(location: AgentLocation) throws {
        self.location = location
        let transport = try HTTP2ClientTransport.Posix(
            target: .unixDomainSocket(path: location.socketPath),
            transportSecurity: .plaintext,
            config: .defaults { config in
                // The agent is local: retry a missing socket quickly while it starts.
                config.backoff = .init(initial: .milliseconds(250), max: .seconds(2), multiplier: 1.6, jitter: 0.2)
                // Not the socket's path (the default), which the agent's Kestrel refuses as a host: as the Avalonia app's
                // client does, "localhost".
                config.http2.authority = "localhost"
            }
        )
        let grpc = GRPCClient(transport: transport, interceptors: [AgentTokenInterceptor(location: location)])
        self.grpc = grpc
        self.client = AgentClient(wrapping: grpc)
        Task.detached { try? await grpc.runConnections() }
    }

    /// Whether the agent answers (within 5 seconds).
    public func isRunning() async -> Bool {
        guard location.readToken() != nil else { return false }
        var options = CallOptions.defaults
        options.timeout = .seconds(5)
        do {
            _ = try await client.getStatus(Datasynx_Agent_V1_GetStatusRequest(), options: options)
            return true
        } catch {
            return false
        }
    }

    /// Stops the connection (calls in flight finish).
    public func close() {
        grpc.beginGracefulShutdown()
    }

    deinit {
        grpc.beginGracefulShutdown()
    }
}

/// Starts the background agent when it isn't running (it normally starts at login).
public enum AgentLauncher {
    /// The agent's executable: `DATASYNX_AGENT`, else `datasynx-agent` beside the app's executable.
    public static func agentExecutable(environment: [String: String] = ProcessInfo.processInfo.environment,
                                       bundle: Bundle = .main) -> URL? {
        if let configured = environment["DATASYNX_AGENT"], !configured.isEmpty {
            return URL(filePath: configured)
        }
        guard let folder = bundle.executableURL?.deletingLastPathComponent() else { return nil }
        let agent = folder.appending(path: "datasynx-agent")
        return FileManager.default.isExecutableFile(atPath: agent.path(percentEncoded: false)) ? agent : nil
    }

    /// Whether a running agent should make way for the app's own (F-8.13): after the app is updated in place, the agent it
    /// started keeps running from the old files. Only for the bundled agent (a `DATASYNX_AGENT` override is a developer's
    /// own), and only when the versions differ. An agent too old to say (`""`) differs too.
    public static func needsRestart(runningVersion: String?, appVersion: String?, overridden: Bool) -> Bool {
        guard !overridden, let runningVersion, let appVersion, !appVersion.isEmpty else { return false }
        return runningVersion != appVersion
    }

    /// The app's version (`CFBundleShortVersionString`).
    public static func appVersion(bundle: Bundle = .main) -> String? {
        bundle.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String
    }

    /// Like `ensureRunning`, but first replaces a running agent of another version with the app's own: it asks the old one
    /// to stop (`Shutdown`), waits up to `stopTimeout` for it to go, then starts the bundled one. An agent too old to stop
    /// on request is left running (the next login starts the new one).
    public static func ensureCurrent(_ connection: AgentConnection,
                                     appVersion: String? = appVersion(),
                                     executable: URL? = agentExecutable(),
                                     overridden: Bool = ProcessInfo.processInfo.environment["DATASYNX_AGENT"]?.isEmpty == false,
                                     stopTimeout: Duration = .seconds(45),
                                     timeout: Duration = .seconds(20)) async -> Bool {
        guard await connection.isRunning() else {
            return await ensureRunning(connection, executable: executable, timeout: timeout)
        }
        let running = try? await connection.client.getSetup(Datasynx_Agent_V1_GetSetupRequest()).agentVersion
        guard needsRestart(runningVersion: running, appVersion: appVersion, overridden: overridden) else { return true }
        do {
            _ = try await connection.client.shutdown(Datasynx_Agent_V1_ShutdownRequest())
        } catch {
            return true // can't be stopped on request: keep using it
        }
        let clock = ContinuousClock()
        let deadline = clock.now + stopTimeout // a sync session takes a while to wind down
        while clock.now < deadline {
            try? await Task.sleep(for: .milliseconds(250))
            if await !connection.isRunning() {
                return await ensureRunning(connection, executable: executable, timeout: timeout)
            }
        }
        return await connection.isRunning() // it didn't stop: carry on with it
    }

    /// Starts `datasynx-agent serve --data <folder>` if the agent doesn't answer, then waits up to `timeout` for it.
    /// - Returns: whether it answers.
    public static func ensureRunning(_ connection: AgentConnection,
                                     executable: URL? = agentExecutable(),
                                     timeout: Duration = .seconds(20)) async -> Bool {
        if await connection.isRunning() { return true }
        guard let executable else { return false }
        let process = Process()
        process.executableURL = executable
        process.arguments = ["serve", "--data", connection.location.dataDirectory.path(percentEncoded: false)]
        process.standardInput = FileHandle.nullDevice
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        do {
            try process.run() // runs on its own; it outlives the app
        } catch {
            return false
        }
        let clock = ContinuousClock()
        let deadline = clock.now + timeout
        while clock.now < deadline {
            try? await Task.sleep(for: .milliseconds(500))
            if await connection.isRunning() { return true }
        }
        return false
    }
}
