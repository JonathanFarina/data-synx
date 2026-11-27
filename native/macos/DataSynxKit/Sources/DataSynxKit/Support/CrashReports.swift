import Foundation

/// The app's crashes (F-8.14, D-63), from the reports macOS writes (`~/Library/Logs/DiagnosticReports/<app>-*.ips`),
/// turned into the agent's crash format and written into its `diagnostics` folder for it to send if the user opted in,
/// or delete if not. Like the agent's: exception type names and code locations only, never messages, paths, addresses
/// or anything else free-form. Reading macOS's reports catches Swift runtime traps too, which an in-process handler
/// can't record safely.
public enum CrashReports {
    /// The rule the agent's `CrashReports` and the server's `DiagnosticsGrpcService` apply to every name.
    static let codeName = try! NSRegularExpression(pattern: #"^[A-Za-z_<][A-Za-z0-9_.<>`+|]{0,199}$"#)

    static func safe(_ name: String) -> Bool {
        codeName.firstMatch(in: name, range: NSRange(name.startIndex..., in: name)) != nil
    }

    /// The agent's crash JSON (`datasynx.diagnostics.v1.Crash`, protobuf JSON names) for one macOS crash report, or nil
    /// if it isn't one (or isn't this app's).
    /// - Parameters:
    ///   - ips: the report's text: a JSON header line, then the JSON body.
    ///   - process: the app's executable name; only frames in it are kept.
    public static func crash(fromIPS ips: String, process: String) -> [String: Any]? {
        let parts = ips.split(separator: "\n", maxSplits: 1, omittingEmptySubsequences: false)
        guard parts.count == 2,
              let header = try? JSONSerialization.jsonObject(with: Data(parts[0].utf8)) as? [String: Any],
              header["app_name"] as? String == process || header["name"] as? String == process,
              let body = try? JSONSerialization.jsonObject(with: Data(parts[1].utf8)) as? [String: Any] else { return nil }

        var types: [String] = []
        if let exception = body["exception"] as? [String: Any] {
            for key in ["type", "signal"] {
                if let value = exception[key] as? String, safe(value), types.count < 8 { types.append(value) }
            }
        }
        if types.isEmpty { types.append("Crash") }

        var frames: [String] = []
        let images = body["usedImages"] as? [[String: Any]] ?? []
        let threads = body["threads"] as? [[String: Any]] ?? []
        if let crashed = threads.first(where: { $0["triggered"] as? Bool == true }) {
            for frame in crashed["frames"] as? [[String: Any]] ?? [] where frames.count < 64 {
                guard let index = frame["imageIndex"] as? Int, index >= 0, index < images.count,
                      images[index]["name"] as? String == process,
                      let symbol = frame["symbol"] as? String, let name = codeLocation(symbol, module: process) else { continue }
                frames.append(name)
            }
        }

        let at = (body["captureTime"] as? String).flatMap(parseTime) ?? (header["timestamp"] as? String).flatMap(parseTime) ?? Date()
        return ["component": "app", "atUnixSeconds": String(Int64(at.timeIntervalSince1970)), "exceptionTypes": types, "frames": frames]
    }

    /// `Module.Type.method` from a Swift symbol as macOS prints it ("closure #1 in AppModel.start()",
    /// "AppModel.start() async"), or nil if what's left isn't a plain code name.
    static func codeLocation(_ symbol: String, module: String) -> String? {
        var s = symbol
        if let range = s.range(of: " in ", options: .backwards) { s = String(s[range.upperBound...]) }
        if let paren = s.firstIndex(of: "(") { s = String(s[..<paren]) }
        s = s.trimmingCharacters(in: .whitespaces)
        // Words Swift puts before a name; anything else with a space isn't a plain code name.
        let qualifiers = ["specialized ", "static ", "partial apply for ", "merged ", "protocol witness for ", "thunk for ", "@objc "]
        while let q = qualifiers.first(where: { s.hasPrefix($0) }) { s = String(s.dropFirst(q.count)) }
        guard !s.isEmpty, !s.contains(" ") else { return nil }
        let name = s.hasPrefix(module + ".") ? s : module + "." + s
        return safe(name) ? name : nil
    }

    static func parseTime(_ text: String) -> Date? {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        for format in ["yyyy-MM-dd HH:mm:ss.SSSS Z", "yyyy-MM-dd HH:mm:ss.SS Z", "yyyy-MM-dd HH:mm:ss Z"] {
            f.dateFormat = format
            if let d = f.date(from: text) { return d }
        }
        return nil
    }

    /// Turns this app's crash reports newer than `since` into reports in `<dataDirectory>/diagnostics`, at most 10.
    /// Never throws (a failure only means a report isn't passed on).
    /// - Returns: the newest report's date seen (to pass as `since` next time).
    @discardableResult
    public static func collect(process: String, reportsFolder: URL, dataDirectory: URL, since: Date) -> Date {
        let fm = FileManager.default
        guard let entries = try? fm.contentsOfDirectory(at: reportsFolder, includingPropertiesForKeys: [.contentModificationDateKey]) else { return since }
        var newest = since
        var written = 0
        let candidates = entries
            .filter { $0.lastPathComponent.hasPrefix(process + "-") && $0.pathExtension == "ips" }
            .compactMap { url -> (URL, Date)? in
                guard let date = try? url.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate, date > since else { return nil }
                return (url, date)
            }
            .sorted { $0.1 < $1.1 }
        let folder = dataDirectory.appending(path: "diagnostics", directoryHint: .isDirectory)
        for (url, date) in candidates {
            newest = max(newest, date)
            guard written < 10, let text = try? String(contentsOf: url, encoding: .utf8),
                  let crash = crash(fromIPS: text, process: process),
                  let json = try? JSONSerialization.data(withJSONObject: crash, options: [.sortedKeys]) else { continue }
            let stamp = DateFormatter()
            stamp.locale = Locale(identifier: "en_US_POSIX")
            stamp.timeZone = TimeZone(identifier: "UTC")
            stamp.dateFormat = "yyyyMMddHHmmss"
            let name = "crash-\(stamp.string(from: date))-\(UUID().uuidString.prefix(8).lowercased()).json"
            do {
                try fm.createDirectory(at: folder, withIntermediateDirectories: true)
                try json.write(to: folder.appending(path: name), options: .atomic)
                written += 1
            } catch {
                continue
            }
        }
        return newest
    }
}
