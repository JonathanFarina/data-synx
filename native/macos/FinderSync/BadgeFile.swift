// What the agent writes for Finder's badges (F-8.9, D-64): DataSynx.Agent.Daemon.FinderBadges. Foundation only, so the
// rules can be tested without Finder (Tests/main.swift, against the same fixture the agent's tests check).
import Foundation

/// The badges the extension shows.
enum Badge: String, CaseIterable {
    case synced
    case syncing
    case problem
    case paused

    /// The SF Symbol drawn for it.
    var symbol: String {
        switch self {
        case .synced: return "checkmark.circle.fill"
        case .syncing: return "arrow.triangle.2.circlepath.circle.fill"
        case .problem: return "exclamationmark.circle.fill"
        case .paused: return "pause.circle.fill"
        }
    }

    /// What Finder says for it.
    var label: String {
        switch self {
        case .synced: return "Up to date"
        case .syncing: return "Syncing"
        case .problem: return "Needs attention"
        case .paused: return "Not syncing right now"
        }
    }
}

/// badges.json, as the agent writes it.
struct BadgeFile: Decodable, Equatable {
    static let supportedVersion = 1

    let version: Int
    let root: String
    let state: String       // ok, syncing, paused, offline, attention, stopped
    let syncing: [String]   // relative to root, "/"-separated; a folder covers what's inside it
    let problems: [String]
    let truncated: Bool

    /// Reads the file, or nil if it's missing, damaged or of another version.
    static func load(_ url: URL) -> BadgeFile? {
        guard let data = try? Data(contentsOf: url),
              let file = try? JSONDecoder().decode(BadgeFile.self, from: data),
              file.version == supportedVersion else { return nil }
        return file
    }

    /// The path of `path` inside the sync folder ("" for the folder itself), or nil if it's outside.
    func relative(_ path: String) -> String? {
        let base = root.hasSuffix("/") ? String(root.dropLast()) : root
        if path == base { return "" }
        guard path.hasPrefix(base + "/") else { return nil }
        return String(path.dropFirst(base.count + 1))
    }

    /// The badge for `path` (absolute), or nil for none (outside the folder, or the agent isn't syncing).
    func badge(forPath path: String) -> Badge? {
        guard state != "stopped", let rel = relative(path) else { return nil }
        if Self.covers(problems, rel) { return .problem }
        if truncated || Self.covers(syncing, rel) { return .syncing }
        switch state {
        case "ok", "syncing": return .synced
        case "attention": return rel.isEmpty ? .problem : .paused
        default: return .paused
        }
    }

    /// Whether `rel` is a listed path, a folder holding one, or inside a listed folder.
    static func covers(_ list: [String], _ rel: String) -> Bool {
        if rel.isEmpty { return !list.isEmpty }
        return list.contains { $0 == rel || $0.hasPrefix(rel + "/") || rel.hasPrefix($0 + "/") }
    }
}

/// The datasynx: link for a menu action on `path` (F-8.7 handles it in the app).
func appLink(_ action: String, path: String) -> URL? {
    var parts = URLComponents()
    parts.scheme = "datasynx"
    parts.host = action
    parts.queryItems = [URLQueryItem(name: "path", value: path)]
    return parts.url
}
