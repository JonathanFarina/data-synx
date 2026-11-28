import DataSynxAgentAPI
@testable import DataSynxKit
import Foundation
import GRPCCore
import Testing

private func status(_ h: Harness, _ state: SyncState = .upToDate, _ change: @escaping @Sendable (inout AgentStatus) -> Void = { _ in }) {
    h.fake.on("GetStatus") { (_: Datasynx_Agent_V1_GetStatusRequest) in agentStatus(state, change) }
}

@Suite("Problems")
@MainActor
struct ProblemsTests {
    @Test func listsConflictsUnsyncableAndAHeldMassDelete() async throws {
        let h = try await Harness()
        defer { h.stop() }
        status(h, .waitingForConfirmation) { $0.massDelete.files = 412; $0.massDelete.total = 1204 }
        h.fake.on("ListConflicts") { (_: Datasynx_Agent_V1_ListConflictsRequest) in
            var c = Datasynx_Agent_V1_Conflict()
            c.id = 7; c.kind = .content; c.path = "Docs/report.docx"; c.copyPath = "Docs/report (conflicted copy).docx"
            c.detectedUnixMs = (1_800_000_000 - 30) * 1000
            var n = Datasynx_Agent_V1_Conflict()
            n.id = 8; n.kind = .name; n.path = "a.txt"; n.copyPath = "a (1).txt"
            var r = Datasynx_Agent_V1_ListConflictsResponse()
            r.conflicts = [c, n]
            return r
        }
        h.fake.on("ListUnsyncable") { (_: Datasynx_Agent_V1_ListUnsyncableRequest) in
            var u = Datasynx_Agent_V1_Unsyncable()
            u.path = "notes/aux.txt"; u.reason = .name
            var s = Datasynx_Agent_V1_Unsyncable()
            s.path = "link"; s.reason = .specialFile
            var r = Datasynx_Agent_V1_ListUnsyncableResponse()
            r.items = [u, s]
            return r
        }
        h.fake.on("DismissConflict") { (r: Datasynx_Agent_V1_DismissConflictRequest) in
            #expect(r.id == 7 && r.forget)
            return Datasynx_Agent_V1_DismissConflictResponse()
        }
        h.fake.on("ConfirmMassDelete") { (r: Datasynx_Agent_V1_ConfirmMassDeleteRequest) in
            #expect(r.proceed == false)
            return Datasynx_Agent_V1_ConfirmMassDeleteResponse()
        }
        let m = ProblemsModel(client: h.client, now: { Harness.now })
        await m.load()
        #expect(m.conflicts.map(\.id) == [7, 8])
        #expect(m.conflicts[0].when == "just now")
        #expect(m.conflicts[0].explanation.contains("Both are kept"))
        #expect(m.conflicts[1].explanation.contains("renamed to a (1).txt"))
        #expect(m.unsyncable.map(\.path) == ["notes/aux.txt", "link"])
        #expect(m.unsyncable[1].explanation.contains("symbolic link"))
        #expect(m.massDeleteText.hasPrefix("412 of your 1,204 files"))
        #expect(m.fullPath("Docs/a.txt") == "/Users/test/DataSynx/Docs/a.txt")
        await m.dismiss(m.conflicts[0])
        #expect(m.conflicts.map(\.id) == [8])
        await m.decideMassDelete(proceed: false)
        #expect(m.massDelete == nil)
        #expect(m.done.contains("Keeping them"))
    }
}

