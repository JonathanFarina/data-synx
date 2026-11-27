import DataSynxAgentAPI
@testable import DataSynxKit
import Foundation
import GRPCCore
import Testing

@Suite("Connection to the agent")
struct ConnectionTests {
    @Test func everyCallCarriesTheTokenFromTheFile() async throws {
        let h = try await Harness()
        defer { h.stop() }
        h.fake.on("GetStatus") { (_: Datasynx_Agent_V1_GetStatusRequest) in agentStatus(.upToDate) }
        #expect(try await h.client.getStatus(.init()).state == .upToDate)
        // An agent restart writes a new token: the next call reads it.
        try h.rotateToken("test-token-2")
        #expect(try await h.client.getStatus(.init()).state == .upToDate)
    }

    @Test func aWrongTokenIsRefusedAndExplained() async throws {
        let h = try await Harness()
        defer { h.stop() }
        h.fake.on("GetStatus") { (_: Datasynx_Agent_V1_GetStatusRequest) in agentStatus(.upToDate) }
        try h.rotateToken("other", writeFile: false)
        do {
            _ = try await h.client.getStatus(.init())
            Issue.record("expected unauthenticated")
        } catch let e as RPCError {
            #expect(e.code == .unauthenticated)
            #expect(describe(e) == "That didn't work. Check what you typed and try again.")
        }
        #expect(await !h.connection.isRunning())
    }

    @Test func isRunningNeedsTheTokenFileAndAnAnswer() async throws {
        let h = try await Harness()
        defer { h.stop() }
        h.fake.on("GetStatus") { (_: Datasynx_Agent_V1_GetStatusRequest) in agentStatus(.signedOut) }
        #expect(await h.connection.isRunning())
        try FileManager.default.removeItem(atPath: h.location.tokenPath)
        #expect(await !h.connection.isRunning())
    }

    @Test func ensureRunningWithoutAnAgentToStartSaysNo() async throws {
        let folder = URL(filePath: NSTemporaryDirectory()).appending(path: "dsx-\(UUID().uuidString.prefix(8))")
        let connection = try AgentConnection(location: AgentLocation(dataDirectory: folder))
        defer { connection.close() }
        #expect(await !AgentLauncher.ensureRunning(connection, executable: nil))
        let missing = URL(filePath: "/nonexistent/datasynx-agent")
        #expect(await !AgentLauncher.ensureRunning(connection, executable: missing, timeout: .seconds(1)))
    }

    @Test func theAgentIsFoundFromTheEnvironmentOrBesideTheApp() {
        #expect(AgentLauncher.agentExecutable(environment: ["DATASYNX_AGENT": "/opt/agent"])?.path() == "/opt/agent")
        // A test bundle has no datasynx-agent beside it.
        #expect(AgentLauncher.agentExecutable(environment: [:]) == nil)
    }

    @Test func theDataFolderIsTheUsersUnlessOverridden() {
        #expect(AgentLocation.forCurrentUser(environment: [:]).socketPath.hasSuffix("/Library/Application Support/DataSynx/agent.sock"))
        #expect(AgentLocation.forCurrentUser(environment: ["DATASYNX_DATA": "/tmp/scratch"]).tokenPath == "/tmp/scratch/agent-ipc-token")
    }

    @Test func errorsAreWordedForTheUser() {
        #expect(describe(RPCError(code: .unavailable, message: "x")).contains("isn't answering"))
        #expect(describe(RPCError(code: .failedPrecondition, message: "Choose a folder first.")) == "Choose a folder first.")
        #expect(describe(RPCError(code: .internalError, message: "")) == "Something went wrong. Try again.")
        #expect(describe(CancellationError()) == "Something went wrong. Try again.")
    }
}

@Suite("Status")
@MainActor
struct StatusTests {
    @Test func headlinesAndDetails() async throws {
        let h = try await Harness()
        defer { h.stop() }
        let m = StatusModel(client: h.client, now: { Harness.now })
        m.apply(agentStatus(.upToDate))
        #expect(m.headline == "Up to date")
        #expect(m.kind == .ok)
        m.apply(agentStatus(.syncing) { $0.filesPending = 3; $0.uploadBytesPerSecond = 4_200_000; $0.downloadBytesPerSecond = 1_000_000; $0.bytesPending = 520_000_000 })
        #expect(m.headline == "Syncing 3 files")
        #expect(m.transfers == "↑ 4.2 MB/s · ↓ 1 MB/s · about 2 minutes left")
        #expect(m.kind == .busy)
        m.apply(agentStatus(.syncing) { $0.filesPending = 1 })
        #expect(m.headline == "Syncing 1 file")
        #expect(m.transfers == "")
        m.apply(agentStatus(.paused) { $0.pausedReason = "on battery power" })
        #expect(m.headline == "Paused on battery power")
        #expect(m.isPaused)
        m.apply(agentStatus(.error) { $0.error = "The folder is missing." })
        #expect(m.headline == "Can't sync")
        #expect(m.detail == "The folder is missing.")
        #expect(m.kind == .attention)
        m.apply(agentStatus(.waitingForConfirmation) { $0.massDelete.files = 412; $0.massDelete.total = 1000; $0.conflicts = 2; $0.unsyncable = 1 })
        #expect(m.problemCount == 4)
        #expect(m.detail.hasPrefix("412 files were deleted"))
        m.apply(agentStatus(.offline))
        #expect(m.kind == .offline)
    }

