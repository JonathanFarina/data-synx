import DataSynxAgentAPI
@testable import DataSynxKit
import Foundation
import GRPCCore
import Testing

@Suite("The app")
@MainActor
struct AppTests {
    func ready(_ h: Harness) {
        h.fake.on("GetSetup") { (_: Datasynx_Agent_V1_GetSetupRequest) in setup { $0.signedIn = true; $0.folder = "/Users/test/DataSynx" } }
        h.fake.on("GetStatus") { (_: Datasynx_Agent_V1_GetStatusRequest) in agentStatus(.upToDate) }
        h.fake.on("ListActivity") { (_: Datasynx_Agent_V1_ListActivityRequest) in Datasynx_Agent_V1_ListActivityResponse() }
        h.fake.on("GetPreferences") { (_: Datasynx_Agent_V1_GetPreferencesRequest) in Datasynx_Agent_V1_Preferences() }
        h.fake.on("SetPreferences") { (p: Datasynx_Agent_V1_Preferences) in p }
        h.fake.on("ListShares") { (_: Datasynx_Agent_V1_ListSharesRequest) in
            var s = Datasynx_Agent_V1_ReceivedShare()
            s.shareID = Data([1]); s.status = .pending; s.ownerEmail = "anna@example.com"
            var r = Datasynx_Agent_V1_ListSharesResponse()
            r.shares = [s]
            return r
        }
        h.fake.on("ListOwnedShares") { (_: Datasynx_Agent_V1_ListOwnedSharesRequest) in Datasynx_Agent_V1_ListOwnedSharesResponse() }
        h.fake.on("ListLinks") { (_: Datasynx_Agent_V1_ListLinksRequest) in Datasynx_Agent_V1_ListLinksResponse() }
        h.fake.on("ListDeviceApprovals") { (_: Datasynx_Agent_V1_ListDeviceApprovalsRequest) in
            var r = Datasynx_Agent_V1_ListDeviceApprovalsResponse()
            r.requests = [Datasynx_Agent_V1_DeviceApprovalRequest()]
            return r
        }
        h.fake.on("ListServerTrash") { (_: Datasynx_Agent_V1_ListServerTrashRequest) in Datasynx_Agent_V1_ListServerTrashResponse() }
        h.fake.on("ListLocalTrash") { (_: Datasynx_Agent_V1_ListLocalTrashRequest) in Datasynx_Agent_V1_ListLocalTrashResponse() }
        h.fake.on("ListVersions") { (_: Datasynx_Agent_V1_ListVersionsRequest) in Datasynx_Agent_V1_ListVersionsResponse() }
    }

    @Test func anAgentThatCantStartIsSaidPlainly() async throws {
        let h = try await Harness()
        defer { h.stop() }
        let app = AppModel(connection: h.connection, desktop: RecordingDesktop(), appPath: nil, ensureAgent: { false })
        await app.start()
        guard case let .unavailable(message) = app.phase else { Issue.record("expected unavailable"); return }
        #expect(message.contains("datasynx-agent serve"))
    }

    @Test func signedOutShowsOnboarding() async throws {
        let h = try await Harness()
        defer { h.stop() }
        h.fake.on("GetSetup") { (_: Datasynx_Agent_V1_GetSetupRequest) in setup() }
        let app = AppModel(connection: h.connection, desktop: RecordingDesktop(), appPath: nil, ensureAgent: { true })
        await app.start()
        #expect(app.phase == .onboarding)
        #expect(app.onboarding?.step == .welcome)
        #expect(app.status == nil)
    }

    @Test func readyWatchesRegistersAndCountsBadges() async throws {
        let h = try await Harness()
        defer { h.stop() }
        ready(h)
        h.fake.publish(agentStatus(.upToDate) { $0.conflicts = 2; $0.unsyncable = 1 })
        let app = AppModel(connection: h.connection, desktop: RecordingDesktop(), appPath: "/A/DataSynx", ensureAgent: { true }, now: { Harness.now })
        await app.start()
        #expect(app.phase == .ready)
        await eventually { app.status?.status.state == .upToDate }
        await eventually { app.badge(.sharing) == 1 && app.badge(.security) == 1 }
        #expect(app.badge(.problems) == 3)
        #expect(app.badge(.overview) == 0)
        #expect(app.attentionSummary == "3 problems and 1 invitation and 1 device waiting need you")
        await eventually { h.fake.requests("SetPreferences", as: Datasynx_Agent_V1_Preferences.self).last?.appPath == "/A/DataSynx" }
        app.openFolder()
        #expect((app.desktop as! RecordingDesktop).opened == ["/Users/test/DataSynx"])
    }