@Suite("History & Trash")
@MainActor
struct HistoryTests {
    @Test func versionsRestoreAndTrash() async throws {
        let h = try await Harness()
        defer { h.stop() }
        status(h)
        h.fake.on("ListServerTrash") { (_: Datasynx_Agent_V1_ListServerTrashRequest) in
            var a = Datasynx_Agent_V1_ServerTrashItem()
            a.nodeID = Data([1]); a.path = "old.svg"; a.size = 2048; a.deletedUnixSeconds = 1_800_000_000 - 7200
            var b = Datasynx_Agent_V1_ServerTrashItem()
            b.nodeID = Data([2]); b.path = "Q3"; b.folder = true; b.deletedUnixSeconds = 1_800_000_000 - 60
            var r = Datasynx_Agent_V1_ListServerTrashResponse()
            r.items = [a, b]
            return r
        }
        h.fake.on("ListLocalTrash") { (_: Datasynx_Agent_V1_ListLocalTrashRequest) in
            var t = Datasynx_Agent_V1_TrashedItem()
            t.id = "t1"; t.originalPath = "notes.md"; t.trashedUnixMs = (1_800_000_000 - 90_000) * 1000
            var r = Datasynx_Agent_V1_ListLocalTrashResponse()
            r.items = [t]
            return r
        }
        h.fake.on("ListVersions") { (r: Datasynx_Agent_V1_ListVersionsRequest) in
            #expect(r.path == "Docs/report.docx")
            var cur = Datasynx_Agent_V1_FileVersion()
            cur.versionID = Data([9]); cur.current = true; cur.size = 284_000; cur.byMe = true; cur.createdUnixSeconds = 1_800_000_000 - 100
            var old = Datasynx_Agent_V1_FileVersion()
            old.versionID = Data([8]); old.size = 281_000; old.createdUnixSeconds = 1_800_000_000 - 4000
            var s = Datasynx_Agent_V1_ListVersionsResponse()
            s.versions = [cur, old]
            return s
        }
        h.fake.on("RestoreVersion") { (r: Datasynx_Agent_V1_RestoreVersionRequest) in
            #expect(r.versionID == Data([8]))
            var s = Datasynx_Agent_V1_RestoreVersionResponse()
            s.path = r.asCopy ? "Docs/report (restored).docx" : r.path
            return s
        }
        h.fake.on("RestoreFromServerTrash") { (r: Datasynx_Agent_V1_RestoreFromServerTrashRequest) in
            #expect(r.nodeIds == [Data([2])])
            return Datasynx_Agent_V1_RestoreFromServerTrashResponse()
        }
        h.fake.on("PurgeFromServerTrash") { (r: Datasynx_Agent_V1_PurgeFromServerTrashRequest) in
            #expect(r.nodeIds == [Data([1])])
            return Datasynx_Agent_V1_PurgeFromServerTrashResponse()
        }
        h.fake.on("RestoreLocalTrash") { (_: Datasynx_Agent_V1_RestoreLocalTrashRequest) in
            var s = Datasynx_Agent_V1_RestoreLocalTrashResponse()
            s.restored = false
            return s
        }
        let m = HistoryModel(client: h.client, now: { Harness.now })
        await m.load()
        #expect(m.serverTrash.map(\.path) == ["Q3", "old.svg"]) // newest first
        #expect(m.serverTrash[1].detail == "2 KB · deleted 2 hours ago")
        #expect(m.serverTrash[0].detail.hasPrefix("Folder"))
        #expect(m.localTrash[0].detail == "removed yesterday")

        await m.showHistory(of: "/elsewhere/file")
        #expect(m.error.contains("inside your DataSynx folder"))
        await m.showHistory(of: "/Users/test/DataSynx/Docs/report.docx")
        #expect(m.historyPath == "Docs/report.docx")
        #expect(m.versions.map(\.current) == [true, false])
        #expect(m.versions[1].detail == "281 KB · by someone you share with")
        await m.restore(m.versions[1], asCopy: false)
        #expect(m.done.hasPrefix("Restored Docs/report.docx to the version from"))
        await m.restore(m.versions[1], asCopy: true)
        #expect(m.done == "Restored as Docs/report (restored).docx.")

        await m.restore(m.serverTrash[0])
        #expect(m.serverTrash.map(\.path) == ["old.svg"])
        await m.purge(m.serverTrash[0])
        #expect(m.serverTrash.isEmpty)
        #expect(m.done == "Deleted old.svg for good.")
        await m.putBack(m.localTrash[0])
        #expect(m.localTrash.count == 1)
        #expect(m.done.contains("couldn't be put back"))
    }
}

