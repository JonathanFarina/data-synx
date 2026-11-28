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

# The agent inside the bundle runs (self-contained: no .NET install needed), when it's built for this Mac. An Intel build
# checked on Apple Silicon isn't run: under Rosetta, macOS 27 flags "DataSynx" as an Intel app that won't open in macOS
# 28 and tells the user so. The static checks here (signatures, entitlements, architecture) still cover it.
host="$(uname -m)"
if [[ "$(lipo -archs "$app/Contents/MacOS/datasynx-agent")" != "$host" ]]; then
  echo "Skipping the agent's run check: a $(lipo -archs "$app/Contents/MacOS/datasynx-agent") build on this $host Mac."
else
  "$app/Contents/MacOS/datasynx-agent" --help > /dev/null
fi

# One architecture throughout (the main executable's): no other slices hidden in universal libraries.
arch="$(lipo -archs "$app/Contents/MacOS/DataSynx")"
[[ "$arch" == arm64 || "$arch" == x86_64 ]] || { echo "The app should be built for one architecture, not: $arch" >&2; exit 1; }
while IFS= read -r -d '' file; do
  archs="$(lipo -archs "$file" 2> /dev/null)" || continue
  [[ "$archs" == "$arch" ]] || { echo "${file#"$app/"} has $archs; the bundle is $arch only" >&2; exit 1; }
done < <(find "$app" -type f -print0)

# The Finder extension (F-8.9): a Finder Sync extension, sandboxed, reading only the agent's Finder/ folder (D-67).
appex="$app/Contents/PlugIns/DataSynxFinder.appex"
xplist="$appex/Contents/Info.plist"
[[ "$(/usr/libexec/PlistBuddy -c "Print :NSExtension:NSExtensionPointIdentifier" "$xplist")" == com.apple.FinderSync ]] || { echo "The extension isn't a Finder Sync extension" >&2; exit 1; }
file "$appex/Contents/MacOS/DataSynxFinder" | grep -q "Mach-O 64-bit executable" || { echo "The extension isn't a macOS executable" >&2; exit 1; }
entitlements() { codesign -d --entitlements - --xml "$1" 2>/dev/null; }
entitlements "$appex" | grep -q "com.apple.security.app-sandbox" || { echo "The extension isn't sandboxed" >&2; exit 1; }
entitlements "$appex" | grep -q "<string>/Library/Application Support/DataSynx/Finder/</string>" || { echo "The extension can't read the agent's badges" >&2; exit 1; }
entitlements "$appex" | grep -q "home-relative-path.read-write" && { echo "The extension mustn't write outside its sandbox" >&2; exit 1; }
entitlements "$appex" | grep -q "com.apple.security.network" && { echo "The extension mustn't have network access" >&2; exit 1; }
# The native app needs no runtime exceptions (D-66); only the .NET agent has JIT.
entitlements "$app" | grep -q "com.apple.security.cs.allow-jit" && { echo "The app mustn't have the JIT exception" >&2; exit 1; }
entitlements "$app/Contents/MacOS/datasynx-agent" | grep -q "com.apple.security.cs.allow-jit" || { echo "The agent needs the JIT exception" >&2; exit 1; }
# The Share extension (F-8.21): in Finder's Share sheet, sandboxed with nothing else (it only opens a datasynx: link).
share="$app/Contents/PlugIns/DataSynxShare.appex"
splist="$share/Contents/Info.plist"
[[ "$(/usr/libexec/PlistBuddy -c "Print :NSExtension:NSExtensionPointIdentifier" "$splist")" == com.apple.share-services ]] || { echo "The Share extension isn't a share-services extension" >&2; exit 1; }
file "$share/Contents/MacOS/DataSynxShare" | grep -q "Mach-O 64-bit executable" || { echo "The Share extension isn't a macOS executable" >&2; exit 1; }
[[ "$(entitlements "$share" | grep -c '<key>')" == 1 ]] && entitlements "$share" | grep -q "com.apple.security.app-sandbox" \
  || { echo "The Share extension must be sandboxed with no other entitlement" >&2; exit 1; }
grep -q '$(' "$app/Contents/Info.plist" "$appex/Contents/Info.plist" "$splist" && { echo "A build setting wasn't filled in an Info.plist" >&2; exit 1; }

# Updates (F-8.13, D-68): Sparkle is in, with the public key and a feed for this bundle's architecture (unless the build
# chose none), and it's signed like the rest of the app.
sparkle="$app/Contents/Frameworks/Sparkle.framework"
[[ -d "$sparkle" ]] || { echo "Sparkle isn't in the app" >&2; exit 1; }
[[ -d "$sparkle/Versions/B/XPCServices" ]] && { echo "Sparkle's XPC services are for sandboxed apps; they shouldn't ship" >&2; exit 1; }
key="$(/usr/libexec/PlistBuddy -c "Print :SUPublicEDKey" "$app/Contents/Info.plist")"
[[ "$(printf '%s' "$key" | base64 -d 2>/dev/null | wc -c | tr -d ' ')" == 32 ]] || { echo "SUPublicEDKey isn't an Ed25519 public key" >&2; exit 1; }
feed="$(/usr/libexec/PlistBuddy -c "Print :SUFeedURL" "$app/Contents/Info.plist")"
case "$arch" in arm64) want=arm64 ;; *) want=x64 ;; esac
if [[ -n "$feed" && "$feed" != *"appcast-$want.xml" ]]; then echo "The update feed ($feed) isn't for $want" >&2; exit 1; fi
team() { codesign -dv "$1" 2>&1 | sed -n 's/^TeamIdentifier=//p'; }
for part in "$sparkle/Versions/B/Autoupdate" "$sparkle/Versions/B/Updater.app" "$sparkle"; do
  [[ "$(team "$part")" == "$(team "$app")" ]] || { echo "${part#"$app/"} isn't signed like the app" >&2; exit 1; }
  if [[ "$(team "$app")" != "not set" ]]; then
    details="$(codesign -dv "$part" 2>&1)" # captured first: grep -q stopping early would break the pipe under pipefail
    [[ "$details" == *"flags="*"runtime"* ]] || { echo "${part#"$app/"} lacks the hardened runtime" >&2; exit 1; }
  fi
done

codesign --verify --deep --strict "$app"
echo "DataSynx.app looks right."
