import DataSynxAgentAPI
import Foundation
import GRPCCore

/// What a failed agent call means for the user. Mirrors the Avalonia app's `ViewModelBase.Describe`.
public func describe(_ error: any Error) -> String {
    if let rpc = error as? RPCError {
        switch rpc.code {
        case .unavailable:
            return "DataSynx's background service isn't answering. It may be starting; try again in a moment."
        case .unauthenticated where rpc.message.isEmpty:
            return "That didn't work. Check what you typed and try again."
        default:
            return rpc.message.isEmpty ? "Something went wrong. Try again." : rpc.message
        }
    }
    return "Something went wrong. Try again."
}

/// A screen model that calls the agent: `busy` while a call runs, `error` when one fails.
@MainActor
public protocol AgentCalling: AnyObject {
    var busy: Bool { get set }
    var error: String { get set }
}

extension AgentCalling {
    /// Runs `work`, showing it as busy, and puts a failure into `error`.
    /// - Returns: whether it worked.
    @discardableResult
    public func run(_ work: () async throws -> Void) async -> Bool {
        busy = true
        error = ""
        defer { busy = false }
        do {
            try await work()
            return true
        } catch {
            self.error = describe(error)
            return false
        }
    }
}

/// Sizes, speeds, times left and "ago", worded as the Avalonia app words them.
public enum Format {
    public static func size(_ bytes: UInt64) -> String {
        switch bytes {
        case ..<1000: return "\(bytes) B"
        case ..<1_000_000: return String(format: "%.1f KB", Double(bytes) / 1e3).replacingOccurrences(of: ".0 ", with: " ")
        case ..<1_000_000_000: return String(format: "%.1f MB", Double(bytes) / 1e6).replacingOccurrences(of: ".0 ", with: " ")
        default: return String(format: "%.2f GB", Double(bytes) / 1e9).replacingOccurrences(of: ".00 ", with: " ")
        }
    }

    public static func timeLeft(seconds: Double) -> String {
        switch seconds {
        case ..<60: return "less than a minute left"
        case ..<90: return "about a minute left"
        case ..<3600: return "about \(Int((seconds / 60).rounded())) minutes left"
        case ..<5400: return "about an hour left"
        default: return "about \(Int((seconds / 3600).rounded())) hours left"
        }
    }

    public static func ago(_ seconds: Double) -> String {
        switch seconds {
        case ..<60: return "just now"
        case ..<120: return "a minute ago"
        case ..<3600: return "\(Int(seconds / 60)) minutes ago"
        case ..<7200: return "an hour ago"
        case ..<86400: return "\(Int(seconds / 3600)) hours ago"
        case ..<172_800: return "yesterday"
        default: return "\(Int(seconds / 86400)) days ago"
        }
    }

    public static func ago(unixSeconds: Int64, now: Date) -> String {
        ago(now.timeIntervalSince1970 - Double(unixSeconds))
    }

    public static func ago(unixMs: Int64, now: Date) -> String {
        ago(now.timeIntervalSince1970 - Double(unixMs) / 1000)
    }

    /// "never expires", "expired" or "expires 3 Dec 2026".
    public static func expiry(unixSeconds: Int64, now: Date) -> String {
        if unixSeconds == 0 { return "never expires" }
        let date = Date(timeIntervalSince1970: Double(unixSeconds))
        if date <= now { return "expired" }
        return "expires " + day(date)
    }

    public static func day(_ date: Date) -> String {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_GB")
        f.dateFormat = "d MMM yyyy"
        return f.string(from: date)
    }

    /// "Saturday 5 December".
    public static func longDay(_ date: Date) -> String {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_GB")
        f.dateFormat = "EEEE d MMMM"
        return f.string(from: date)
    }

    /// "1 file" / "3 files".
    public static func count(_ n: Int, _ one: String, _ many: String) -> String {
        n == 1 ? "1 \(one)" : "\(n.formatted()) \(many)"
    }
}

/// Paths relative to the sync folder, with '/'.
public enum SyncPaths {
    /// `path` relative to `root` ('/'-separated), or nil if it isn't inside it (or is the root itself). A relative
    /// `path` is taken as already relative to the sync folder.
    public static func relative(_ path: String, to root: String) -> String? {
        if !path.hasPrefix("/") {
            let trimmed = path.trimmingCharacters(in: CharacterSet(charactersIn: "/"))
            return trimmed.isEmpty ? nil : trimmed
        }
        guard !root.isEmpty else { return nil }
        let base = URL(filePath: root).standardizedFileURL.path(percentEncoded: false)
        let full = URL(filePath: path).standardizedFileURL.path(percentEncoded: false)
        let prefix = base.hasSuffix("/") ? base : base + "/"
        guard full.hasPrefix(prefix) else { return nil }
        let rest = String(full.dropFirst(prefix.count)).trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        return rest.isEmpty ? nil : rest
    }

    /// The file's name, and its folder (relative to `root` where it's inside it).
    public static func nameAndFolder(_ fullPath: String, root: String) -> (name: String, folder: String) {
        let url = URL(filePath: fullPath)
        let folder = url.deletingLastPathComponent().path(percentEncoded: false)
        let shown = relative(folder, to: root) ?? (folder.trimmingCharacters(in: CharacterSet(charactersIn: "/")) == root.trimmingCharacters(in: CharacterSet(charactersIn: "/")) ? "" : folder)
        return (url.lastPathComponent, shown)
    }
}

/// Opens files and folders, and copies text: the parts of the OS a model asks for (tests use a recorder).
@MainActor
public protocol Desktop: AnyObject {
    func open(path: String)
    func reveal(path: String)
    func openURL(_ url: String)
    func copy(_ text: String)
}
