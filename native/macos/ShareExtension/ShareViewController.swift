// The Share extension (F-8.21): "DataSynx" in Finder's Share sheet. It shows nothing of its own: it hands the item to the
// app as datasynx://share?path=… (as the Finder menu's Share with DataSynx… does, D-64) and closes. The app opens its
// share dialog, or says the item isn't in the DataSynx folder. Sandboxed, with no file, network or agent access.
import Cocoa

final class ShareViewController: NSViewController {
    override var nibName: NSNib.Name? { nil }

    override func loadView() {
        view = NSView(frame: NSRect(x: 0, y: 0, width: 1, height: 1))
    }

    override func viewDidLoad() {
        super.viewDidLoad()
        let providers = (extensionContext?.inputItems as? [NSExtensionItem] ?? []).flatMap { $0.attachments ?? [] }
        loadFileURLs(providers) { [weak self] urls in
            guard let self, let context = self.extensionContext else { return }
            guard let link = shareLink(for: urls) else {
                context.cancelRequest(withError: NSError(domain: NSCocoaErrorDomain, code: NSUserCancelledError))
                return
            }
            NSWorkspace.shared.open(link)
            context.completeRequest(returningItems: nil, completionHandler: nil)
        }
    }

    /// The file URLs the providers hold, in order, delivered on the main queue.
    private func loadFileURLs(_ providers: [NSItemProvider], done: @escaping ([URL]) -> Void) {
        let type = "public.file-url"
        let wanted = providers.filter { $0.hasItemConformingToTypeIdentifier(type) }
        var urls = [URL?](repeating: nil, count: wanted.count)
        let group = DispatchGroup()
        for (index, provider) in wanted.enumerated() {
            group.enter()
            provider.loadItem(forTypeIdentifier: type, options: nil) { item, _ in
                let url = (item as? URL) ?? (item as? Data).flatMap { URL(dataRepresentation: $0, relativeTo: nil) }
                DispatchQueue.main.async {
                    urls[index] = url
                    group.leave()
                }
            }
        }
        group.notify(queue: .main) { done(urls.compactMap { $0 }) }
    }
}
