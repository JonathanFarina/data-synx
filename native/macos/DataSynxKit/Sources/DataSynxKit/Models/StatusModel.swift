import DataSynxAgentAPI
import Foundation
import GRPCCore

public typealias AgentStatus = Datasynx_Agent_V1_AgentStatus
public typealias SyncState = Datasynx_Agent_V1_SyncState

/// One line of recent activity.
public struct ActivityRow: Identifiable, Equatable, Sendable {
    public let id: Int
    public let fullPath: String
    public let name: String
    public let folder: String
    public let verb: String
    public let when: String
}

/// The menu bar's and the Overview's status (F-8.18): the agent's state as it changes, transfers, recent activity, notices.
@MainActor
@Observable
public final class StatusModel: AgentCalling {
    public static let activityShown = 10

    public var busy = false
    public var error = ""
    public private(set) var status = AgentStatus()
    public private(set) var activity: [ActivityRow] = []

    private let client: AgentClient
    private let now: @Sendable () -> Date
    /// Called when the agent says it's signed out (the app goes back to onboarding).
    var onSignedOut: (@MainActor () -> Void)?
    /// Called when the state, the pending count or the problem counts change (the app refreshes its badges).
    var onChange: (@MainActor () -> Void)?

    public init(client: AgentClient, now: @escaping @Sendable () -> Date = Date.init) {
        self.client = client
        self.now = now
    }

    public enum Kind: Sendable { case ok, busy, paused, offline, attention }

    public var kind: Kind {
        switch status.state {
        case .upToDate: return .ok
        case .syncing: return .busy
        case .paused: return .paused
        case .offline: return .offline
        case .unspecified: return .busy
        default: return .attention
        }
    }

    public var isPaused: Bool { status.state == .paused }
    public var syncRoot: String { status.syncRoot }

    public var headline: String {
        switch status.state {
        case .upToDate: return "Up to date"
        case .syncing:
            return status.filesPending == 0 ? "Syncing…" : "Syncing \(Format.count(Int(status.filesPending), "file", "files"))"
        case .paused: return status.pausedReason.isEmpty ? "Syncing is paused" : "Paused \(status.pausedReason)"
        case .offline: return "Offline"
        case .error: return "Can't sync"
        case .waitingForConfirmation: return "Waiting for you"
        case .signedOut: return "Signed out"
        default: return "Starting…"
        }
    }

    public var detail: String {
        switch status.state {
        case .error where !status.error.isEmpty: return status.error
        case .offline: return "It syncs again when the connection is back."
        case .paused: return "Nothing uploads or downloads until you resume. Changes are still noted."
        case .waitingForConfirmation:
            let files = status.hasMassDelete ? Int(status.massDelete.files) : 0
            return "\(Format.count(files, "file was", "files were")) deleted here at once. Decide in Problems."
        default:
            var parts: [String] = []
            if !status.syncRoot.isEmpty { parts.append(Self.tilde(status.syncRoot)) }
            if !transfers.isEmpty { parts.append(transfers) }
            return parts.joined(separator: " · ")
        }
    }

    /// "↑ 4.2 MB/s · ↓ 1 MB/s · about 2 minutes left", while syncing with something moving.
    public var transfers: String {
        guard status.state == .syncing, status.uploadBytesPerSecond > 0 || status.downloadBytesPerSecond > 0 else { return "" }
        var parts: [String] = []
        if status.uploadBytesPerSecond > 0 { parts.append("↑ \(Format.size(status.uploadBytesPerSecond))/s") }
        if status.downloadBytesPerSecond > 0 { parts.append("↓ \(Format.size(status.downloadBytesPerSecond))/s") }
        let rate = status.uploadBytesPerSecond + status.downloadBytesPerSecond
        if status.bytesPending > 0, rate > 0 {
            parts.append(Format.timeLeft(seconds: (Double(status.bytesPending) / Double(rate)).rounded(.up)))
        }
        return parts.joined(separator: " · ")
    }

    /// Items the user should look at: conflicts, can't-sync items and a held mass delete.
    public var problemCount: Int {
        Int(status.conflicts) + Int(status.unsyncable) + (status.state == .waitingForConfirmation ? 1 : 0)
    }

    public var notices: [String] { status.notices }

    nonisolated static func tilde(_ path: String) -> String {
        let home = FileManager.default.homeDirectoryForCurrentUser.path(percentEncoded: false)
        let base = home.hasSuffix("/") ? String(home.dropLast()) : home
        return path.hasPrefix(base + "/") ? "~" + path.dropFirst(base.count) : path
    }

    /// Follows the agent's status until cancelled or signed out, reconnecting every 2 seconds if the stream ends.
    public func watch() async {
        while !Task.isCancelled {
            do {
                let signedOut = try await client.watchStatus(Datasynx_Agent_V1_WatchStatusRequest()) { response in
                    for try await next in response.messages {
                        if try await self.receive(next) { return true }
                    }
                    return false
                }
                if signedOut { return }
            } catch let rpc as RPCError where rpc.code == .cancelled {
                return
            } catch {
                if Task.isCancelled { return }
                self.error = describe(error)
            }
            try? await Task.sleep(for: .seconds(2))
        }
    }

    /// Applies one status from the stream. - Returns: whether the agent is signed out (watching ends).
    private func receive(_ next: AgentStatus) async throws -> Bool {
        var next = next
        if next.state == .signedOut {
            // Signed out, or signed in with the session not started yet (the agent just started).
            let setup = try await client.getSetup(Datasynx_Agent_V1_GetSetupRequest())
            if !setup.signedIn {
                apply(next)
                onSignedOut?()
                return true
            }
            next = AgentStatus()
        }
        let changed = (status.state, status.filesPending, status.conflicts, status.unsyncable) != (next.state, next.filesPending, next.conflicts, next.unsyncable)
        apply(next)
        if changed || activity.isEmpty {
            await refreshActivity()
        }
        if changed { onChange?() }
        return false
    }

    func apply(_ next: AgentStatus) {
        error = ""
        status = next
    }

    public func refreshActivity() async {
        do {
            var request = Datasynx_Agent_V1_ListActivityRequest()
            request.limit = UInt32(Self.activityShown)
            let recent = try await client.listActivity(request)
            let at = now()
            activity = recent.activity.enumerated().map { index, a in
                let (name, folder) = SyncPaths.nameAndFolder(a.path, root: status.syncRoot)
                return ActivityRow(id: index, fullPath: a.path, name: name, folder: folder, verb: Self.verb(a.kind), when: Format.ago(unixMs: a.unixMs, now: at))
            }
        } catch {
            // not syncing (yet), or stopping: nothing to list
        }
    }

    static func verb(_ kind: Datasynx_Agent_V1_ActivityKind) -> String {
        switch kind {
        case .uploaded: return "Uploaded"
        case .downloaded: return "Downloaded"
        case .deleted: return "Moved to Trash"
        case .removed: return "Removed (deleted elsewhere)"
        case .moved: return "Moved"
        default: return "Changed"
        }
    }

    public func togglePause() async {
        if isPaused {
            await run { _ = try await client.resume(Datasynx_Agent_V1_ResumeRequest()) }
        } else {
            await run { _ = try await client.pause(Datasynx_Agent_V1_PauseRequest()) }
        }
    }
}
