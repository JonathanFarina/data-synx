import DataSynxAgentAPI
import Foundation

/// A share someone gave this account: an invitation, or one already accepted.
public struct ReceivedShareRow: Identifiable, Equatable, Sendable {
    public let id: Data
    public let owner: String
    public let granter: String
    public let title: String
    public let access: String
    public let detail: String
    public let mountPath: String
    public let safetyNumber: String
    public let keysChanged: Bool
    public let status: String
    /// The owner (or whoever shared it) is deleting their account (F-3.9): what to tell the user, else empty.
    public var leaving: String = ""
}

/// A share this account gave.
public struct OwnedShareRow: Identifiable, Equatable, Sendable {
    public let id: Data
    public let path: String
    public let recipient: String
    public let access: String
    public let detail: String
}

/// A public link.
public struct LinkRow: Identifiable, Equatable, Sendable {
    public let id: Data
    public let name: String
    public let url: String
    public let folder: Bool
    public let protection: String
    public let expires: String
    public let opened: String
    public let problem: String
    public let downloadOnly: Bool
    public let expiresUnixSeconds: Int64
}

/// How long a share or link lasts.
public enum Expiry: Int, CaseIterable, Identifiable, Sendable {
    case never = 0, day = 1, week = 7, month = 30
    public var id: Int { rawValue }
    public var label: String {
        switch self {
        case .never: return "Never"
        case .day: return "In 1 day"
        case .week: return "In 7 days"
        case .month: return "In 30 days"
        }
    }
    func unixSeconds(from now: Date) -> Int64 {
        self == .never ? 0 : Int64(now.addingTimeInterval(Double(rawValue) * 86400).timeIntervalSince1970)
    }
}

/// Sharing (F-8.18, as F-8.7): Shared with Me (invitations first), Shared by Me (with the Share Folder sheet), and Links
/// (with the New Link sheet).
@MainActor
@Observable
public final class SharingModel: AgentCalling {
    public enum Tab: String, CaseIterable, Sendable { case withMe, byMe, links }

    public var busy = false
    public var error = ""
    public var done = ""
    public var tab: Tab = .withMe
    public private(set) var syncRoot = ""
    public private(set) var invitations: [ReceivedShareRow] = []
    public private(set) var sharedWithMe: [ReceivedShareRow] = []
    public private(set) var sharedByMe: [OwnedShareRow] = []
    public private(set) var links: [LinkRow] = []
    /// A link's access log, once asked for.
    public private(set) var accessLog: [Data: [String]] = [:]

    // The Share Folder sheet.
    public var shareSheetShown = false
    public var sharePath = ""
    public var shareEmail = ""
    public var shareCanEdit = true
    public var shareCanReshare = false
    public var shareExpiry: Expiry = .never

    // The New Link sheet.
    public var linkSheetShown = false
    public var linkPath = ""
    public var linkPassword = ""
    public var linkExpiry: Expiry = .never
    public var linkDownloadOnly = false
    public private(set) var newLinkURL = ""

    private let client: AgentClient
    private let now: @Sendable () -> Date

    public init(client: AgentClient, now: @escaping @Sendable () -> Date = Date.init) {
        self.client = client
        self.now = now
    }

    /// What needs the user here: invitations, and shares paused because the granter's keys changed.
    public var attentionCount: Int { invitations.count + sharedWithMe.filter(\.keysChanged).count }

    public func load() async {
        await run {
            syncRoot = try await client.getStatus(Datasynx_Agent_V1_GetStatusRequest()).syncRoot
            try await loadShares()
            try await loadLinks()
        }
    }

    private func loadShares() async throws {
        let at = now()
        let received = try await client.listShares(Datasynx_Agent_V1_ListSharesRequest()).shares
        invitations = received.filter { $0.status == .pending }.map { Self.row($0, now: at) }
        sharedWithMe = received.filter { $0.status == .active }.map { Self.row($0, now: at) }
        sharedByMe = try await client.listOwnedShares(Datasynx_Agent_V1_ListOwnedSharesRequest()).shares
            .filter { $0.status != .ended }
            .map { s in
                let status: String
                switch s.status {
                case .invited: status = "invited, no account yet"
                case .pending: status = "not accepted yet"
                default: status = ""
                }
                let detail = [s.canReshare ? "can share onward" : "", status, Format.expiry(unixSeconds: s.expiresUnixSeconds, now: at),
                              s.byMe ? "" : "shared onward by a recipient"].filter { !$0.isEmpty }.joined(separator: " · ")
                return OwnedShareRow(id: s.shareID, path: s.path.isEmpty ? "(not on this Mac)" : s.path, recipient: s.recipientEmail,
                                     access: s.canEdit ? "Can edit" : "Can view", detail: detail)
            }
    }