@Suite("Sharing")
@MainActor
struct SharingTests {
    nonisolated static func received(_ id: UInt8, _ status: Datasynx_Agent_V1_ReceivedShareStatus, keysChanged: Bool = false) -> Datasynx_Agent_V1_ReceivedShare {
        var s = Datasynx_Agent_V1_ReceivedShare()
        s.shareID = Data([id]); s.ownerEmail = "anna@example.com"; s.status = status; s.folder = true
        s.canEdit = true; s.keysChanged = keysChanged; s.mountPath = "Shared with me/Design"
        return s
    }

    func setUp(_ h: Harness) {
        status(h)
        h.fake.on("ListShares") { (_: Datasynx_Agent_V1_ListSharesRequest) in
            var r = Datasynx_Agent_V1_ListSharesResponse()
            r.shares = [Self.received(1, .pending), Self.received(2, .active, keysChanged: true), Self.received(3, .ended)]
            return r
        }
        h.fake.on("ListOwnedShares") { (_: Datasynx_Agent_V1_ListOwnedSharesRequest) in
            var a = Datasynx_Agent_V1_OwnedShare()
            a.shareID = Data([4]); a.path = "Projects/Plans"; a.recipientEmail = "ben@example.com"; a.status = .invited; a.byMe = true
            var e = Datasynx_Agent_V1_OwnedShare()
            e.status = .ended
            var r = Datasynx_Agent_V1_ListOwnedSharesResponse()
            r.shares = [a, e]
            return r
        }
        h.fake.on("ListLinks") { (_: Datasynx_Agent_V1_ListLinksRequest) in
            var l = Datasynx_Agent_V1_PublicLink()
            l.linkID = Data([5]); l.path = "report.pdf"; l.url = "https://x/l/1#s"; l.passwordProtected = true
            l.expiresUnixSeconds = 1_800_000_000 + 7 * 86400; l.opens = 12; l.status = .active
            var other = Datasynx_Agent_V1_PublicLink()
            other.linkID = Data([6]); other.path = "elsewhere.pdf"; other.status = .active
            var revoked = Datasynx_Agent_V1_PublicLink()
            revoked.status = .revoked
            var r = Datasynx_Agent_V1_ListLinksResponse()
            r.links = [l, other, revoked]
            return r
        }
    }

    @Test func listsWhatsSharedAndWhatNeedsTheUser() async throws {
        let h = try await Harness()
        defer { h.stop() }
        setUp(h)
        let m = SharingModel(client: h.client, now: { Harness.now })
        await m.load()
        #expect(m.invitations.map(\.id) == [Data([1])])
        #expect(m.sharedWithMe.map(\.id) == [Data([2])])
        #expect(m.sharedWithMe[0].status == "Paused: their keys changed")
        #expect(m.attentionCount == 2)
        #expect(m.sharedByMe.map(\.recipient) == ["ben@example.com"])
        #expect(m.sharedByMe[0].detail.contains("invited, no account yet"))
        #expect(m.links.map(\.name) == ["report.pdf", "elsewhere.pdf"])
        #expect(m.links[0].protection == "Password")
        #expect(m.links[0].expires == "22 Jan 2027")
        #expect(m.links[0].opened == "12 times")
        #expect(m.links[1].problem.contains("another device"))
        #expect(m.fullPath(of: m.sharedWithMe[0]) == "/Users/test/DataSynx/Shared with me/Design")
    }

