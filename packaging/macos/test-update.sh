#!/usr/bin/env bash
# The auto-update, end to end (F-8.13, D-68), on a Mac with the Developer ID: a real older DataSynx refuses an update
# signed with the wrong key; then finds a newer one in a properly signed feed, downloads it, installs it when it quits,
# and the updated app restarts the older agent it finds.
# release-local.sh runs it before building a release.
#
#   packaging/macos/test-update.sh
#
# It stays away from the installed DataSynx and its data: a throwaway Sparkle key (never the real one), a scratch data
# folder (DATASYNX_DATA), a feed served on 127.0.0.1, builds without the Finder and Share extensions (so nothing
# re-registers them), apps quit by process ID (never by name), Sparkle's settings for com.datasynx.app put back as they
# were, and the test builds unregistered from Launch Services at the end.
set -euo pipefail

root="$(cd "$(dirname "$0")/../.." && pwd)"
identity="${DSX_SIGN_IDENTITY:-$(security find-identity -v -p codesigning | grep -o '"Developer ID Application: [^"]*"' | head -1 | tr -d '"' || true)}"
[[ -n "$identity" && "$identity" != "-" ]] || { echo "The update test needs the Developer ID Application certificate (Sparkle checks the update is signed like the app)." >&2; exit 2; }
case "$(uname -m)" in arm64) rid=osx-arm64; a=arm64 ;; *) rid=osx-x64; a=x64 ;; esac
old=0.9.90
new=0.9.91
lsregister=/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister
work="$(cd "$(mktemp -d /tmp/dsx-update.XXXXXX)" && pwd -P)" # short (the agent's socket path is limited); real path (/private/tmp), as processes show it
data="$work/data"
app="$work/app/DataSynx.app"
mkdir -p "$data" "$work/serve" "$work/tools"
server=""

# Small helpers: a throwaway Ed25519 key in Sparkle's format, and quitting one process by its ID.
cat > "$work/tools/keygen.swift" <<'SWIFT'
import CryptoKit
import Foundation
let key = Curve25519.Signing.PrivateKey()
try! key.rawRepresentation.base64EncodedString().write(toFile: CommandLine.arguments[1], atomically: true, encoding: .utf8)
print(key.publicKey.rawRepresentation.base64EncodedString())
SWIFT
cat > "$work/tools/quit.swift" <<'SWIFT'
import AppKit
guard let pid = Int32(CommandLine.arguments[1]), let app = NSRunningApplication(processIdentifier: pid) else { exit(0) }
_ = app.terminate() // a normal quit, as from the menu: Sparkle installs a downloaded update now
SWIFT
swiftc -O "$work/tools/keygen.swift" -o "$work/tools/keygen"
swiftc -O "$work/tools/quit.swift" -o "$work/tools/quit"

before="$work/defaults-before.plist"
defaults export com.datasynx.app "$before" 2> /dev/null || echo '{}' | plutil -convert xml1 -o "$before" -
restore_sparkle_settings() {
  # Only Sparkle's keys (SU…) go back to what they were; the rest of com.datasynx.app is the installed app's own.
  # `defaults import` merges rather than replaces, so the test's keys are deleted one by one, then the old ones put back.
  local now="$work/defaults-now.plist" key
  defaults export com.datasynx.app "$now" 2> /dev/null || return 0
  for key in $(python3 -I -c 'import plistlib, sys; print(" ".join(k for k in plistlib.load(open(sys.argv[1], "rb")) if k.startswith("SU")))' "$now"); do
    defaults delete com.datasynx.app "$key" 2> /dev/null || true
  done
  python3 -I - "$before" "$work/sparkle-before.plist" <<'PY'
import plistlib, sys
before = plistlib.load(open(sys.argv[1], "rb"))
plistlib.dump({k: v for k, v in before.items() if k.startswith("SU")}, open(sys.argv[2], "wb"))
PY
  defaults import com.datasynx.app "$work/sparkle-before.plist"
}

