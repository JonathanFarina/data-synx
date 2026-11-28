// What the Share sheet handed the extension (F-8.21), kept apart from AppKit so it can be tested on its own.
import Foundation

/// The link to open for what was shared: one local file or folder gives `datasynx://share?path=…`; nothing, several items
/// or anything that isn't a local file gives nil (the Share sheet only offers DataSynx for exactly one item).
func shareLink(for urls: [URL]) -> URL? {
    guard urls.count == 1, let url = urls.first, url.isFileURL else { return nil }
    let path = url.standardizedFileURL.path
    guard path.hasPrefix("/") else { return nil }
    return appLink("share", path: path.count > 1 && path.hasSuffix("/") ? String(path.dropLast()) : path)
}