    @Test func watchFollowsTheStreamAndListsActivity() async throws {
        let h = try await Harness()
        defer { h.stop() }
        h.fake.on("ListActivity") { (r: Datasynx_Agent_V1_ListActivityRequest) in
            #expect(r.limit == 10)
            var a = Datasynx_Agent_V1_Activity()
            a.path = "/Users/test/DataSynx/Docs/report.docx"
            a.kind = .uploaded
            a.unixMs = (1_800_000_000 - 120) * 1000
            var list = Datasynx_Agent_V1_ListActivityResponse()
            list.activity = [a]
            return list
        }
        let m = StatusModel(client: h.client, now: { Harness.now })
        var changes = 0
        m.onChange = { changes += 1 }
        h.fake.publish(agentStatus(.syncing) { $0.filesPending = 2 })
        let watch = Task { await m.watch() }
        defer { watch.cancel() }
        await eventually { m.status.state == .syncing }
        await eventually { m.activity.count == 1 }
        #expect(m.activity.first == ActivityRow(id: 0, fullPath: "/Users/test/DataSynx/Docs/report.docx", name: "report.docx", folder: "Docs", verb: "Uploaded", when: "2 minutes ago"))
        h.fake.publish(agentStatus(.upToDate))
        await eventually { m.status.state == .upToDate }
        #expect(changes >= 2)
    }

    @Test func watchReconnectsWhenTheStreamEnds() async throws {
        let h = try await Harness()
        defer { h.stop() }
        let m = StatusModel(client: h.client, now: { Harness.now })
        h.fake.publish(agentStatus(.upToDate))
        let watch = Task { await m.watch() }
        defer { watch.cancel() }
        await eventually { m.status.state == .upToDate }
        h.fake.endStatusStreams()
        h.fake.publish(agentStatus(.paused))
        await eventually { m.status.state == .paused }
        #expect(h.fake.calls.filter { $0 == "WatchStatus" }.count >= 2)
    }

    @Test func signedOutEndsTheWatch() async throws {
        let h = try await Harness()
        defer { h.stop() }
        h.fake.on("GetSetup") { (_: Datasynx_Agent_V1_GetSetupRequest) in setup() }
        let m = StatusModel(client: h.client)
        var signedOut = false
        m.onSignedOut = { signedOut = true }
        h.fake.publish(agentStatus(.signedOut))
        await m.watch() // returns
        #expect(signedOut)
    }

    @Test func signedOutWhileTheSessionStartsIsNotASignOut() async throws {
        let h = try await Harness()
        defer { h.stop() }
        h.fake.on("GetSetup") { (_: Datasynx_Agent_V1_GetSetupRequest) in setup { $0.signedIn = true } }
        let m = StatusModel(client: h.client)
        var signedOut = false
        m.onSignedOut = { signedOut = true }
        m.apply(agentStatus(.upToDate))
        h.fake.publish(agentStatus(.signedOut))
        let watch = Task { await m.watch() }
        defer { watch.cancel() }
        await eventually { m.status.state == .unspecified }
        #expect(m.headline == "Starting…")
        #expect(!signedOut)
    }

    @Test func pauseAndResume() async throws {
        let h = try await Harness()
        defer { h.stop() }
        h.fake.on("Pause") { (_: Datasynx_Agent_V1_PauseRequest) in Datasynx_Agent_V1_PauseResponse() }
        h.fake.on("Resume") { (_: Datasynx_Agent_V1_ResumeRequest) in Datasynx_Agent_V1_ResumeResponse() }
        let m = StatusModel(client: h.client)
        m.apply(agentStatus(.syncing))
        await m.togglePause()
        m.apply(agentStatus(.paused))
        await m.togglePause()
        #expect(h.fake.calls == ["Pause", "Resume"])
        #expect(m.error == "")
    }

    @Test func aFailedCallShowsWhy() async throws {
        let h = try await Harness()
        defer { h.stop() }
        h.fake.on("Pause") { (_: Datasynx_Agent_V1_PauseRequest) -> Datasynx_Agent_V1_PauseResponse in
            throw RPCError(code: .failedPrecondition, message: "Not syncing yet.")
        }
        let m = StatusModel(client: h.client)
        await m.togglePause()
        #expect(m.error == "Not syncing yet.")
        #expect(!m.busy)
    }
}