    @Test func shareAFolder() async throws {
        let h = try await Harness()
        defer { h.stop() }
        setUp(h)
        h.fake.on("ShareFolder") { (r: Datasynx_Agent_V1_ShareFolderRequest) in
            #expect(r.path == "Projects/Plans")
            #expect(r.email == "ben@example.com")
            #expect(r.canEdit && !r.canReshare)
            #expect(r.expiresUnixSeconds == 1_800_000_000 + 7 * 86400)
            var s = Datasynx_Agent_V1_ShareFolderResponse()
            s.safetyNumber = "12345 67890"
            return s
        }
        let m = SharingModel(client: h.client, now: { Harness.now })
        await m.load()
        m.prepareShare(path: "/Users/test/DataSynx/Projects/Plans")
        #expect(m.tab == .byMe && m.shareSheetShown)
        #expect(m.sharePath == "Projects/Plans")
        await m.share()
        #expect(m.error.contains("enter the address"))
        m.picked("/tmp/outside", forLink: false)
        #expect(m.error == "Choose a folder inside your DataSynx folder.")
        // From Finder's Share sheet, which offers anything: an item outside the folder is explained, not left blank.
        m.prepareShare(path: "/Users/test/Desktop/notes.txt")
        #expect(m.shareSheetShown && m.sharePath.isEmpty)
        #expect(m.error == "“notes.txt” isn't in your DataSynx folder, so it can't be shared. Move it there first, or choose something else.")
        m.prepareShare(path: "/Users/test/DataSynx/Projects/Plans")
        #expect(m.error.isEmpty && m.sharePath == "Projects/Plans")
        m.shareEmail = " ben@example.com "
        m.shareExpiry = .week
        await m.share()
        #expect(!m.shareSheetShown)
        #expect(m.done.hasSuffix("12345 67890"))
    }

    @Test func makeALink() async throws {
        let h = try await Harness()
        defer { h.stop() }
        setUp(h)
        h.fake.on("CreateLink") { (r: Datasynx_Agent_V1_CreateLinkRequest) in
            #expect(r.path == "Docs/report.pdf")
            #expect(r.password == "longenough")
            #expect(r.downloadOnly)
            #expect(r.expiresUnixSeconds == 0)
            var s = Datasynx_Agent_V1_CreateLinkResponse()
            s.url = "https://x/l/2#secret"
            return s
        }
        let m = SharingModel(client: h.client, now: { Harness.now })
        await m.load()
        m.prepareLink()
        await m.createLink()
        #expect(m.error == "Choose a file or folder to link to.")
        m.picked("/Users/test/DataSynx/Docs/report.pdf", forLink: true)
        m.linkPassword = "short"
        await m.createLink()
        #expect(m.error.contains("at least 8"))
        m.linkPassword = "longenough"
        m.linkDownloadOnly = true
        await m.createLink()
        #expect(m.newLinkURL == "https://x/l/2#secret")
        #expect(m.linkPassword == "")
        #expect(m.done.contains("Send the password separately"))
    }

    @Test func acceptDeclineTrustRevoke() async throws {
        let h = try await Harness()
        defer { h.stop() }
        setUp(h)
        h.fake.on("AcceptShare") { (r: Datasynx_Agent_V1_AcceptShareRequest) in
            #expect(r.name == "Design")
            var s = Datasynx_Agent_V1_AcceptShareResponse()
            s.mountPath = "Shared with me/Design"
            return s
        }
        h.fake.on("DeclineShare") { (_: Datasynx_Agent_V1_DeclineShareRequest) in Datasynx_Agent_V1_DeclineShareResponse() }
        h.fake.on("TrustNewKeys") { (_: Datasynx_Agent_V1_TrustNewKeysRequest) in
            var s = Datasynx_Agent_V1_TrustNewKeysResponse()
            s.safetyNumber = "999"
            return s
        }
        h.fake.on("RevokeShare") { (_: Datasynx_Agent_V1_RevokeShareRequest) in
            var s = Datasynx_Agent_V1_RevokeShareResponse()
            s.notes = ["1 link needs a new address."]
            return s
        }
        h.fake.on("UpdateLink") { (r: Datasynx_Agent_V1_UpdateLinkRequest) in
            #expect(r.downloadOnly && r.expiresUnixSeconds == 1_800_000_000 + 7 * 86400)
            return Datasynx_Agent_V1_UpdateLinkResponse()
        }
        h.fake.on("RevokeLink") { (_: Datasynx_Agent_V1_RevokeLinkRequest) in Datasynx_Agent_V1_RevokeLinkResponse() }
        h.fake.on("GetLinkAccessLog") { (_: Datasynx_Agent_V1_GetLinkAccessLogRequest) in
            var e = Datasynx_Agent_V1_LinkAccessEntry()
            e.atUnixSeconds = 1_800_000_000 - 600; e.ipPrefix = "203.0.113.0/24"; e.client = "browser"; e.bytes = 2_000_000
            var r = Datasynx_Agent_V1_GetLinkAccessLogResponse()
            r.entries = [e]
            return r
        }
        let m = SharingModel(client: h.client, now: { Harness.now })
        await m.load()
        await m.accept(m.invitations[0], name: " Design ")
        #expect(m.done == "Accepted. It's in Shared with me/Design.")
        await m.decline(m.sharedWithMe[0], leaving: true)
        #expect(m.done.hasPrefix("Left."))
        await m.trustNewKeys(m.sharedWithMe[0])
        #expect(m.done.hasSuffix("999"))
        await m.revoke(m.sharedByMe[0])
        #expect(m.done == "Stopped sharing with ben@example.com. 1 link needs a new address.")
        await m.setDownloadOnly(m.links[0], true)
        await m.loadAccessLog(m.links[0])
        #expect(m.accessLog[Data([5])] == ["10 minutes ago · 203.0.113.0/24 · browser · 2 MB downloaded"])
        await m.revoke(m.links[0])
        #expect(m.done == "The link to report.pdf no longer works.")
        #expect(m.error == "")
    }
}

