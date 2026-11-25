// Checks BadgeFile's rules against the fixture the agent's tests also check (FinderBadgesTests), so the two can't drift.
//   swiftc BadgeFile.swift Tests/main.swift -o badge-tests && ./badge-tests Tests/badges.json
import Foundation

var failures = 0
func expect<T: Equatable>(_ got: T, _ want: T, _ what: String) {
    if got != want {
        print("FAIL \(what): got \(got), expected \(want)")
        failures += 1
    }
}

guard CommandLine.arguments.count == 2, let file = BadgeFile.load(URL(fileURLWithPath: CommandLine.arguments[1])) else {
    print("FAIL: couldn't read the fixture")
    exit(1)
}

let root = "/Users/jon/DataSynx"
expect(file.badge(forPath: root), .problem, "the folder holds a problem")
expect(file.badge(forPath: root + "/Docs"), .problem, "a folder holding a problem")
expect(file.badge(forPath: root + "/Docs/what?.txt"), .problem, "a file that can't sync")
expect(file.badge(forPath: root + "/Docs/notes.txt"), .synced, "a synced file beside a problem")
expect(file.badge(forPath: root + "/Photos"), .syncing, "a folder holding a file that's syncing")
expect(file.badge(forPath: root + "/Photos/2026/beach.jpg"), .syncing, "a file that's syncing")
expect(file.badge(forPath: root + "/Photos/2025/old.jpg"), .synced, "a synced file")
expect(file.badge(forPath: root + "/Shared with me/Ana/plan.txt"), .syncing, "inside a share that's syncing")
expect(file.badge(forPath: root + "/Photosynthesis.txt"), .synced, "a name that merely starts like a listed folder")
expect(file.badge(forPath: "/Users/jon/Documents/x.txt"), nil, "outside the folder")
expect(file.badge(forPath: "/Users/jon/DataSynxOther/x.txt"), nil, "a sibling folder with a longer name")

func with(state: String, truncated: Bool = false, syncing: [String] = [], problems: [String] = []) -> BadgeFile {
    BadgeFile(version: 1, root: root, state: state, syncing: syncing, problems: problems, truncated: truncated)
}
expect(with(state: "ok").badge(forPath: root + "/a.txt"), .synced, "up to date")
expect(with(state: "paused").badge(forPath: root + "/a.txt"), .paused, "paused")
expect(with(state: "offline").badge(forPath: root), .paused, "offline")
expect(with(state: "attention").badge(forPath: root), .problem, "needs attention: the folder")
expect(with(state: "attention").badge(forPath: root + "/a.txt"), .paused, "needs attention: a file")
expect(with(state: "stopped", problems: ["a.txt"]).badge(forPath: root + "/a.txt"), nil, "the agent isn't syncing")
expect(with(state: "ok", truncated: true).badge(forPath: root + "/a.txt"), .syncing, "too much to list")

expect(appLink("share", path: root + "/Plans A&B/x y.txt")?.absoluteString, "datasynx://share?path=/Users/jon/DataSynx/Plans%20A%26B/x%20y.txt", "menu link")

let other = FileManager.default.temporaryDirectory.appendingPathComponent("badges-v2.json")
try? #"{"root":"/x","state":"ok","syncing":[],"problems":[],"truncated":false,"version":2}"#.write(to: other, atomically: true, encoding: .utf8)
expect(BadgeFile.load(other), nil, "another version is ignored")

if failures > 0 { exit(1) }
print("Badge rules: all passed.")
