import AppKit
import DataSynxKit
import SwiftUI

/// The native macOS app (F-8.18, D-66): a menu-bar extra, the main window (onboarding until syncing has started, then the
/// sections), and Settings. Everything it shows and does goes through the background agent's local API (G3.5).
@main
struct DataSynxApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) private var delegate
    @State private var app: AppModel?
    @State private var startupError = ""
    /// Started at login with `--background`: just the menu-bar icon until it's clicked.
    private let background = CommandLine.arguments.contains("--background")

    init() {
        do {
            let connection = try AgentConnection(location: .forCurrentUser())
            let model = AppModel(connection: connection, desktop: MacDesktop(), appPath: Bundle.main.executablePath)
            _app = State(initialValue: model)
            AppDelegate.model = model
            _ = Updates.shared // starts Sparkle (release builds only): checks daily, and offers what it finds
            CrashCollector.collect(dataDirectory: connection.location.dataDirectory)
            Task { await model.start() }
        } catch {
            _startupError = State(initialValue: "DataSynx couldn't reach its background service: \(error.localizedDescription)")
        }
    }

    var body: some Scene {
        MenuBarExtra {
            if let app {
                MenuBarView(app: app)
            } else {
                Text(startupError).padding()
            }
        } label: {
            MenuBarIcon(app: app)
        }
        .menuBarExtraStyle(.window)

        Window("DataSynx", id: MainWindow.id) {
            if let app {
                MainWindow(app: app)
            } else {
                ContentUnavailableView("DataSynx can't start", systemImage: "exclamationmark.triangle", description: Text(startupError))
                    .frame(width: 480, height: 320)
            }
        }
        .defaultSize(width: 1040, height: 700)
        .defaultLaunchBehavior(background ? .suppressed : .presented)
        .windowToolbarStyle(.unified)

        Settings {
            if let app {
                SettingsView(app: app)
            }
        }
    }
}

/// Links from the OS (`datasynx:` from the Finder extension, public links): handled even with no window open.
final class AppDelegate: NSObject, NSApplicationDelegate {
    @MainActor static var model: AppModel?

    func application(_ application: NSApplication, open urls: [URL]) {
        Task { @MainActor in
            for url in urls {
                await AppDelegate.model?.openLink(url.absoluteString)
            }
        }
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool {
        false // it lives in the menu bar
    }
}

/// The menu-bar icon: it follows the sync state, and it opens the main window when the app asks (a link arrived).
struct MenuBarIcon: View {
    let app: AppModel?
    @Environment(\.openWindow) private var openWindow
    @Environment(\.openSettings) private var openSettings

    var body: some View {
        Image(systemName: symbol)
            .accessibilityLabel(label)
            .onChange(of: app?.windowRequests ?? 0) {
                openWindow(id: MainWindow.id)
                NSApp.activate()
            }
            .task {
                #if DEBUG
                if let app, Snapshots.folder != nil { await Snapshots.run(app: app, openWindow: openWindow, openSettings: openSettings) }
                #endif
            }
    }

    private var kind: StatusModel.Kind? {
        guard let app else { return .attention }
        switch app.phase {
        case .ready: return app.status?.kind ?? .busy
        case .onboarding: return nil
        case .starting: return .busy
        case .unavailable: return .attention
        }
    }

    private var symbol: String {
        switch kind {
        case .ok: return "checkmark.icloud"
        case .busy: return "arrow.triangle.2.circlepath.icloud"
        case .paused: return "pause.circle"
        case .offline: return "icloud.slash"
        case .attention: return "exclamationmark.icloud"
        case nil: return "icloud"
        }
    }

    private var label: String {
        switch kind {
        case .ok: return "DataSynx: up to date"
        case .busy: return "DataSynx: syncing"
        case .paused: return "DataSynx: paused"
        case .offline: return "DataSynx: offline"
        case .attention: return "DataSynx: needs you"
        case nil: return "DataSynx: not set up"
        }
    }
}

/// The app's crashes (F-8.14): macOS's crash reports for this app, since the last look, into the agent's diagnostics
/// folder (sent only if the user opted in).
enum CrashCollector {
    static let seenKey = "crashReportsSeen"

    static func collect(dataDirectory: URL) {
        let defaults = UserDefaults.standard
        guard let since = defaults.object(forKey: seenKey) as? Date else {
            defaults.set(Date(), forKey: seenKey) // first run: only crashes from now on
            return
        }
        let reports = FileManager.default.homeDirectoryForCurrentUser.appending(path: "Library/Logs/DiagnosticReports")
        let process = Bundle.main.executableURL?.lastPathComponent ?? "DataSynx"
        DispatchQueue.global(qos: .utility).async {
            let seen = CrashReports.collect(process: process, reportsFolder: reports, dataDirectory: dataDirectory, since: since)
            DispatchQueue.main.async { UserDefaults.standard.set(seen, forKey: seenKey) }
        }
    }
}

/// The OS side of what the models ask for.
@MainActor
final class MacDesktop: Desktop {
    func open(path: String) { NSWorkspace.shared.open(URL(filePath: path)) }
    func reveal(path: String) { NSWorkspace.shared.activateFileViewerSelecting([URL(filePath: path)]) }
    func openURL(_ url: String) { if let u = URL(string: url) { NSWorkspace.shared.open(u) } }
    func copy(_ text: String) {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(text, forType: .string)
    }
}

/// Folder and file choosers.
@MainActor
enum Panels {
    static func chooseFolder(startingIn start: String?, prompt: String = "Choose") -> String? {
        choose(folders: true, start: start, prompt: prompt)
    }

    static func chooseFile(startingIn start: String?, prompt: String = "Choose") -> String? {
        choose(folders: false, start: start, prompt: prompt)
    }

    static func chooseItem(startingIn start: String?, prompt: String = "Choose") -> String? {
        choose(folders: true, files: true, start: start, prompt: prompt)
    }

    private static func choose(folders: Bool, files: Bool = false, start: String?, prompt: String) -> String? {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = folders
        panel.canChooseFiles = files || !folders
        panel.canCreateDirectories = folders && !files
        panel.allowsMultipleSelection = false
        panel.prompt = prompt
        if let start, !start.isEmpty { panel.directoryURL = URL(filePath: start) }
        return panel.runModal() == .OK ? panel.url?.path(percentEncoded: false) : nil
    }
}
