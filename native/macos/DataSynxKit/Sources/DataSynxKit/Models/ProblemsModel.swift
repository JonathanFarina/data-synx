import DataSynxAgentAPI
import Foundation

/// A conflict: where the item was, and where this device's version went.
public struct ConflictRow: Identifiable, Equatable, Sendable {
    public let id: Int64
    public let path: String
    public let copyPath: String
    public let explanation: String
    public let when: String
}

/// Something that can't sync on this device, and why.
public struct UnsyncableRow: Identifiable, Equatable, Sendable {
    public var id: String { path }
    public let path: String
    public let explanation: String
}

/// Problems (F-8.18): Conflicts, Can't Sync, and Waiting for You (the mass-delete guard).
@MainActor
@Observable
public final class ProblemsModel: AgentCalling {
    public enum Tab: String, CaseIterable, Sendable { case conflicts, cantSync, waiting }

    public var busy = false
    public var error = ""
    public var done = ""
    public var tab: Tab = .conflicts
    public private(set) var syncRoot = ""
    public private(set) var conflicts: [ConflictRow] = []
    public private(set) var unsyncable: [UnsyncableRow] = []
    /// With the guard holding a plan: how many files, of how many.
    public private(set) var massDelete: (files: UInt64, total: UInt64)? = nil

    private let client: AgentClient
    private let now: @Sendable () -> Date

    public init(client: AgentClient, now: @escaping @Sendable () -> Date = Date.init) {
        self.client = client
        self.now = now
    }

    public var massDeleteText: String {
        guard let m = massDelete else { return "" }
        return "\(m.files.formatted()) of your \(m.total.formatted()) files were deleted on this Mac at once. DataSynx paused before deleting them from your account (and every device), in case that wasn't meant to happen."
    }

    public func load() async {
        await run {
            let status = try await client.getStatus(Datasynx_Agent_V1_GetStatusRequest())
            syncRoot = status.syncRoot
            massDelete = status.state == .waitingForConfirmation && status.hasMassDelete ? (status.massDelete.files, status.massDelete.total) : nil
            let at = now()
            conflicts = try await client.listConflicts(Datasynx_Agent_V1_ListConflictsRequest()).conflicts.map { c in
                ConflictRow(
                    id: c.id, path: c.path, copyPath: c.copyPath,
                    explanation: c.kind == .name
                        ? "Something else took this name, so yours was renamed to \(c.copyPath)."
                        : "Changed here and on another device at the same time. Both are kept: yours is \(c.copyPath).",
                    when: Format.ago(unixMs: c.detectedUnixMs, now: at))
            }
            unsyncable = try await client.listUnsyncable(Datasynx_Agent_V1_ListUnsyncableRequest()).items.map { u in
                UnsyncableRow(path: u.path, explanation: Self.explain(u.reason))
            }
        }
    }

    static func explain(_ reason: Datasynx_Agent_V1_UnsyncableReason) -> String {
        switch reason {
        case .name: return "Its name can't be used on this Mac (a character or name the system doesn't allow, or two names that differ only in case). Rename it on the device that has it."
        case .specialFile: return "It's a symbolic link or another special file, which DataSynx doesn't sync."
        case .pending: return "It's still being written, or can't be read yet. It syncs once it's finished and readable."
        default: return "It can't sync on this Mac."
        }
    }

    public func dismiss(_ conflict: ConflictRow) async {
        var request = Datasynx_Agent_V1_DismissConflictRequest()
        request.id = conflict.id
        request.forget = true
        if await run({ _ = try await client.dismissConflict(request) }) {
            conflicts.removeAll { $0.id == conflict.id }
        }
    }

    public func decideMassDelete(proceed: Bool) async {
        var request = Datasynx_Agent_V1_ConfirmMassDeleteRequest()
        request.proceed = proceed
        if await run({ _ = try await client.confirmMassDelete(request) }) {
            massDelete = nil
            done = proceed ? "Deleting them from your account." : "Keeping them: they'll come back on this Mac."
        }
    }

    /// The full path of an item in the sync folder.
    public func fullPath(_ relative: String) -> String {
        URL(filePath: syncRoot).appending(path: relative).path(percentEncoded: false)
    }
}
