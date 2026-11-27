#!/usr/bin/env bash
# Checks a built DataSynx.app (F-8.8, F-8.19): its Info.plist, both executables, the link scheme, and the signature.
#
#   packaging/macos/check-app.sh <path to DataSynx.app>
set -euo pipefail

app="${1:?path to DataSynx.app}"
plist="$app/Contents/Info.plist"
value() { /usr/libexec/PlistBuddy -c "Print :$1" "$plist"; }
expect() {
  local got
  got="$(value "$1")"
  [[ "$got" == "$2" ]] || { echo "Info.plist $1 is '$got', expected '$2'" >&2; exit 1; }
}

expect CFBundleIdentifier com.datasynx.app
expect CFBundleExecutable DataSynx
expect LSMinimumSystemVersion 15.0   # D-66
expect LSUIElement true
expect CFBundleURLTypes:0:CFBundleURLSchemes:0 datasynx
[[ "$(value CFBundleShortVersionString)" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "No version in Info.plist" >&2; exit 1; }
icon="$(value CFBundleIconFile)"
[[ -f "$app/Contents/Resources/$icon" || -f "$app/Contents/Resources/$icon.icns" ]] || { echo "The icon is missing" >&2; exit 1; }

for exe in DataSynx datasynx-agent; do
  path="$app/Contents/MacOS/$exe"
  [[ -x "$path" ]] || { echo "$exe is missing or not executable" >&2; exit 1; }
  file "$path" | grep -q "Mach-O 64-bit executable" || { echo "$exe isn't a macOS executable" >&2; exit 1; }
done

# The agent inside the bundle runs (self-contained: no .NET install needed). An Intel build on Apple Silicon needs
# Rosetta to run; without it, that one check is skipped.
if file "$app/Contents/MacOS/datasynx-agent" | grep -q x86_64 && [[ "$(uname -m)" == arm64 ]] && ! arch -x86_64 /usr/bin/true 2> /dev/null; then
  echo "Skipping the agent's run check: an Intel build, and Rosetta isn't installed."
else
  "$app/Contents/MacOS/datasynx-agent" --help > /dev/null
fi

# The Finder extension (F-8.9): a Finder Sync extension, sandboxed, sharing the agent's app group.
appex="$app/Contents/PlugIns/DataSynxFinder.appex"
group="$(cat "$app/Contents/Resources/app-group")"
xplist="$appex/Contents/Info.plist"
[[ "$(/usr/libexec/PlistBuddy -c "Print :NSExtension:NSExtensionPointIdentifier" "$xplist")" == com.apple.FinderSync ]] || { echo "The extension isn't a Finder Sync extension" >&2; exit 1; }
[[ "$(/usr/libexec/PlistBuddy -c "Print :DataSynxAppGroup" "$xplist")" == "$group" ]] || { echo "The extension's app group isn't the agent's" >&2; exit 1; }
file "$appex/Contents/MacOS/DataSynxFinder" | grep -q "Mach-O 64-bit executable" || { echo "The extension isn't a macOS executable" >&2; exit 1; }
entitlements() { codesign -d --entitlements - --xml "$1" 2>/dev/null; }
entitlements "$appex" | grep -q "com.apple.security.app-sandbox" || { echo "The extension isn't sandboxed" >&2; exit 1; }
entitlements "$appex" | grep -q "<string>$group</string>" || { echo "The extension isn't in the app group" >&2; exit 1; }
entitlements "$appex" | grep -q "com.apple.security.network" && { echo "The extension mustn't have network access" >&2; exit 1; }
entitlements "$app/Contents/MacOS/datasynx-agent" | grep -q "<string>$group</string>" || { echo "The agent isn't in the app group" >&2; exit 1; }
# The native app needs no runtime exceptions (D-66); only the .NET agent has JIT.
entitlements "$app" | grep -q "com.apple.security.cs.allow-jit" && { echo "The app mustn't have the JIT exception" >&2; exit 1; }
entitlements "$app/Contents/MacOS/datasynx-agent" | grep -q "com.apple.security.cs.allow-jit" || { echo "The agent needs the JIT exception" >&2; exit 1; }
grep -q '$(' "$app/Contents/Info.plist" "$appex/Contents/Info.plist" && { echo "A build setting wasn't filled in an Info.plist" >&2; exit 1; }

codesign --verify --deep --strict "$app"
echo "DataSynx.app looks right."