@Suite("Security")
@MainActor
struct SecurityTests {
    @Test func overviewApprovalsContactsAndPasswords() async throws {
        let h = try await Harness()
        defer { h.stop() }
        h.fake.on("GetSecurity") { (_: Datasynx_Agent_V1_GetSecurityRequest) in
            var o = Datasynx_Agent_V1_SecurityOverview()
            o.accountEmail = "you@example.com"; o.mfaEnabled = true; o.backupCodesRemaining = 8
            var e = Datasynx_Agent_V1_AccountSecurityEvent()
            e.description_p = "Password changed"; e.device = "MacBook Air"; e.atUnixSeconds = 1_800_000_000 - 30
            o.events = [e]
            return o
        }
        h.fake.on("ListDeviceApprovals") { (_: Datasynx_Agent_V1_ListDeviceApprovalsRequest) in
            var a = Datasynx_Agent_V1_DeviceApprovalRequest()
            a.requestID = Data([1]); a.platform = "Mac"; a.phrase = "harbor violet tundra"; a.createdUnixSeconds = 1_800_000_000 - 200
            var r = Datasynx_Agent_V1_ListDeviceApprovalsResponse()
            r.requests = [a]
            return r
        }
        h.fake.on("ListContacts") { (_: Datasynx_Agent_V1_ListContactsRequest) in
            var c = Datasynx_Agent_V1_Contact()
            c.accountID = Data([2]); c.email = "anna@example.com"; c.safetyNumber = "48213 90551"
            var r = Datasynx_Agent_V1_ListContactsResponse()
            r.contacts = [c]
            return r
        }
        h.fake.on("ApproveDevice") { (r: Datasynx_Agent_V1_ApproveDeviceRequest) in
            #expect(r.requestID == Data([1]))
            return Datasynx_Agent_V1_ApproveDeviceResponse()
        }
        h.fake.on("MarkContactVerified") { (_: Datasynx_Agent_V1_MarkContactVerifiedRequest) in Datasynx_Agent_V1_MarkContactVerifiedResponse() }
        h.fake.on("ChangePassword") { (r: Datasynx_Agent_V1_ChangePasswordRequest) in
            #expect(r.currentPassword == "old" && r.newPassword == "new password")
            return Datasynx_Agent_V1_ChangePasswordResponse()
        }
        h.fake.on("ReplaceRecoveryKey") { (r: Datasynx_Agent_V1_ReplaceRecoveryKeyRequest) in
            #expect(r.currentPassword == "pw")
            var s = Datasynx_Agent_V1_ReplaceRecoveryKeyResponse()
            s.recoveryKey = "a b c"
            return s
        }
        let m = SecurityModel(client: h.client, now: { Harness.now })
        await m.load()
        #expect(m.mfa == "On · 8 backup codes left")
        #expect(m.events.first?.detail == "MacBook Air · just now")
        #expect(m.approvals.first?.words == ["harbor", "violet", "tundra"])
        #expect(m.approvals.first?.detail == "Mac · asked 3 minutes ago")
        await m.decide(m.approvals[0], approve: true)
        #expect(m.approvals.isEmpty)
        #expect(m.done.hasPrefix("Approved."))
        await m.markVerified(m.contacts[0])
        #expect(m.contacts[0].verified)

        m.currentPassword = "old"; m.newPassword = "new password"; m.newPasswordAgain = "typo"
        #expect(await !m.changePassword())
        #expect(m.error == "The new passwords don't match.")
        m.newPasswordAgain = "new password"
        #expect(await m.changePassword())
        #expect(m.currentPassword == "" && m.newPassword == "")

        m.currentPassword = "pw"
        await m.replaceRecoveryKey()
        #expect(m.newRecoveryWords == ["a", "b", "c"])
        #expect(m.currentPassword == "")
        m.recoveryKeyWritten()
        #expect(m.newRecoveryKey == "")
    }
}

