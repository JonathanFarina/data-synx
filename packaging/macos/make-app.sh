#!/usr/bin/env bash
# Builds DataSynx.app (F-8.8, F-8.19): the native app and its Finder extension from native/macos/DataSynx.xcodeproj (D-66),
# with the self-contained .NET background agent for one architecture inside it.
#
#   packaging/macos/make-app.sh <osx-arm64|osx-x64> <version> <output folder>
#
# DSX_SIGN_IDENTITY is the signing identity: unset (or "-") signs ad hoc, enough to run on this Mac. A release (F-8.12)
# passes the Developer ID Application identity from a keychain; then everything is signed with the hardened runtime and
# a secure timestamp, ready to notarise (make-dmg.sh).
set -euo pipefail

rid="${1:?runtime: osx-arm64 or osx-x64}"
version="${2:?version, e.g. 0.8.0}"
out="${3:?output folder}"
case "$rid" in osx-arm64|osx-x64) ;; *) echo "Unknown runtime $rid" >&2; exit 2 ;; esac
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "The version must look like 1.2.3" >&2; exit 2; }
[[ "$(uname -s)" == "Darwin" ]] || { echo "Build the macOS bundle on macOS (it needs Xcode and codesign)." >&2; exit 2; }
command -v xcodebuild > /dev/null || { echo "Install Xcode (26 or later) to build the app." >&2; exit 2; }

root="$(cd "$(dirname "$0")/../.." && pwd)"
case "$rid" in osx-arm64) arch=arm64 ;; osx-x64) arch=x86_64 ;; esac
# Where this build looks for updates (F-8.13, D-68): the feed attached to the latest published GitHub release, one per
# architecture (release-local.sh and release.yml write them). DSX_UPDATE_FEED overrides it; set empty for no updates.
# DSX_SPARKLE_PUBLIC_KEY overrides the key updates must be signed with (only the update test does, with a throwaway key).
feed="${DSX_UPDATE_FEED-https://github.com/JonathanFarina/data-synx/releases/latest/download/appcast-${rid#osx-}.xml}"
app="$out/DataSynx.app"
stage="$(mktemp -d)"
trap 'rm -rf "$stage"' EXIT

# The agent: self-contained .NET for this architecture.
dotnet publish "$root/src/DataSynx.Agent" -c Release -r "$rid" --self-contained -p:Version="$version" -o "$stage/publish" -nologo -v q

# The app and its Finder extension, unsigned: everything is signed below, inside out, once the agent is in.
xcodebuild -project "$root/native/macos/DataSynx.xcodeproj" -scheme DataSynx -configuration Release -arch "$arch" \
  -derivedDataPath "$stage/xcode" ONLY_ACTIVE_ARCH=NO CODE_SIGNING_ALLOWED=NO \
  MARKETING_VERSION="$version" CURRENT_PROJECT_VERSION="$version" DSX_UPDATE_FEED="$feed" \
  ${DSX_SPARKLE_PUBLIC_KEY:+DSX_SPARKLE_PUBLIC_KEY="$DSX_SPARKLE_PUBLIC_KEY"} \
  build -quiet

rm -rf "$app"
mkdir -p "$out"
cp -R "$stage/xcode/Build/Products/Release/DataSynx.app" "$app"
# The agent beside the app, under the name the app looks for (AgentLauncher).
cp -R "$stage/publish/." "$app/Contents/MacOS/"
mv "$app/Contents/MacOS/DataSynx.Agent" "$app/Contents/MacOS/datasynx-agent"
# Sparkle's XPC services are for sandboxed apps; DataSynx isn't sandboxed, so they go (Sparkle's guidance).
rm -rf "$app/Contents/Frameworks/Sparkle.framework/Versions/B/XPCServices"
plutil -lint "$app/Contents/Info.plist"

# One architecture per bundle: universal libraries (libsodium from NuGet, Swift's back-deployment libraries) keep only
# this build's slice, so the Apple Silicon DMG carries no Intel code and the Intel one no ARM code. Before signing.
while IFS= read -r -d '' file; do
  archs="$(lipo -archs "$file" 2> /dev/null)" || continue   # not Mach-O
  [[ "$archs" == "$arch" ]] && continue
  [[ " $archs " == *" $arch "* ]] || { echo "$file has no $arch code ($archs)" >&2; exit 1; }
  lipo -thin "$arch" "$file" -output "$file.thin" && mv "$file.thin" "$file"
done < <(find "$app" -type f -print0)

appex="$app/Contents/PlugIns/DataSynxFinder.appex"
plutil -lint "$appex/Contents/Info.plist"
# The entitlements each part is signed with.
cp "$root/native/macos/FinderSync/DataSynxFinder.entitlements" "$stage/finder.entitlements"
cp "$root/native/macos/ShareExtension/DataSynxShare.entitlements" "$stage/share.entitlements"
share="$app/Contents/PlugIns/DataSynxShare.appex"
plutil -lint "$share/Contents/Info.plist"
cp "$root/packaging/macos/agent.entitlements" "$stage/agent.entitlements"
cp "$root/packaging/macos/app.entitlements" "$stage/app.entitlements"

identity="${DSX_SIGN_IDENTITY:--}"
if [[ "$identity" == "-" ]]; then
  sign=(codesign --force --sign -)
else
  sign=(codesign --force --sign "$identity" --options runtime --timestamp)
fi

# Inside out: every other file in Contents/MacOS first (the agent's libraries, and the .NET assemblies and config files,
# which macOS counts as code there and signs in extended attributes), then the agent and the extension with their
# entitlements, then the bundle, which signs the app's own executable with its entitlements and seals the rest.
while IFS= read -r -d '' file; do
  "${sign[@]}" "$file"
done < <(find "$app/Contents/MacOS" -type f ! -name DataSynx ! -name datasynx-agent -print0)
# The frameworks: Swift's libraries, then Sparkle inside out (its updater app and installer tool, then the framework).
while IFS= read -r -d '' file; do
  "${sign[@]}" "$file"
done < <(find "$app/Contents/Frameworks" -maxdepth 1 -type f -name '*.dylib' -print0)
sparkle="$app/Contents/Frameworks/Sparkle.framework"
"${sign[@]}" "$sparkle/Versions/B/Autoupdate"
"${sign[@]}" "$sparkle/Versions/B/Updater.app"
"${sign[@]}" "$sparkle"
"${sign[@]}" --entitlements "$stage/agent.entitlements" "$app/Contents/MacOS/datasynx-agent"
"${sign[@]}" --entitlements "$stage/finder.entitlements" "$appex"
"${sign[@]}" --entitlements "$stage/share.entitlements" "$share"
"${sign[@]}" --entitlements "$stage/app.entitlements" "$app"
codesign --verify --deep --strict "$app"
echo "$app"
