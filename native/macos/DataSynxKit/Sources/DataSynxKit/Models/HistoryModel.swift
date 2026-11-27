import DataSynxAgentAPI
import Foundation

public struct VersionRow: Identifiable, Equatable, Sendable {
    public let id: Data
    public let current: Bool
    public let when: String
    public let detail: String
}

public struct ServerTrashRow: Identifiable, Equatable, Sendable {
    public let id: Data
    public let path: String
    public let detail: String
}

public struct LocalTrashRow: Identifiable, Equatable, Sendable {
    public let id: String
    public let path: String
    public let detail: String
}

/// History & Trash (F-8.18, as F-8.5): a file's versions, the account's trash, and what was removed from this Mac.
@MainActor
@Observable
public final class HistoryModel: AgentCalling {
    public enum Tab: String, CaseIterable, Sendable { case versions, deleted, removed }

    public var busy = false
    public var error = ""
    public var done = ""
    public var tab: Tab = .versions
    public private(set) var syncRoot = ""
    /// The file whose history is shown, relative to the sync folder.
    public private(set) var historyPath = ""
    public private(set) var versions: [VersionRow] = []
    public private(set) var serverTrash: [ServerTrashRow] = []
    public private(set) var localTrash: [LocalTrashRow] = []

    private let client: AgentClient
    private let now: @Sendable () -> Date

    public init(client: AgentClient, now: @escaping @Sendable () -> Date = Date.init) {
        self.client = client
        self.now = now
    }

    public func load() async {
        await run {
            syncRoot = try await client.getStatus(Datasynx_Agent_V1_GetStatusRequest()).syncRoot
            try await loadTrash()
        }
    }

    private func loadTrash() async throws {
        let at = now()
        serverTrash = try await client.listServerTrash(Datasynx_Agent_V1_ListServerTrashRequest()).items
            .sorted { $0.deletedUnixSeconds > $1.deletedUnixSeconds }
            .map { t in
                ServerTrashRow(id: t.nodeID, path: t.path,
                               detail: (t.folder ? "Folder" : Format.size(t.size)) + " · deleted " + Format.ago(unixSeconds: t.deletedUnixSeconds, now: at))
            }
        localTrash = try await client.listLocalTrash(Datasynx_Agent_V1_ListLocalTrashRequest()).items.map { t in
            LocalTrashRow(id: t.id, path: t.originalPath, detail: (t.isFolder ? "Folder · " : "") + "removed " + Format.ago(unixMs: t.trashedUnixMs, now: at))
        }
    }

    /// Shows the history of `path` (full, or relative to the sync folder).
    public func showHistory(of path: String) async {
        tab = .versions
        done = ""
        if syncRoot.isEmpty {
            await run { syncRoot = try await client.getStatus(Datasynx_Agent_V1_GetStatusRequest()).syncRoot }
        }
        guard let relative = SyncPaths.relative(path, to: syncRoot) else {
            versions = []
            error = "Choose a file inside your DataSynx folder."
            return
        }
        historyPath = relative
        await loadVersions()
    }

    private func loadVersions() async {
        var request = Datasynx_Agent_V1_ListVersionsRequest()
        request.path = historyPath
        await run {
            let at = now()
            versions = try await client.listVersions(request).versions.map { v in
                let when = Format.ago(unixSeconds: v.createdUnixSeconds, now: at)
                let detail = [Format.size(v.size), v.byMe ? "by you" : "by someone you share with"].joined(separator: " · ")
                return VersionRow(id: v.versionID, current: v.current, when: when, detail: detail)
            }
        }
    }

    public func restore(_ version: VersionRow, asCopy: Bool) async {
        let path = historyPath
        var request = Datasynx_Agent_V1_RestoreVersionRequest()
        request.path = path
        request.versionID = version.id
        request.asCopy = asCopy
        let ok = await run {
            let restored = try await client.restoreVersion(request)
            done = restored.path == path ? "Restored \(path) to the version from \(version.when)." : "Restored as \(restored.path)."
        }
        if ok { await loadVersions() } // the restore is the new current version (or the copy a new file)
    }

    public func restore(_ entry: ServerTrashRow) async {
        var request = Datasynx_Agent_V1_RestoreFromServerTrashRequest()
        request.nodeIds = [entry.id]
        if await run({ _ = try await client.restoreFromServerTrash(request) }) {
            done = "Restored \(entry.path)."
            serverTrash.removeAll { $0.id == entry.id }
        }
    }

    public func purge(_ entry: ServerTrashRow) async {
        var request = Datasynx_Agent_V1_PurgeFromServerTrashRequest()
        request.nodeIds = [entry.id]
        if await run({ _ = try await client.purgeFromServerTrash(request) }) {
            done = "Deleted \(entry.path) for good."
            serverTrash.removeAll { $0.id == entry.id }
        }
    }

    public func putBack(_ entry: LocalTrashRow) async {
        var request = Datasynx_Agent_V1_RestoreLocalTrashRequest()
        request.id = entry.id
        await run {
            let restored = try await client.restoreLocalTrash(request).restored
            done = restored ? "Put \(entry.path) back. It syncs again from this Mac." : "\(entry.path) couldn't be put back: something is in its place now."
            if restored { localTrash.removeAll { $0.id == entry.id } }
        }
    }
}