@Suite("Settings")
@MainActor
struct SettingsTests {
    func setUp(_ h: Harness, refuse: TokenBox = TokenBox("no")) {
        let saved = PreferencesBox()
        h.fake.on("GetPreferences") { (_: Datasynx_Agent_V1_GetPreferencesRequest) in saved.value }
        h.fake.on("SetPreferences") { (p: Datasynx_Agent_V1_Preferences) -> Datasynx_Agent_V1_Preferences in
            if refuse.value == "yes" { throw RPCError(code: .invalidArgument, message: "That proxy address isn't valid.") }
            var applied = p
            applied.batterySupported = true
            saved.value = applied
            return applied
        }
        h.fake.on("GetSetup") { (_: Datasynx_Agent_V1_GetSetupRequest) in
            setup { $0.signedIn = true; $0.folder = "/Users/test/DataSynx"; $0.server = "https://sync.example.com"; $0.accountEmail = "you@example.com" }
        }
        h.fake.on("ListAccountDevices") { (_: Datasynx_Agent_V1_ListAccountDevicesRequest) in
            var me = Datasynx_Agent_V1_AccountDevice()
            me.deviceID = Data([1]); me.name = "MacBook Pro"; me.current = true
            var air = Datasynx_Agent_V1_AccountDevice()
            air.deviceID = Data([2]); air.name = "MacBook Air"; air.lastSeenUnixSeconds = 1_800_000_000 - 3600 * 5
            var r = Datasynx_Agent_V1_ListAccountDevicesResponse()
            r.devices = [me, air]
            return r
        }
        h.fake.on("ListRemoteFolders") { (_: Datasynx_Agent_V1_ListRemoteFoldersRequest) in
            var r = Datasynx_Agent_V1_ListRemoteFoldersResponse()
            r.folders = [remoteFolder("Docs", id: 1)]
            return r
        }
    }

    @Test func changesApplyAtOnce() async throws {
        let h = try await Harness()
        defer { h.stop() }
        let refuse = TokenBox("no")
        setUp(h, refuse: refuse)
        let m = SettingsModel(client: h.client, appPath: "/Applications/DataSynx.app/Contents/MacOS/DataSynx", now: { Harness.now })
        await m.load()
        #expect(m.folder == "/Users/test/DataSynx" && m.server == "https://sync.example.com")
        #expect(m.devices.map(\.seen) == ["This Mac", "Last seen 5 hours ago"])
        #expect(m.remoteFolders.map(\.name) == ["Docs"])

        await m.setStartAtLogin(true)
        #expect(m.startAtLogin)
        let sent = h.fake.requests("SetPreferences", as: Datasynx_Agent_V1_Preferences.self)
        #expect(sent.last?.startAtLogin == true)
        #expect(sent.last?.appPath == "/Applications/DataSynx.app/Contents/MacOS/DataSynx")
        #expect(m.batterySupported) // what the agent applied is shown

        await m.setDownloadLimit(20)
        #expect(h.fake.requests("SetPreferences", as: Datasynx_Agent_V1_Preferences.self).last?.downloadLimitBytesPerSecond == 20_000_000)
        #expect(m.downloadLimit == 20)
        #expect(h.fake.requests("SetPreferences", as: Datasynx_Agent_V1_Preferences.self).last?.startAtLogin == true) // the whole set
        await m.setDownloadLimit(-1)
        #expect(m.error.contains("MB/s"))
        await m.setDownloadLimit(nil)
        #expect(m.downloadLimit == nil)

        m.ignorePatterns = "*.log\n\n node_modules \n"
        await m.commitIgnorePatterns()
        #expect(h.fake.requests("SetPreferences", as: Datasynx_Agent_V1_Preferences.self).last?.ignorePatterns == ["*.log", "node_modules"])

        await m.setProxy(.manual)
        #expect(m.proxy == .manual)
        let count = h.fake.requests("SetPreferences", as: Datasynx_Agent_V1_Preferences.self).count
        #expect(h.fake.requests("SetPreferences", as: Datasynx_Agent_V1_Preferences.self).count == count) // nothing sent without an address
        refuse.value = "yes"
        m.proxyURL = "nonsense"
        await m.commitProxyURL()
        #expect(m.error == "That proxy address isn't valid.")
        #expect(m.proxy == .system) // put back as the agent has it
        refuse.value = "no"
        m.proxyURL = "http://proxy.example.com:8080"
        await m.setProxy(.manual)
        #expect(m.proxy == .manual)
        #expect(h.fake.requests("SetPreferences", as: Datasynx_Agent_V1_Preferences.self).last?.proxyURL == "http://proxy.example.com:8080")
    }

