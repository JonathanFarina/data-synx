// The Share extension's rules (F-8.21):
//   swiftc ShareItems.swift ../FinderSync/AppLinkURL.swift Tests/main.swift -o share-tests && ./share-tests
import Foundation

var failures = 0
func expect<T: Equatable>(_ got: T, _ want: T, _ what: String) {
    if got != want {
        print("FAIL \(what): got \(got), expected \(want)")
        failures += 1
    }
}

let file = URL(fileURLWithPath: "/Users/jon/DataSynx/Docs/plan & notes.txt")
let folder = URL(fileURLWithPath: "/Users/jon/DataSynx/Photos/", isDirectory: true)
expect(shareLink(for: [file])?.absoluteString, "datasynx://share?path=/Users/jon/DataSynx/Docs/plan%20%26%20notes.txt", "a file, escaped")
expect(shareLink(for: [folder])?.absoluteString, "datasynx://share?path=/Users/jon/DataSynx/Photos", "a folder, without its trailing slash")
expect(shareLink(for: [URL(fileURLWithPath: "/Users/jon/DataSynx/a/../b.txt")])?.absoluteString, "datasynx://share?path=/Users/jon/DataSynx/b.txt", "standardised")
expect(shareLink(for: []), nil, "nothing shared")
expect(shareLink(for: [file, folder]), nil, "several items")
expect(shareLink(for: [URL(string: "https://example.com/a.txt")!]), nil, "not a local file")

// The app reads it back as a share of the same path (DataSynxKit's AppLink: datasynx://share?path=…).
let back = URLComponents(url: shareLink(for: [file])!, resolvingAgainstBaseURL: false)!
expect(back.host, "share", "the action")
expect(back.queryItems?.first(where: { $0.name == "path" })?.value, file.path, "the path round-trips")

if failures > 0 { exit(1) }
print("Share extension: all checks passed.")
