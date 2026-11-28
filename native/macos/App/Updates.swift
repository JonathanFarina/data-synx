import Combine
import Foundation
import Sparkle

/// Auto-update (F-8.13, D-68): Sparkle's standard updater, reading the feed of the latest published GitHub release for
/// this architecture (`SUFeedURL`, set by make-app.sh). Sparkle installs only what's signed with the key in
/// `SUPublicEDKey`, and its own window offers each update (release notes, Install, Skip, Remind Me Later). A build without
/// a feed (Xcode, tests) never looks for updates. After an update, the app restarts the older agent (AgentLauncher).
@MainActor
@Observable
final class Updates {
    static let shared = Updates()

    /// Whether this build looks for updates at all.
    let available: Bool
    private(set) var canCheck = false
    private(set) var lastCheck: Date?
    private(set) var automaticallyChecks = false
    private(set) var automaticallyDownloads = false

    @ObservationIgnored private let controller: SPUStandardUpdaterController?
    @ObservationIgnored private var watching = Set<AnyCancellable>()

    private init(bundle: Bundle = .main) {
        let feed = (bundle.object(forInfoDictionaryKey: "SUFeedURL") as? String)?.trimmingCharacters(in: .whitespaces) ?? ""
        let key = (bundle.object(forInfoDictionaryKey: "SUPublicEDKey") as? String) ?? ""
        guard !feed.isEmpty, !key.isEmpty else {
            available = false
            controller = nil
            return
        }
        available = true
        let controller = SPUStandardUpdaterController(startingUpdater: true, updaterDelegate: nil, userDriverDelegate: nil)
        self.controller = controller
        let updater = controller.updater
        updater.publisher(for: \.canCheckForUpdates).receive(on: RunLoop.main)
            .sink { [weak self] in self?.canCheck = $0 }.store(in: &watching)
        updater.publisher(for: \.lastUpdateCheckDate).receive(on: RunLoop.main)
            .sink { [weak self] in self?.lastCheck = $0 }.store(in: &watching)
        updater.publisher(for: \.automaticallyChecksForUpdates).receive(on: RunLoop.main)
            .sink { [weak self] in self?.automaticallyChecks = $0 }.store(in: &watching)
        updater.publisher(for: \.automaticallyDownloadsUpdates).receive(on: RunLoop.main)
            .sink { [weak self] in self?.automaticallyDownloads = $0 }.store(in: &watching)
    }

    /// "Check for Updates…": Sparkle's window says what it found.
    func check() {
        controller?.checkForUpdates(nil)
    }

    func setAutomaticallyChecks(_ on: Bool) {
        controller?.updater.automaticallyChecksForUpdates = on
        automaticallyChecks = on
        if !on { setAutomaticallyDownloads(false) }
    }

    func setAutomaticallyDownloads(_ on: Bool) {
        controller?.updater.automaticallyDownloadsUpdates = on
        automaticallyDownloads = on
    }
}