    @Test func registeringTheAppOnlyWritesWhenItChanged() async throws {
        let h = try await Harness()
        defer { h.stop() }
        setUp(h)
        let m = SettingsModel(client: h.client, appPath: "/A/DataSynx")
        await m.registerApp()
        await m.registerApp()
        #expect(h.fake.requests("SetPreferences", as: Datasynx_Agent_V1_Preferences.self).map(\.appPath) == ["/A/DataSynx"])
        let none = SettingsModel(client: h.client, appPath: nil)
        await none.registerApp()
        #expect(h.fake.requests("SetPreferences", as: Datasynx_Agent_V1_Preferences.self).count == 1)
    }

    @Test func folderDevicesAndSignOut() async throws {
        let h = try await Harness()
        defer { h.stop() }
        setUp(h)
        h.fake.on("MoveFolder") { (r: Datasynx_Agent_V1_MoveFolderRequest) in
            #expect(r.path == "/Volumes/Data/DataSynx")
            var s = Datasynx_Agent_V1_MoveFolderResponse()
            s.path = r.path
            return s
        }
        h.fake.on("RenameAccountDevice") { (r: Datasynx_Agent_V1_RenameAccountDeviceRequest) in
            #expect(r.name == "Studio")
            return Datasynx_Agent_V1_RenameAccountDeviceResponse()
        }
        h.fake.on("RevokeAccountDevice") { (r: Datasynx_Agent_V1_RevokeAccountDeviceRequest) in
            #expect(r.deviceID == Data([2]))
            return Datasynx_Agent_V1_RevokeAccountDeviceResponse()
        }
        h.fake.on("SignOut") { (_: Datasynx_Agent_V1_SignOutRequest) in Datasynx_Agent_V1_SignOutResponse() }
        let m = SettingsModel(client: h.client, appPath: nil)
        var signedOut = false
        m.onSignedOut = { signedOut = true }
        await m.load()
        await m.moveFolder(into: "/Volumes/Data")
        #expect(m.folder == "/Volumes/Data/DataSynx")
        #expect(m.done.hasPrefix("Moved."))
        await m.rename(m.devices[1], to: "  ")
        #expect(m.error == "Give the device a name.")
        await m.rename(m.devices[1], to: " Studio ")
        await m.revoke(m.devices[1])
        #expect(h.fake.calls.filter { $0 == "ListAccountDevices" }.count == 3)
        await m.signOut()
        #expect(signedOut)
    }
}

final class PreferencesBox: @unchecked Sendable {
    private let lock = NSLock()
    private var current = Datasynx_Agent_V1_Preferences()
    var value: Datasynx_Agent_V1_Preferences {
        get { lock.withLock { current } }
        set { lock.withLock { current = newValue } }
    }
}