    static func row(_ s: Datasynx_Agent_V1_ReceivedShare, now: Date) -> ReceivedShareRow {
        let what = s.folder ? "a folder" : "a file"
        let title = !s.granterEmail.isEmpty && s.granterEmail != s.ownerEmail
            ? "\(s.granterEmail) shared \(what) of \(s.ownerEmail)'s"
            : "\(s.ownerEmail) shared \(what)"
        let detail = [s.canReshare ? "you can share it onward" : "", Format.expiry(unixSeconds: s.expiresUnixSeconds, now: now),
                      s.verified ? "safety number compared" : ""].filter { !$0.isEmpty }.joined(separator: " · ")
        let leaving = s.accountDeletionUnixSeconds > 0
        let status = leaving ? "Paused" : s.keysChanged ? "Paused: their keys changed" : (s.folder ? "Syncing" : "Listed (files aren't synced)")
        var row = ReceivedShareRow(id: s.shareID, owner: s.ownerEmail, granter: s.granterEmail.isEmpty ? s.ownerEmail : s.granterEmail,
                                   title: title, access: s.canEdit ? "Can edit" : "Can view", detail: detail,
                                   mountPath: s.mountPath, safetyNumber: s.safetyNumber, keysChanged: s.keysChanged, status: status)
        if leaving {
            let on = Format.longDay(Date(timeIntervalSince1970: TimeInterval(s.accountDeletionUnixSeconds)))
            row.leaving = "\(row.granter) is deleting their account. This \(s.folder ? "folder" : "file") is paused, and on \(on) it stops being shared with you. Copy anything you want to keep into your own folders before then."
        }
        return row
    }

    private func loadLinks() async throws {
        let at = now()
        links = try await client.listLinks(Datasynx_Agent_V1_ListLinksRequest()).links.filter { $0.status != .revoked }.map { l in
            let problem: String
            switch l.status {
            case .expired: problem = "Expired: it opens nothing. Revoke it, or make a new one."
            case .takenDown: problem = "Taken down by the service's operators: it opens nothing."
            case .needsNewAddress: problem = "Stopped working when the folder got a new key (a share of it ended). Make a new link."
            default: problem = l.url.isEmpty ? "Made on another device: its address is only there." : ""
            }
            let protection = [l.passwordProtected ? "Password" : "", l.downloadOnly ? "Download only" : ""].filter { !$0.isEmpty }.joined(separator: ", ")
            return LinkRow(id: l.linkID, name: l.path.isEmpty ? "(not on this Mac)" : l.path, url: l.url, folder: l.folder,
                           protection: protection.isEmpty ? "None" : protection,
                           expires: l.expiresUnixSeconds == 0 ? "Never" : (Format.expiry(unixSeconds: l.expiresUnixSeconds, now: at) == "expired" ? "Expired" : Format.day(Date(timeIntervalSince1970: Double(l.expiresUnixSeconds)))),
                           opened: l.opens == 1 ? "Once" : "\(l.opens) times", problem: problem,
                           downloadOnly: l.downloadOnly, expiresUnixSeconds: l.expiresUnixSeconds)
        }
    }

    // MARK: Opening the sheets (also from datasynx: links and the Finder extension)

    public func prepareShare(path: String = "") {
        tab = .byMe
        sharePath = SyncPaths.relative(path, to: syncRoot) ?? ""
        shareEmail = ""
        error = Self.outside(path, sharePath, what: "shared")
        shareSheetShown = true
    }

    public func prepareLink(path: String = "") {
        tab = .links
        linkPath = SyncPaths.relative(path, to: syncRoot) ?? ""
        linkPassword = ""
        newLinkURL = ""
        error = Self.outside(path, linkPath, what: "linked to")
        linkSheetShown = true
    }

    /// For an item handed over from Finder (its Share sheet offers anything): say why it isn't filled in.
    private static func outside(_ path: String, _ relative: String, what: String) -> String {
        guard !path.isEmpty, relative.isEmpty else { return "" }
        let name = (path as NSString).lastPathComponent
        return "“\(name.isEmpty ? path : name)” isn't in your DataSynx folder, so it can't be \(what). Move it there first, or choose something else."
    }

    /// A folder or file picked in a panel: relative to the sync folder, or an error if it's outside.
    public func picked(_ path: String, forLink: Bool) {
        guard let relative = SyncPaths.relative(path, to: syncRoot) else {
            error = forLink ? "Choose something inside your DataSynx folder." : "Choose a folder inside your DataSynx folder."
            return
        }
        error = ""
        if forLink { linkPath = relative } else { sharePath = relative }
    }

    // MARK: Actions