    @Test func linksOpenTheirSectionAndWaitForSetup() async throws {
        let h = try await Harness()
        defer { h.stop() }
        h.fake.on("GetSetup") { (_: Datasynx_Agent_V1_GetSetupRequest) in setup() }
        let desktop = RecordingDesktop()
        let app = AppModel(connection: h.connection, desktop: desktop, appPath: nil, ensureAgent: { true }, now: { Harness.now })
        await app.start()
        #expect(await app.openLink("https://sync.example.com/l/3f2504e0-4f89-11d3-9a0c-0305e82c3301#secret"))
        #expect(desktop.urls.count == 1)
        #expect(await !app.openLink("ftp://nope"))
        // Before setup is finished, a link waits.
        #expect(await app.openLink("datasynx://link?path=Docs/report.pdf"))
        #expect(app.sharing == nil)
        ready(h)
        await app.onboarding?.load() // signed in with a folder now: finished
        #expect(app.phase == .ready)
        await eventually { app.sharing?.linkSheetShown == true }
        #expect(app.section == .sharing)
        #expect(app.sharing?.linkPath == "Docs/report.pdf")

        await app.openLink("datasynx://history?path=/Users/test/DataSynx/Docs/report.docx")
        #expect(app.section == .history)
        #expect(app.history?.historyPath == "Docs/report.docx")
        await app.openLink("datasynx://share?path=Projects")
        #expect(app.sharing?.shareSheetShown == true && app.sharing?.sharePath == "Projects")
        await app.openLink("datasynx://shares")
        #expect(app.sharing?.tab == .withMe)
        #expect(app.windowRequests >= 4)
    }

    @Test func signingOutGoesBackToOnboarding() async throws {
        let h = try await Harness()
        defer { h.stop() }
        ready(h)
        let signedIn = TokenBox("yes")
        h.fake.on("GetSetup") { (_: Datasynx_Agent_V1_GetSetupRequest) in setup { s in if signedIn.value == "yes" { s.signedIn = true; s.folder = "/f" } } }
        h.fake.on("SignOut") { (_: Datasynx_Agent_V1_SignOutRequest) in signedIn.value = "no"; return Datasynx_Agent_V1_SignOutResponse() }
        let app = AppModel(connection: h.connection, desktop: RecordingDesktop(), appPath: nil, ensureAgent: { true })
        await app.start()
        #expect(app.phase == .ready)
        await app.signOut()
        #expect(app.phase == .onboarding)
        #expect(app.status == nil && app.settings == nil)
    }

    @Test func theAgentSigningOutGoesBackToOnboarding() async throws {
        let h = try await Harness()
        defer { h.stop() }
        ready(h)
        let signedIn = TokenBox("yes")
        h.fake.on("GetSetup") { (_: Datasynx_Agent_V1_GetSetupRequest) in setup { s in if signedIn.value == "yes" { s.signedIn = true; s.folder = "/f" } } }
        h.fake.publish(agentStatus(.upToDate))
        let app = AppModel(connection: h.connection, desktop: RecordingDesktop(), appPath: nil, ensureAgent: { true })
        await app.start()
        await eventually { app.status?.status.state == .upToDate }
        signedIn.value = "no"
        h.fake.publish(agentStatus(.signedOut))
        await eventually { app.phase == .onboarding }
    }

    @Test func showingASectionLoadsIt() async throws {
        let h = try await Harness()
        defer { h.stop() }
        ready(h)
        h.fake.on("ListConflicts") { (_: Datasynx_Agent_V1_ListConflictsRequest) in Datasynx_Agent_V1_ListConflictsResponse() }
        h.fake.on("ListUnsyncable") { (_: Datasynx_Agent_V1_ListUnsyncableRequest) in Datasynx_Agent_V1_ListUnsyncableResponse() }
        h.fake.on("GetSecurity") { (_: Datasynx_Agent_V1_GetSecurityRequest) in Datasynx_Agent_V1_SecurityOverview() }
        h.fake.on("ListContacts") { (_: Datasynx_Agent_V1_ListContactsRequest) in Datasynx_Agent_V1_ListContactsResponse() }
        let app = AppModel(connection: h.connection, desktop: RecordingDesktop(), appPath: nil, ensureAgent: { true })
        await app.start()
        for section in Section.allCases { await app.show(section) }
        for call in ["ListConflicts", "ListServerTrash", "GetSecurity", "ListContacts"] {
            #expect(h.fake.calls.contains(call), "\(call) wasn't called")
        }
        #expect(app.section == .security)
        #expect(Section.history.title == "History & Trash")
    }
}

