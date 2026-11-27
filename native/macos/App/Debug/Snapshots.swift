#if DEBUG
import AppKit
import DataSynxKit
import SwiftUI

/// Debug builds only: with DATASYNX_SNAPSHOTS=<folder>, the app pictures each of its screens into that folder as PNGs,
/// then quits. Used to look at the UI without a person at the Mac (a process may always picture its own windows).
/// Point it at a scratch agent with DATASYNX_DATA, never the user's own.
@MainActor
enum Snapshots {
    static var folder: URL? {
        ProcessInfo.processInfo.environment["DATASYNX_SNAPSHOTS"].map { URL(filePath: $0, directoryHint: .isDirectory) }
    }

    static func run(app: AppModel, openWindow: OpenWindowAction, openSettings: OpenSettingsAction) async {
        guard let folder else { return }
        try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        for _ in 0..<300 where app.phase == .starting { try? await Task.sleep(for: .milliseconds(100)) }
        openWindow(id: MainWindow.id)
        NSApp.activate()
        try? await Task.sleep(for: .seconds(2))

        if app.phase == .onboarding, let onboarding = app.onboarding {
            for step in [OnboardingModel.Step.welcome, .signIn, .signUp, .folder] {
                onboarding.step = step
                try? await Task.sleep(for: .milliseconds(700))
                capture(window: mainWindow(), to: folder.appending(path: "onboarding-\(step).png"))
            }
        }

        guard app.phase == .ready else { NSApp.terminate(nil); return }
        try? await Task.sleep(for: .seconds(2))
        for section in DataSynxKit.Section.allCases {
            await app.show(section)
            for tab in tabs(of: section, app: app) {
                tab.select()
                try? await Task.sleep(for: .milliseconds(900))
                capture(window: mainWindow(), to: folder.appending(path: "main-\(section.rawValue)\(tab.name.isEmpty ? "" : "-" + tab.name).png"))
            }
        }

        if let sharing = app.sharing {
            await app.show(.sharing)
            sharing.prepareShare(path: "")
            try? await Task.sleep(for: .milliseconds(900))
            capture(window: mainWindow(), to: folder.appending(path: "sheet-share.png"))
            sharing.shareSheetShown = false
            sharing.prepareLink(path: "")
            try? await Task.sleep(for: .milliseconds(900))
            capture(window: mainWindow(), to: folder.appending(path: "sheet-link.png"))
            sharing.linkSheetShown = false
        }

        if let settings = app.settings {
            openSettings()
            try? await Task.sleep(for: .seconds(2))
            for tab in SettingsModel.Tab.allCases {
                settings.tab = tab
                try? await Task.sleep(for: .milliseconds(900))
                capture(window: NSApp.windows.first { $0.isVisible && $0.identifier?.rawValue.contains("Settings") == true || $0.title == tab.rawValue.capitalized }, to: folder.appending(path: "settings-\(tab.rawValue).png"))
            }
        }

        // The menu-bar panel, hosted in a window of its own for the picture.
        let panel = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 340, height: 440), styleMask: [.borderless], backing: .buffered, defer: false)
        panel.contentView = NSHostingView(rootView: MenuBarView(app: app).background(.regularMaterial))
        panel.setContentSize(panel.contentView!.fittingSize)
        panel.orderFront(nil)
        try? await Task.sleep(for: .seconds(1))
        capture(window: panel, to: folder.appending(path: "menubar.png"))
        panel.close()
        NSApp.terminate(nil)
    }

    private struct TabChoice {
        let name: String
        let select: () -> Void
    }

    private static func tabs(of section: DataSynxKit.Section, app: AppModel) -> [TabChoice] {
        switch section {
        case .overview: return [TabChoice(name: "", select: {})]
        case .sharing: return SharingModel.Tab.allCases.map { tab in TabChoice(name: tab.rawValue, select: { app.sharing?.tab = tab }) }
        case .problems: return ProblemsModel.Tab.allCases.map { tab in TabChoice(name: tab.rawValue, select: { app.problems?.tab = tab }) }
        case .history: return HistoryModel.Tab.allCases.map { tab in TabChoice(name: tab.rawValue, select: { app.history?.tab = tab }) }
        case .security: return SecurityModel.Tab.allCases.map { tab in TabChoice(name: tab.rawValue, select: { app.security?.tab = tab }) }
        }
    }

    private static func mainWindow() -> NSWindow? {
        NSApp.windows.first { $0.identifier?.rawValue == MainWindow.id || $0.title == "DataSynx" && $0.isVisible && $0.styleMask.contains(.titled) }
    }

    /// The whole window, title bar and toolbar included (its frame view), as a PNG.
    private static func capture(window: NSWindow?, to url: URL) {
        guard let view = window?.contentView?.superview ?? window?.contentView else { return }
        view.layoutSubtreeIfNeeded()
        guard let rep = view.bitmapImageRepForCachingDisplay(in: view.bounds) else { return }
        view.cacheDisplay(in: view.bounds, to: rep)
        try? rep.representation(using: .png, properties: [:])?.write(to: url)
    }
}
#endif
