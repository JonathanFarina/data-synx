// The Finder Sync extension (F-8.9, D-64, D-67): badges from the agent's Finder/badges.json in its data folder, and a menu
// whose items open datasynx: links in the app. It talks to nothing else: no network, no access to the files themselves.
import Cocoa
import FinderSync

final class FinderSync: FIFinderSync {
    private let badgesURL: URL?
    private var file: BadgeFile?
    private var modified: Date?
    private var asked = Set<URL>()   // items Finder asked about, to refresh when the file changes
    private var timer: Timer?

    override init() {
        // The real home folder (in the sandbox, NSHomeDirectory is the extension's container). The entitlements allow
        // reading only this one folder there (D-67).
        let home = getpwuid(getuid()).map { String(cString: $0.pointee.pw_dir) } ?? NSHomeDirectory()
        badgesURL = URL(fileURLWithPath: home, isDirectory: true)
            .appendingPathComponent("Library/Application Support/DataSynx/Finder/badges.json")
        super.init()
        let controller = FIFinderSyncController.default()
        for badge in Badge.allCases {
            if let image = NSImage(systemSymbolName: badge.symbol, accessibilityDescription: badge.label) {
                controller.setBadgeImage(image, label: badge.label, forBadgeIdentifier: badge.rawValue)
            }
        }
        reload()
        timer = Timer.scheduledTimer(withTimeInterval: 2, repeats: true) { [weak self] _ in self?.reload() }
    }

    /// Re-reads badges.json when it changed; follows the folder and refreshes the badges Finder is showing.
    private func reload() {
        guard let url = badgesURL else { return }
        let date = (try? FileManager.default.attributesOfItem(atPath: url.path))?[.modificationDate] as? Date
        if date == modified, file != nil || date == nil { return }
        modified = date
        file = BadgeFile.load(url)
        let controller = FIFinderSyncController.default()
        if let root = file?.root, file?.state != "stopped" {
            controller.directoryURLs = [URL(fileURLWithPath: root, isDirectory: true)]
        } else {
            controller.directoryURLs = []
        }
        for item in asked { show(item) }
    }

    private func show(_ url: URL) {
        let id = file?.badge(forPath: url.standardizedFileURL.path)?.rawValue ?? ""
        FIFinderSyncController.default().setBadgeIdentifier(id, for: url)
    }

    override func requestBadgeIdentifier(for url: URL) {
        if asked.count > 20_000 { asked.removeAll() }
        asked.insert(url)
        show(url)
    }

    override func endObservingDirectory(at url: URL) {
        asked = asked.filter { $0.deletingLastPathComponent() != url }
    }

    // ---- the menu ----

    override func menu(for menuKind: FIMenuKind) -> NSMenu? {
        guard menuKind == .contextualMenuForItems, let items = FIFinderSyncController.default().selectedItemURLs(), items.count == 1 else { return nil }
        let menu = NSMenu(title: "DataSynx")
        menu.addItem(withTitle: "Share with DataSynx…", action: #selector(share(_:)), keyEquivalent: "")
        menu.addItem(withTitle: "Make a DataSynx link…", action: #selector(link(_:)), keyEquivalent: "")
        if !items[0].hasDirectoryPath {
            menu.addItem(withTitle: "Version history…", action: #selector(history(_:)), keyEquivalent: "")
        }
        return menu
    }

    @objc private func share(_ sender: AnyObject?) { open("share") }
    @objc private func link(_ sender: AnyObject?) { open("link") }
    @objc private func history(_ sender: AnyObject?) { open("history") }

    private func open(_ action: String) {
        guard let item = FIFinderSyncController.default().selectedItemURLs()?.first,
              let url = appLink(action, path: item.standardizedFileURL.path) else { return }
        NSWorkspace.shared.open(url)
    }
}
