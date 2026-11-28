import DataSynxAgentAPI
@testable import DataSynxKit
import Foundation
import GRPCCore
import Testing

/// Against the real agent (`datasynx-agent serve`), started the way the app starts it. Set DATASYNX_TEST_AGENT to its
/// executable; native/macos/test.sh builds it and does (so do `make check` on a Mac and CI's macOS job).
@Suite("Wire: the real agent", .enabled(if: ProcessInfo.processInfo.environment["DATASYNX_TEST_AGENT"] != nil))
@MainActor
struct WireTests {
    let agent = URL(filePath: ProcessInfo.processInfo.environment["DATASYNX_TEST_AGENT"] ?? "/nonexistent")

    func withAgent(_ body: (AgentConnection) async throws -> Void) async throws {
        // /tmp, not the per-user temp folder: a Unix socket's path is limited to 104 bytes.
        let name = "dsx-wire-\(UUID().uuidString.prefix(8))"
        let folder = URL(filePath: "/tmp/\(name)", directoryHint: .isDirectory)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let connection = try AgentConnection(location: AgentLocation(dataDirectory: folder))
        defer {
            connection.close()
            // Stop the agent, and wait for it to finish stopping before its folder goes.
            func signal(_ tool: String, _ args: [String]) -> Int32 {
                let p = Process()
                p.executableURL = URL(filePath: tool)
                p.arguments = args
                p.standardOutput = FileHandle.nullDevice
                try? p.run()
                p.waitUntilExit()
                return p.terminationStatus
            }
            let pattern = "serve --data /tmp/\(name)"
            _ = signal("/usr/bin/pkill", ["-TERM", "-f", pattern])
            var stopped = false
            for _ in 0..<100 where !stopped {
                stopped = signal("/usr/bin/pgrep", ["-f", pattern]) != 0
                if !stopped { usleep(100_000) }
            }
            if !stopped { _ = signal("/usr/bin/pkill", ["-KILL", "-f", pattern]) }
            #expect(stopped, "the agent didn't stop within 10 seconds of SIGTERM")
            try? FileManager.default.removeItem(at: folder)
        }
        #expect(await AgentLauncher.ensureRunning(connection, executable: agent, timeout: .seconds(60)))
        try await body(connection)
    }

    @Test func anUpdatedAppRestartsTheOlderAgentFromItsOwnFiles() async throws {
        // F-8.13: after an update in place, the running agent is the old one. The app asks it to stop and starts its own.
        try await withAgent { connection in
            let before = try await connection.client.getSetup(Datasynx_Agent_V1_GetSetupRequest()).agentVersion
            #expect(!before.isEmpty)
            let started = Date()
            #expect(await AgentLauncher.ensureCurrent(connection, appVersion: before + ".1", executable: agent, overridden: false,
                                                      timeout: .seconds(60)))
            #expect(await connection.isRunning())
            // A new agent: the IPC token file is rewritten at each start.
            let token = connection.location.tokenPath
            let written = (try FileManager.default.attributesOfItem(atPath: token)[.modificationDate] as? Date) ?? .distantPast
            #expect(written >= started.addingTimeInterval(-1))
            // The same version: nothing to do.
            #expect(await AgentLauncher.ensureCurrent(connection, appVersion: before, executable: agent, overridden: false))
        }
    }

    @Test func aSignedOutAgentServesOnboarding() async throws {
        try await withAgent { connection in
            let setup = try await connection.client.getSetup(Datasynx_Agent_V1_GetSetupRequest())
            #expect(!setup.signedIn)
            #expect(setup.defaultFolder.hasSuffix("/DataSynx"))
            #expect(try await connection.client.getStatus(Datasynx_Agent_V1_GetStatusRequest()).state == .signedOut)

            let app = AppModel(connection: connection, desktop: RecordingDesktop(), appPath: nil, ensureAgent: { true })
            await app.start()
            #expect(app.phase == .onboarding)
            #expect(app.onboarding?.step == .welcome)

            // Sync calls need a session: the agent says so, and the app shows its words.
            let status = StatusModel(client: connection.client)
            await status.togglePause()
            #expect(!status.error.isEmpty)
        }
    }

    @Test func aSignInToAServerThatIsntThereSaysSo() async throws {
        try await withAgent { connection in
            let m = OnboardingModel(client: connection.client, deviceName: "Wire test")
            m.server = "https://127.0.0.1:9" // nothing listens there
            m.email = "you@example.com"
            m.password = "a password"
            await m.signIn()
            #expect(m.step == .welcome || m.step == .signIn)
            #expect(!m.error.isEmpty)
            #expect(!m.error.contains("a password"))
        }
    }
}
