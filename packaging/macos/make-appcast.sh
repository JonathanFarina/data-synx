#!/usr/bin/env bash
# Writes the update feed (F-8.13, D-68) for one architecture's DMG: an appcast with one item, the DMG's EdDSA signature
# and length, as Sparkle reads it. The feed is attached to the GitHub release beside the DMG; installed apps read the
# copy on the latest *published* release (drafts are invisible), so nothing reaches anyone until Jon publishes.
#
#   packaging/macos/make-appcast.sh <dmg> <version> <arm64|x64> <output.xml>
#
# The signing key: Sparkle's in the login keychain (generate_keys put it there), or DSX_SPARKLE_KEY_FILE (CI: the
# SPARKLE_ED_PRIVATE_KEY secret, written to a file). DSX_RELEASE_BASE overrides where the DMG is downloaded from (the
# end-to-end update test serves it locally).
#
# The update window shows the version's notes from CHANGELOG.md, carried in the feed (packaging/release-notes.py; or
# DSX_RELEASE_NOTES), not the GitHub page, which would load the whole site; its "Version History" opens that page.
set -euo pipefail

dmg="${1:?the DMG}"
version="${2:?version, e.g. 1.2.3}"
arch="${3:?arm64 or x64}"
out="${4:?output .xml}"
[[ -f "$dmg" ]] || { echo "No DMG at $dmg" >&2; exit 2; }
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "The version must look like 1.2.3" >&2; exit 2; }
case "$arch" in arm64|x64) ;; *) echo "The architecture is arm64 or x64" >&2; exit 2 ;; esac
root="$(cd "$(dirname "$0")/../.." && pwd)"
base="${DSX_RELEASE_BASE:-https://github.com/JonathanFarina/data-synx/releases/download/v$version}"

# Sparkle's tools, at the version the app pins (Swift Package Manager fetches them once into artifacts/).
tools="${DSX_SPARKLE_DD:-$root/artifacts/sparkle-tools}"
bin="$tools/SourcePackages/artifacts/sparkle/Sparkle/bin"
if [[ ! -x "$bin/sign_update" ]]; then
  xcodebuild -resolvePackageDependencies -project "$root/native/macos/DataSynx.xcodeproj" -scheme DataSynx \
    -derivedDataPath "$tools" -quiet > /dev/null
fi
[[ -x "$bin/sign_update" ]] || { echo "Sparkle's sign_update wasn't found under $tools" >&2; exit 1; }

if [[ -n "${DSX_SPARKLE_KEY_FILE:-}" ]]; then
  attributes="$("$bin/sign_update" --ed-key-file "$DSX_SPARKLE_KEY_FILE" "$dmg")"
else
  attributes="$("$bin/sign_update" "$dmg")"
fi
# sign_update prints: sparkle:edSignature="…" length="…"
[[ "$attributes" =~ ^sparkle:edSignature=\"[A-Za-z0-9+/=]+\"\ length=\"[0-9]+\"$ ]] || { echo "sign_update said: $attributes" >&2; exit 1; }

notes="$(python3 -I "$root/packaging/release-notes.py" "$version" --html)" || exit 1

name="$(basename "$dmg")"
date="$(LC_ALL=C date -u '+%a, %d %b %Y %H:%M:%S +0000')"
cat > "$out" <<XML
<?xml version="1.0" encoding="utf-8"?>
<rss version="2.0" xmlns:sparkle="http://www.andymatuschak.org/xml-namespaces/sparkle">
  <channel>
    <title>DataSynx updates (macOS $arch)</title>
    <item>
      <title>DataSynx $version</title>
      <pubDate>$date</pubDate>
      <sparkle:version>$version</sparkle:version>
      <sparkle:shortVersionString>$version</sparkle:shortVersionString>
      <sparkle:minimumSystemVersion>15.0</sparkle:minimumSystemVersion>
      <description><![CDATA[$notes]]></description>
      <sparkle:fullReleaseNotesLink>https://github.com/JonathanFarina/data-synx/releases/tag/v$version</sparkle:fullReleaseNotesLink>
      <enclosure url="$base/$name" type="application/octet-stream" $attributes/>
    </item>
  </channel>
</rss>
XML
xmllint --noout "$out"
echo "$out"
