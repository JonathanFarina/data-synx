#!/usr/bin/env bash
# Builds DataSynx.app (F-8.8, F-8.19): the native app and its Finder extension from native/macos/DataSynx.xcodeproj (D-66),
# with the self-contained .NET background agent for one architecture inside it.
#
#   packaging/macos/make-app.sh <osx-arm64|osx-x64> <version> <output folder>
#
# DSX_APP_GROUP names the app group the agent and the Finder extension share (F-8.9). A signed release uses
# "<Team ID>.com.datasynx" (action A3); the default is for development.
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
group="${DSX_APP_GROUP:-group.com.datasynx}"
[[ "$group" =~ ^[A-Za-z0-9][A-Za-z0-9.-]*$ && "$group" != *..* ]] || { echo "DSX_APP_GROUP isn't an app group ID" >&2; exit 2; }
case "$rid" in osx-arm64) arch=arm64 ;; osx-x64) arch=x86_64 ;; esac
app="$out/DataSynx.app"
stage="$(mktemp -d)"
trap 'rm -rf "$stage"' EXIT

# The agent: self-contained .NET for this architecture.
dotnet publish "$root/src/DataSynx.Agent" -c Release -r "$rid" --self-contained -p:Version="$version" -o "$stage/publish" -nologo -v q

# The app and its Finder extension, unsigned: everything is signed below, inside out, once the agent is in.
xcodebuild -project "$root/native/macos/DataSynx.xcodeproj" -scheme DataSynx -configuration Release -arch "$arch" \
  -derivedDataPath "$stage/xcode" ONLY_ACTIVE_ARCH=NO CODE_SIGNING_ALLOWED=NO \
  MARKETING_VERSION="$version" CURRENT_PROJECT_VERSION="$version" DSX_APP_GROUP="$group" \
  build -quiet

rm -rf "$app"
mkdir -p "$out"
cp -R "$stage/xcode/Build/Products/Release/DataSynx.app" "$app"
# The agent beside the app, under the name the app looks for (AgentLauncher).
cp -R "$stage/publish/." "$app/Contents/MacOS/"
mv "$app/Contents/MacOS/DataSynx.Agent" "$app/Contents/MacOS/datasynx-agent"
plutil -lint "$app/Contents/Info.plist"

# The group the agent writes Finder's badges into (FinderBadges.ContainerFolder reads it).
printf '%s\n' "$group" > "$app/Contents/Resources/app-group"

appex="$app/Contents/PlugIns/DataSynxFinder.appex"
plutil -lint "$appex/Contents/Info.plist"
# The entitlements, with the build's app group (they name it as $(DSX_APP_GROUP), as Xcode does).
for name in finder agent app; do
  case "$name" in finder) source="$root/native/macos/FinderSync/DataSynxFinder.entitlements" ;; *) source="$root/packaging/macos/$name.entitlements" ;; esac
  sed "s/\$(DSX_APP_GROUP)/$group/g" "$source" > "$stage/$name.entitlements"
done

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
"${sign[@]}" --entitlements "$stage/agent.entitlements" "$app/Contents/MacOS/datasynx-agent"
"${sign[@]}" --entitlements "$stage/finder.entitlements" "$appex"
"${sign[@]}" --entitlements "$stage/app.entitlements" "$app"
codesign --verify --deep --strict "$app"
echo "$app"
