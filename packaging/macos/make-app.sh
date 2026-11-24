#!/usr/bin/env bash
# Builds DataSynx.app (F-8.8): the app and the background agent, self-contained for one architecture, in one bundle.
#
#   packaging/macos/make-app.sh <osx-arm64|osx-x64> <version> <output folder>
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

codesign --force --deep --sign - "$app"
codesign --verify --deep --strict "$app"
echo "$app"
