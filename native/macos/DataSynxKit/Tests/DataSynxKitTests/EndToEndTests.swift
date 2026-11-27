import DataSynxAgentAPI
@testable import DataSynxKit
import Foundation
import Testing

/// The whole first run against a real server (`make server`): the app's models drive the real agent through sign-up,
/// the recovery-key check, email confirmation (the link read from Mailpit), the folder and the first selection; then a
/// file syncs, a link is made, and the file's history and the trash are listed. Runs when DATASYNX_E2E_SERVER (the API,
/// e.g. http://localhost:5100), DATASYNX_E2E_MAILPIT (e.g. http://localhost:8025) and DATASYNX_TEST_AGENT are set.
/// DATASYNX_E2E_KEEP=<folder> leaves the agent running with its data there (to look at the app against it).
@Suite("End to end: a real server", .enabled(if: ProcessInfo.processInfo.environment["DATASYNX_E2E_SERVER"] != nil))
@MainActor
struct EndToEndTests {
    let env = ProcessInfo.processInfo.environment

    @Test func firstRunThenSyncAndShare() async throws {
        let server = try #require(env["DATASYNX_E2E_SERVER"])
        let mailpit = try #require(env["DATASYNX_E2E_MAILPIT"])
        let agent = URL(filePath: try #require(env["DATASYNX_TEST_AGENT"]))
        let keep = env["DATASYNX_E2E_KEEP"]
        let base = keep.map { URL(filePath: $0, directoryHint: .isDirectory) } ?? URL(filePath: "/tmp/dsx-e2e-\(UUID().uuidString.prefix(6))", directoryHint: .isDirectory)
        let data = base.appending(path: "agent", directoryHint: .isDirectory)
        let folder = base.appending(path: "DataSynx", directoryHint: .isDirectory)
        try FileManager.default.createDirectory(at: data, withIntermediateDirectories: true)
        let connection = try AgentConnection(location: AgentLocation(dataDirectory: data))
        defer {
            connection.close()
            if keep == nil {
                let kill = Process()
                kill.executableURL = URL(filePath: "/usr/bin/pkill")
                kill.arguments = ["-TERM", "-f", "serve --data \(base.path(percentEncoded: false))"]
                try? kill.run()
                kill.waitUntilExit()
                usleep(2_000_000)
                try? FileManager.default.removeItem(at: base)
            }
        }
        #expect(await AgentLauncher.ensureRunning(connection, executable: agent, timeout: .seconds(60)))

        // Sign up, keep the recovery key, check three of its words.
        let email = "e2e-\(UUID().uuidString.prefix(8).lowercased())@example.com"
        let onboarding = OnboardingModel(client: connection.client, deviceName: "E2E Mac")
        onboarding.server = server
        onboarding.email = email
        onboarding.password = "a long test password"
        onboarding.passwordAgain = onboarding.password
        await onboarding.signUp()
        try #require(onboarding.step == .recoveryKey, "sign-up: \(onboarding.error)")
        let words = onboarding.recoveryWords
        #expect(words.count >= 12)
        onboarding.recoveryKeySaved = true
        onboarding.recoveryKeyWritten()
        for position in onboarding.wordChecks { onboarding.wordAnswers[position] = words[position - 1] }
        await onboarding.confirmRecoveryKey()
        try #require(onboarding.step == .verifyEmail, "recovery key: \(onboarding.error)")

        // The verification email, from Mailpit.
        let link = try await verificationLink(mailpit: mailpit, to: email)
        onboarding.verificationLink = link
        await onboarding.verifyEmail()
        try #require(onboarding.step == .folder, "verify and sign in: \(onboarding.error)")

        // The folder, then the first selection, then syncing.
        onboarding.folder = folder.path(percentEncoded: false)
        await onboarding.useFolder()
        try #require(onboarding.step == .selection, "folder: \(onboarding.error)")
        await onboarding.startSync()
        #expect(onboarding.step == .finished)

        // A file syncs: the status follows it to up to date, and the activity lists it.
        let status = StatusModel(client: connection.client)
        let watch = Task { await status.watch() }
        defer { watch.cancel() }
        try FileManager.default.createDirectory(at: folder.appending(path: "Docs"), withIntermediateDirectories: true)
        try "first draft\n".write(to: folder.appending(path: "Docs/report.txt"), atomically: true, encoding: .utf8)
        try "notes\n".write(to: folder.appending(path: "notes.md"), atomically: true, encoding: .utf8)
        await eventually({ status.activity.contains { $0.name == "report.txt" } && status.status.state == .upToDate }, "the file didn't sync")
        #expect(status.headline == "Up to date")

        // A second version, then the history lists both.
        try "second draft\n".write(to: folder.appending(path: "Docs/report.txt"), atomically: true, encoding: .utf8)
        await eventually({ status.activity.filter { $0.name == "report.txt" }.count >= 2 && status.status.state == .upToDate }, "the edit didn't sync")
        let history = HistoryModel(client: connection.client)
        await history.load()
        await history.showHistory(of: folder.appending(path: "Docs/report.txt").path(percentEncoded: false))
        #expect(history.versions.count == 2, "\(history.error)")

        // A link to it.
        let sharing = SharingModel(client: connection.client)
        await sharing.load()
        sharing.prepareLink(path: folder.appending(path: "Docs/report.txt").path(percentEncoded: false))
        sharing.linkExpiry = .week
        await sharing.createLink()
        #expect(sharing.newLinkURL.contains("/l/"), "\(sharing.error)")
        #expect(sharing.newLinkURL.contains("#"))
        #expect(sharing.links.map(\.name) == ["Docs/report.txt"])

        // Deleted here: in the account's trash.
        try FileManager.default.removeItem(at: folder.appending(path: "notes.md"))
        await eventually({ status.activity.contains { $0.name == "notes.md" && $0.verb == "Moved to Trash" } }, "the delete didn't sync")
        await history.load()
        #expect(history.serverTrash.map(\.path) == ["notes.md"], "\(history.error)")

        // Settings apply at once.
        let settings = SettingsModel(client: connection.client, appPath: nil)
        await settings.load()
        await settings.setDownloadLimit(50)
        #expect(settings.downloadLimit == 50, "\(settings.error)")
        await settings.setDownloadLimit(nil)
        #expect(settings.devices.map(\.name) == ["E2E Mac"])
    }

    /// The link from the newest verification email to `address`.
    private func verificationLink(mailpit: String, to address: String) async throws -> String {
        for _ in 0..<60 {
            let (listData, _) = try await URLSession.shared.data(from: URL(string: "\(mailpit)/api/v1/search?query=to:\(address)")!)
            if let list = try JSONSerialization.jsonObject(with: listData) as? [String: Any],
               let messages = list["messages"] as? [[String: Any]], let id = messages.first?["ID"] as? String {
                let (messageData, _) = try await URLSession.shared.data(from: URL(string: "\(mailpit)/api/v1/message/\(id)")!)
                let message = try JSONSerialization.jsonObject(with: messageData) as? [String: Any]
                let text = (message?["Text"] as? String ?? "") + (message?["HTML"] as? String ?? "")
                if let range = text.range(of: #"https?://[^\s"<>]*verify-email#[A-Za-z0-9_\-\.%=]+"#, options: .regularExpression) {
                    return String(text[range])
                }
            }
            try await Task.sleep(for: .milliseconds(500))
        }
        throw CancellationError()
    }
}