    public func share() async {
        done = ""
        let email = shareEmail.trimmingCharacters(in: .whitespacesAndNewlines)
        let path = sharePath.trimmingCharacters(in: CharacterSet(charactersIn: "/ "))
        guard !email.isEmpty, !path.isEmpty else {
            error = "Choose a folder and enter the address to share it with."
            return
        }
        var request = Datasynx_Agent_V1_ShareFolderRequest()
        request.path = path
        request.email = email
        request.canEdit = shareCanEdit
        request.canReshare = shareCanReshare
        request.expiresUnixSeconds = shareExpiry.unixSeconds(from: now())
        let ok = await run {
            let r = try await client.shareFolder(request)
            done = r.invited
                ? "\(email) doesn't have an account yet. They've been emailed an invitation; sharing finishes once they sign up and this Mac is online."
                : "Shared \(path) with \(email). Compare this safety number with them to be sure it's really them: \(r.safetyNumber)"
            try await loadShares()
        }
        if ok {
            shareEmail = ""
            shareSheetShown = false
        }
    }

    public func createLink() async {
        done = ""
        newLinkURL = ""
        let path = linkPath.trimmingCharacters(in: CharacterSet(charactersIn: "/ "))
        guard !path.isEmpty else {
            error = "Choose a file or folder to link to."
            return
        }
        if !linkPassword.isEmpty, linkPassword.count < 8 {
            error = "A link's password needs at least 8 characters."
            return
        }
        var request = Datasynx_Agent_V1_CreateLinkRequest()
        request.path = path
        request.password = linkPassword
        request.expiresUnixSeconds = linkExpiry.unixSeconds(from: now())
        request.downloadOnly = linkDownloadOnly
        let hasPassword = !linkPassword.isEmpty
        let ok = await run {
            newLinkURL = try await client.createLink(request).url
            try await loadLinks()
        }
        if ok {
            linkPassword = ""
            done = hasPassword
                ? "Link made. Send the password separately from the link (a different app, or in person)."
                : "Link made. Anyone with it can open what it points to, so share it carefully."
        }
    }

    public func accept(_ invitation: ReceivedShareRow, name: String = "") async {
        var request = Datasynx_Agent_V1_AcceptShareRequest()
        request.shareID = invitation.id
        request.name = name.trimmingCharacters(in: .whitespacesAndNewlines)
        await run {
            let r = try await client.acceptShare(request)
            done = "Accepted. It's in \(r.mountPath)."
            try await loadShares()
        }
    }

    public func decline(_ share: ReceivedShareRow, leaving: Bool) async {
        var request = Datasynx_Agent_V1_DeclineShareRequest()
        request.shareID = share.id
        await run {
            _ = try await client.declineShare(request)
            done = leaving ? "Left. Its folder was removed from this Mac; the owner's copy is untouched." : "Declined."
            try await loadShares()
        }
    }

    public func trustNewKeys(_ share: ReceivedShareRow) async {
        var request = Datasynx_Agent_V1_TrustNewKeysRequest()
        request.shareID = share.id
        await run {
            let r = try await client.trustNewKeys(request)
            done = "Trusting \(share.granter)'s new keys. Safety number: \(r.safetyNumber)"
            try await loadShares()
        }
    }

    public func revoke(_ share: OwnedShareRow) async {
        var request = Datasynx_Agent_V1_RevokeShareRequest()
        request.shareID = share.id
        await run {
            let r = try await client.revokeShare(request)
            done = (["Stopped sharing with \(share.recipient)."] + r.notes).joined(separator: " ")
            try await loadShares()
            try await loadLinks()
        }
    }

    public func setDownloadOnly(_ link: LinkRow, _ downloadOnly: Bool) async {
        var request = Datasynx_Agent_V1_UpdateLinkRequest()
        request.linkID = link.id
        request.expiresUnixSeconds = link.expiresUnixSeconds
        request.downloadOnly = downloadOnly
        await run {
            _ = try await client.updateLink(request)
            try await loadLinks()
        }
    }

    public func revoke(_ link: LinkRow) async {
        var request = Datasynx_Agent_V1_RevokeLinkRequest()
        request.linkID = link.id
        await run {
            _ = try await client.revokeLink(request)
            done = "The link to \(link.name) no longer works."
            if newLinkURL == link.url { newLinkURL = "" }
            try await loadLinks()
        }
    }

    public func loadAccessLog(_ link: LinkRow) async {
        var request = Datasynx_Agent_V1_GetLinkAccessLogRequest()
        request.linkID = link.id
        await run {
            let at = now()
            let entries = try await client.getLinkAccessLog(request).entries.map { e in
                [Format.ago(unixSeconds: e.atUnixSeconds, now: at), e.ipPrefix, e.client, e.bytes > 0 ? "\(Format.size(e.bytes)) downloaded" : ""]
                    .filter { !$0.isEmpty }.joined(separator: " · ")
            }
            accessLog[link.id] = entries.isEmpty ? ["Nobody has opened it yet."] : entries
        }
    }

    /// Where an accepted share is on disk.
    public func fullPath(of share: ReceivedShareRow) -> String? {
        share.mountPath.isEmpty ? nil : URL(filePath: syncRoot).appending(path: share.mountPath).path(percentEncoded: false)
    }
}
