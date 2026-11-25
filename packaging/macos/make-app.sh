#!/usr/bin/env bash
# Builds DataSynx.app (F-8.8): the app and the background agent, self-contained for one architecture, in one bundle.
#
#   packaging/macos/make-app.sh <osx-arm64|osx-x64> <version> <output folder>
#
# DSX_APP_GROUP names the app group the agent and the Finder extension share (F-8.9). A signed release uses
# "<Team ID>.com.datasynx" (action A3); the default is for development.
#
# The bundle is signed ad hoc (enough to run on this Mac and for the Finder extension in development). Signing with a
# Developer ID, notarising and the DMG are F-8.12 and need Jon's Apple Developer account (action A3).
set -euo pipefail

rid="${1:?runtime: osx-arm64 or osx-x64}"
version="${2:?version, e.g. 0.8.0}"
out="${3:?output folder}"
case "$rid" in osx-arm64|osx-x64) ;; *) echo "Unknown runtime $rid" >&2; exit 2 ;; esac
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "The version must look like 1.2.3" >&2; exit 2; }
[[ "$(uname -s)" == "Darwin" ]] || { echo "Build the macOS bundle on macOS (it needs sips, iconutil and codesign)." >&2; exit 2; }

root="$(cd "$(dirname "$0")/../.." && pwd)"
group="${DSX_APP_GROUP:-group.com.datasynx}"
[[ "$group" =~ ^[A-Za-z0-9][A-Za-z0-9.-]*$ && "$group" != *..* ]] || { echo "DSX_APP_GROUP isn't an app group ID" >&2; exit 2; }
case "$rid" in osx-arm64) target=arm64-apple-macos14.0 ;; osx-x64) target=x86_64-apple-macos14.0 ;; esac
app="$out/DataSynx.app"
stage="$(mktemp -d)"
trap 'rm -rf "$stage"' EXIT

for project in DataSynx.Agent DataSynx.Desktop; do
  dotnet publish "$root/src/$project" -c Release -r "$rid" --self-contained -p:Version="$version" -o "$stage/publish" -nologo -v q
done

rm -rf "$app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
cp -R "$stage/publish/." "$app/Contents/MacOS/"
# The agent beside the app, under the name the app looks for (AgentLauncher).
mv "$app/Contents/MacOS/DataSynx.Agent" "$app/Contents/MacOS/datasynx-agent"
sed -e "s/@VERSION@/$version/" -e "s/@BUILD@/$version/" "$root/packaging/macos/Info.plist" > "$app/Contents/Info.plist"
plutil -lint "$app/Contents/Info.plist"

# The icon, from the app's image.
iconset="$stage/DataSynx.iconset"
mkdir -p "$iconset"
for size in 16 32 128 256; do
  sips -z "$size" "$size" "$root/src/DataSynx.Desktop/Assets/app.png" --out "$iconset/icon_${size}x${size}.png" > /dev/null
  double=$((size * 2))
  [[ $double -le 256 ]] && sips -z "$double" "$double" "$root/src/DataSynx.Desktop/Assets/app.png" --out "$iconset/icon_${size}x${size}@2x.png" > /dev/null
done
iconutil -c icns "$iconset" -o "$app/Contents/Resources/DataSynx.icns"

# The group the agent writes Finder's badges into (FinderBadges.ContainerFolder reads it).
printf '%s\n' "$group" > "$app/Contents/Resources/app-group"

# The Finder Sync extension (F-8.9): sandboxed, badges from the group's container, menu items as datasynx: links.
finder="$root/native/macos/FinderSync"
appex="$app/Contents/PlugIns/DataSynxFinder.appex"
mkdir -p "$appex/Contents/MacOS"
swiftc -O -module-name DataSynxFinder -target "$target" -application-extension -parse-as-library \
  -framework Cocoa -framework FinderSync -Xlinker -e -Xlinker _NSExtensionMain \
  "$finder/BadgeFile.swift" "$finder/FinderSync.swift" -o "$appex/Contents/MacOS/DataSynxFinder"
sed -e "s/@VERSION@/$version/g" -e "s/@APP_GROUP@/$group/g" "$finder/Info.plist" > "$appex/Contents/Info.plist"
plutil -lint "$appex/Contents/Info.plist"
sed "s/@APP_GROUP@/$group/g" "$finder/DataSynxFinder.entitlements" > "$stage/finder.entitlements"
sed "s/@APP_GROUP@/$group/g" "$root/packaging/macos/agent.entitlements" > "$stage/agent.entitlements"

# Inside out: everything, then the agent and the extension with their entitlements, then the bundle's seal.
codesign --force --deep --sign - "$app"
codesign --force --sign - --entitlements "$stage/agent.entitlements" "$app/Contents/MacOS/datasynx-agent"
codesign --force --sign - --entitlements "$stage/finder.entitlements" "$appex"
codesign --force --sign - "$app"
codesign --verify --deep --strict "$app"
echo "$app"