@Suite("Links, crash reports and wording")
struct SupportTests {
    @Test func appLinks() {
        #expect(AppLink.parse("datasynx://shares") == .shares)
        #expect(AppLink.parse("datasynx://share?path=Projects%2FPlans") == .share(path: "Projects/Plans"))
        #expect(AppLink.parse("DATASYNX:link?path=a.pdf") == .link(path: "a.pdf"))
        #expect(AppLink.parse("datasynx://history?path=/Users/x/DataSynx/a") == .history(path: "/Users/x/DataSynx/a"))
        #expect(AppLink.parse("datasynx://share") == nil) // no path
        #expect(AppLink.parse("datasynx://delete?path=a") == nil)
        #expect(AppLink.parse("https://x.example/l/3f2504e0-4f89-11d3-9a0c-0305e82c3301#k") == .publicLink(url: "https://x.example/l/3f2504e0-4f89-11d3-9a0c-0305e82c3301#k"))
        #expect(AppLink.parse("https://x.example/l/3f2504e0-4f89-11d3-9a0c-0305e82c3301") == nil) // no secret
        #expect(AppLink.parse("https://x.example/l/not-a-uuid#k") == nil)
        #expect(AppLink.parse("javascript:alert(1)") == nil)
        #expect(AppLink.parse("  ") == nil)
        #expect(AppLink.parse(nil) == nil)
    }

    static let ips = """
    {"app_name":"DataSynx","timestamp":"2026-11-26 19:19:55.00 +0000","name":"DataSynx","bug_type":"309"}
    {
      "captureTime" : "2026-11-26 19:19:54.8812 +0000",
      "exception" : {"type" : "EXC_BREAKPOINT", "signal" : "SIGTRAP", "subtype": "/Users/jon/secret path"},
      "usedImages" : [{"name" : "DataSynx"}, {"name" : "libswiftCore.dylib"}],
      "threads" : [
        {"frames" : [{"imageIndex" : 0, "symbol" : "Other.thread()"}]},
        {"triggered" : true, "frames" : [
          {"imageIndex" : 1, "symbol" : "_assertionFailure(_:_:file:line:flags:)"},
          {"imageIndex" : 0, "symbol" : "closure #1 in AppModel.start()"},
          {"imageIndex" : 0, "symbol" : "SharingModel.share() async"},
          {"imageIndex" : 0, "symbol" : "specialized static Foo.bar(\\"/Users/jon/x\\")"},
          {"imageIndex" : 0, "symbol" : "<redacted> weird name"},
          {"imageIndex" : 0}
        ]}
      ]
    }
    """

    @Test func crashReportsKeepOnlyTypesAndCodeLocations() throws {
        let crash = try #require(CrashReports.crash(fromIPS: Self.ips, process: "DataSynx"))
        #expect(crash["component"] as? String == "app")
        #expect(crash["exceptionTypes"] as? [String] == ["EXC_BREAKPOINT", "SIGTRAP"])
        #expect(crash["frames"] as? [String] == ["DataSynx.AppModel.start", "DataSynx.SharingModel.share", "DataSynx.Foo.bar"])
        #expect(crash["atUnixSeconds"] as? String == "1795720794")
        let json = String(decoding: try JSONSerialization.data(withJSONObject: crash), as: UTF8.self)
        #expect(!json.contains("/Users"))
        #expect(CrashReports.crash(fromIPS: Self.ips, process: "Safari") == nil)
        #expect(CrashReports.crash(fromIPS: "not json", process: "DataSynx") == nil)
    }