pids() { pgrep -f "^$app/Contents/MacOS/DataSynx" || true; }
installer="$(basename "$work")/app/DataSynx.app/Contents/Frameworks/Sparkle.framework/Versions/B/Autoupdate" # Sparkle's installer, from the app
agent_pid() { pgrep -f "serve --data $data" | head -1 || true; }
cleanup() {
  local status=$?
  for pid in $(pids); do "$work/tools/quit" "$pid" || true; done
  for _ in $(seq 1 30); do [[ -z "$(pids)" ]] && break; sleep 0.5; done
  for pid in $(pids); do kill "$pid" 2> /dev/null || true; done
  for _ in $(seq 1 10); do [[ -z "$(pids)" ]] && break; sleep 0.5; done
  pkill -TERM -f "serve --data $data" 2> /dev/null || true
  [[ -n "$server" ]] && kill "$server" 2> /dev/null || true
  restore_sparkle_settings || true # after the apps have gone: they write their settings as they quit
  for bundle in "$work"/*/DataSynx.app "$app"; do
    [[ -d "$bundle" ]] || continue
    "$lsregister" -u "$bundle/Contents/Frameworks/Sparkle.framework/Versions/B/Updater.app" 2> /dev/null || true
    "$lsregister" -u "$bundle" 2> /dev/null || true
  done
  [[ -d /Applications/DataSynx.app ]] && "$lsregister" -f /Applications/DataSynx.app 2> /dev/null || true
  for _ in $(seq 1 60); do pgrep -f "serve --data $data" > /dev/null || break; sleep 0.5; done
  rm -rf "$work"
  exit "$status"
}
trap cleanup EXIT
fail() {
  echo "FAIL: $*" >&2
  [[ -f "$work/server.log" ]] && tail -5 "$work/server.log" >&2
  echo "processes:" >&2; pgrep -fl "$(basename "$work")" >&2 || true
  [[ -d "$data" ]] && { echo "data folder:" >&2; ls -la "$data" >&2; }
  exit 1
}
until_true() { # <seconds> <what> <command…> (a function or command, run afresh each time)
  local seconds="$1" what="$2"; shift 2
  for _ in $(seq 1 $((seconds * 2))); do "$@" && return 0; sleep 0.5; done
  fail "timed out waiting for $what"
}

pub="$("$work/tools/keygen" "$work/test.key")"
port="$(python3 -I -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')"
feed="http://127.0.0.1:$port/appcast-$a.xml"

build() { # <version> <folder>: a release build pointed at the local feed and the throwaway key, without extensions
  DSX_SIGN_IDENTITY="$identity" DSX_UPDATE_FEED="$feed" DSX_SPARKLE_PUBLIC_KEY="$pub" \
    "$root/packaging/macos/make-app.sh" "$rid" "$1" "$2" > "$work/build-$1.log" 2>&1 || { tail -20 "$work/build-$1.log" >&2; fail "building $1"; }
  rm -rf "$2/DataSynx.app/Contents/PlugIns"
  codesign --force --sign "$identity" --options runtime --timestamp --entitlements "$root/packaging/macos/app.entitlements" "$2/DataSynx.app"
  codesign --verify --deep --strict "$2/DataSynx.app"
}
echo "== building $old (installed) and $new (the update)"
build "$old" "$work/app"
build "$new" "$work/new"
hdiutil create -quiet -srcfolder "$work/new/DataSynx.app" -volname DataSynx -format UDZO "$work/serve/DataSynx-Client-$new-macos-$a.dmg"
printf '### Test\n- The update test'"'"'s notes, with **bold** & `code`.\n' > "$work/notes.md"
appcast() { # <key file> <output>: the feed for the update, signed with that key
  DSX_RELEASE_BASE="http://127.0.0.1:$port" DSX_SPARKLE_KEY_FILE="$1" DSX_RELEASE_NOTES="$work/notes.md" \
    "$root/packaging/macos/make-appcast.sh" "$work/serve/DataSynx-Client-$new-macos-$a.dmg" "$new" "$a" "$2" > /dev/null
}
"$work/tools/keygen" "$work/forged.key" > /dev/null # another key: what someone without ours could sign with
appcast "$work/test.key" "$work/appcast-good.xml"
appcast "$work/forged.key" "$work/serve/appcast-$a.xml"
# The update window shows the notes from the feed (not a web page): HTML in the item's description.
python3 -I - "$work/appcast-good.xml" <<'PY2' || fail "the feed's release notes"
import sys, xml.etree.ElementTree as ET
item = ET.parse(sys.argv[1]).getroot().find("channel/item")
notes = item.findtext("description") or ""
assert "<li>The update test&#x27;s notes, with <strong>bold</strong> &amp; <code>code</code>.</li>" in notes, notes
assert item.find("{http://www.andymatuschak.org/xml-namespaces/sparkle}releaseNotesLink") is None
PY2
python3 -I -m http.server "$port" --bind 127.0.0.1 --directory "$work/serve" > "$work/server.log" 2>&1 &
server=$!

has_app() { [[ -n "$(pids)" ]]; }
no_app() { [[ -z "$(pids)" ]]; }
has_agent() { [[ -n "$(agent_pid)" ]]; }
version() { /usr/libexec/PlistBuddy -c "Print :CFBundleShortVersionString" "$app/Contents/Info.plist" 2> /dev/null || true; }
staged() { # unpacked and waiting in Sparkle's installation folder
  local found
  found="$(find "$HOME/Library/Caches/com.datasynx.app.sparkle/org.sparkle-project.Sparkle/Installation" -maxdepth 6 -name DataSynx.app -type d 2> /dev/null | head -1)"
  [[ -n "$found" && "$(/usr/libexec/PlistBuddy -c "Print :CFBundleShortVersionString" "$found/Contents/Info.plist" 2> /dev/null)" == "$new" ]]
}
launch() {
  # No last check on record (so it checks at once; restore_sparkle_settings puts any back), and launch arguments that
  # set Sparkle's settings for this run only: checks on, and install by itself on quit.
  defaults delete com.datasynx.app SULastCheckTime 2> /dev/null || true
  open -n -g "$app" --env "DATASYNX_DATA=$data" --args --background \
    -SUHasLaunchedBefore YES -SUEnableAutomaticChecks YES -SUAutomaticallyUpdate YES
  until_true 60 "the app to start" has_app
  until_true 60 "its agent to start" has_agent
  until_true 120 "the feed to be read" grep -q "GET /appcast-$a.xml" "$work/server.log"
  until_true 180 "the update to be downloaded" grep -q "GET /DataSynx-Client-$new-macos-$a.dmg" "$work/server.log"
}

echo "== $old refuses $new when the feed's signature isn't from our key"
launch
sleep 30 # time it would need to unpack and stage a good update
staged && fail "an update signed with another key was staged for installing"
for pid in $(pids); do "$work/tools/quit" "$pid"; done
until_true 30 "the app to quit" no_app
sleep 10
[[ "$(version)" == "$old" ]] || fail "an update signed with another key was installed"

echo "== $old checks the feed, downloads $new and gets it ready"
cp "$work/appcast-good.xml" "$work/serve/appcast-$a.xml"
: > "$work/server.log"
launch
old_agent="$(agent_pid)"
# Ready means unpacked: Sparkle's installer starts at once, but quitting before it has the new app in its installation
# folder makes it stand down ("not close enough to completion"). Then a moment to finish preparing.
until_true 120 "Sparkle's installer to start" pgrep -f "$installer"
until_true 120 "the update to be unpacked and staged" staged
sleep 5

echo "== quitting $old installs $new"
for pid in $(pids); do "$work/tools/quit" "$pid"; done
replaced() { [[ "$(version)" == "$new" ]]; }
installer_done() { ! pgrep -f "$installer" > /dev/null; }
until_true 180 "the app to be replaced" replaced
until_true 60 "the installer to finish" installer_done
codesign --verify --deep --strict "$app" || fail "the updated app's signature"
[[ "$(codesign -dv "$app" 2>&1 | sed -n 's/^TeamIdentifier=//p')" == "$(codesign -dv "$work/new/DataSynx.app" 2>&1 | sed -n 's/^TeamIdentifier=//p')" ]] || fail "the updated app's team"
[[ "$(agent_pid)" == "$old_agent" ]] || fail "the old agent should still be running until the new app starts"

echo "== the updated app restarts the older agent"
open -n -g "$app" --env "DATASYNX_DATA=$data" --args --background
new_agent() { local p; p="$(agent_pid)"; [[ -n "$p" && "$p" != "$old_agent" ]]; }
until_true 90 "the agent to be replaced" new_agent
echo "update-e2e: all passed (forged update refused; $old -> $new; agent $old_agent -> $(agent_pid))"
