#!/usr/bin/env bash
# Checks a built DataSynx.app (F-8.8): its Info.plist, both executables, the link scheme, and the signature.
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
expect CFBundleExecutable DataSynx.Desktop
expect LSMinimumSystemVersion 14.0
expect LSUIElement true
expect CFBundleURLTypes:0:CFBundleURLSchemes:0 datasynx
[[ "$(value CFBundleShortVersionString)" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "No version in Info.plist" >&2; exit 1; }
[[ -f "$app/Contents/Resources/$(value CFBundleIconFile)" ]] || { echo "The icon is missing" >&2; exit 1; }

for exe in DataSynx.Desktop datasynx-agent; do
  path="$app/Contents/MacOS/$exe"
  [[ -x "$path" ]] || { echo "$exe is missing or not executable" >&2; exit 1; }
  file "$path" | grep -q "Mach-O 64-bit executable" || { echo "$exe isn't a macOS executable" >&2; exit 1; }
done

# The agent inside the bundle runs (self-contained: no .NET install needed).
"$app/Contents/MacOS/datasynx-agent" --help > /dev/null

codesign --verify --deep --strict "$app"
echo "DataSynx.app looks right."