    @Test func crashReportsAreCollectedOnceIntoTheAgentsFolder() throws {
        let fm = FileManager.default
        let base = URL(filePath: NSTemporaryDirectory()).appending(path: "dsx-c-\(UUID().uuidString.prefix(8))")
        let reports = base.appending(path: "reports"), data = base.appending(path: "data")
        try fm.createDirectory(at: reports, withIntermediateDirectories: true)
        defer { try? fm.removeItem(at: base) }
        try Self.ips.write(to: reports.appending(path: "DataSynx-2026-11-26-191955.ips"), atomically: true, encoding: .utf8)
        try Self.ips.write(to: reports.appending(path: "Safari-2026-11-26-191955.ips"), atomically: true, encoding: .utf8)
        let seen = CrashReports.collect(process: "DataSynx", reportsFolder: reports, dataDirectory: data, since: .distantPast)
        let written = try fm.contentsOfDirectory(atPath: data.appending(path: "diagnostics").path(percentEncoded: false))
        #expect(written.count == 1)
        #expect(written[0].hasPrefix("crash-") && written[0].hasSuffix(".json"))
        // Next time, nothing new.
        let again = CrashReports.collect(process: "DataSynx", reportsFolder: reports, dataDirectory: data, since: seen)
        #expect(again == seen)
        #expect(try fm.contentsOfDirectory(atPath: data.appending(path: "diagnostics").path(percentEncoded: false)).count == 1)
        // A missing folder is nothing to do.
        #expect(CrashReports.collect(process: "DataSynx", reportsFolder: base.appending(path: "none"), dataDirectory: data, since: seen) == seen)
    }

    @Test func wording() {
        #expect(Format.size(999) == "999 B")
        #expect(Format.size(2048) == "2 KB")
        #expect(Format.size(4_250_000) == "4.2 MB" || Format.size(4_250_000) == "4.3 MB")
        #expect(Format.size(18_300_000_000) == "18.30 GB")
        #expect(Format.size(2_000_000_000) == "2 GB")
        #expect(Format.timeLeft(seconds: 30) == "less than a minute left")
        #expect(Format.timeLeft(seconds: 75) == "about a minute left")
        #expect(Format.timeLeft(seconds: 600) == "about 10 minutes left")
        #expect(Format.timeLeft(seconds: 4000) == "about an hour left")
        #expect(Format.timeLeft(seconds: 7200) == "about 2 hours left")
        #expect(Format.ago(5) == "just now")
        #expect(Format.ago(90) == "a minute ago")
        #expect(Format.ago(3000) == "50 minutes ago")
        #expect(Format.ago(4000) == "an hour ago")
        #expect(Format.ago(10000) == "2 hours ago")
        #expect(Format.ago(100_000) == "yesterday")
        #expect(Format.ago(300_000) == "3 days ago")
        let now = Date(timeIntervalSince1970: 1_800_000_000)
        #expect(Format.expiry(unixSeconds: 0, now: now) == "never expires")
        #expect(Format.expiry(unixSeconds: 1_700_000_000, now: now) == "expired")
        #expect(Format.expiry(unixSeconds: 1_800_000_000 + 86400 * 2, now: now) == "expires 17 Jan 2027")
        #expect(Format.count(1, "file", "files") == "1 file")
        #expect(Format.count(1204, "file", "files") == "1,204 files")
    }

    @Test func syncPaths() {
        #expect(SyncPaths.relative("/Users/t/DataSynx/Docs/a.txt", to: "/Users/t/DataSynx") == "Docs/a.txt")
        #expect(SyncPaths.relative("/Users/t/DataSynx", to: "/Users/t/DataSynx") == nil)
        #expect(SyncPaths.relative("/Users/t/DataSynxOther/a", to: "/Users/t/DataSynx") == nil)
        #expect(SyncPaths.relative("/Users/t/DataSynx/../x", to: "/Users/t/DataSynx") == nil)
        #expect(SyncPaths.relative("Docs/a.txt/", to: "") == "Docs/a.txt")
        #expect(SyncPaths.relative("/a", to: "") == nil)
        #expect(SyncPaths.nameAndFolder("/Users/t/DataSynx/Docs/a.txt", root: "/Users/t/DataSynx") == ("a.txt", "Docs"))
        #expect(SyncPaths.nameAndFolder("/Users/t/DataSynx/a.txt", root: "/Users/t/DataSynx") == ("a.txt", ""))
        #expect(StatusModel.tilde(FileManager.default.homeDirectoryForCurrentUser.path(percentEncoded: false) + "DataSynx") == "~/DataSynx")
    }
}
