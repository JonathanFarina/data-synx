#!/usr/bin/env bash
# One command on a Mac (F-8.12, F-8.19): runs the native app's checks, then builds, signs and notarises the Apple Silicon
# and Intel DMGs, without GitHub Actions, with their update feeds (F-8.13), and builds and checks the Linux AppImages and
# tarballs in Docker (F-8.17), and the server's install files (D-75). They land in artifacts/release/<version>.
# Nothing is published: with DSX_DRAFT=1 it also makes a DRAFT GitHub release with them (gh), which Jon publishes.
# The Windows packages are built on GitHub's Windows runners only (release.yml on a tag): a draft from here lacks them.
#
#   packaging/macos/release-local.sh <version>          e.g. 0.8.0
#
# Needs, once:
#   - Xcode 26 or later and the .NET 10 SDK;
#   - brew install protobuf swift-protobuf protoc-gen-grpc-swift (the native app's checks; xcodegen optional);
#   - the "Developer ID Application" certificate with its private key in the login keychain;
#   - a notarytool profile called datasynx-notary, stored in the keychain from the App Store Connect API key:
#       xcrun notarytool store-credentials datasynx-notary --key ~/Downloads/AuthKey_XXXXXXXXXX.p8 \
#         --key-id XXXXXXXXXX --issuer <issuer id>
#     (after that the .p8 file can be deleted);
#   - Sparkle's signing key in the login keychain (generate_keys, D-68): it signs each DMG for the update feed;
#   - Docker (OrbStack or Docker Desktop) for the Linux packages.
set -euo pipefail

version="${1:?version, e.g. 0.8.0}"
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "The version must look like 1.2.3" >&2; exit 2; }
[[ "$(uname -s)" == Darwin ]] || { echo "Run this on a Mac." >&2; exit 2; }
root="$(cd "$(dirname "$0")/../.." && pwd)"
profile="${DSX_NOTARY_PROFILE:-datasynx-notary}"

missing=()
command -v dotnet > /dev/null || missing+=(".NET 10 SDK (https://dotnet.microsoft.com/download)")
xcodebuild -version > /dev/null 2>&1 || missing+=("Xcode 26 or later (from the App Store), then: sudo xcode-select -s /Applications/Xcode.app")
command -v protoc-gen-grpc-swift-2 > /dev/null || missing+=("the Swift code generators: brew install protobuf swift-protobuf protoc-gen-grpc-swift")
docker info > /dev/null 2>&1 || missing+=("Docker, running (OrbStack or Docker Desktop), for the Linux packages")
[[ ${#missing[@]} -eq 0 ]] || { printf 'Missing: %s\n' "${missing[@]}" >&2; exit 2; }

identity="$(security find-identity -v -p codesigning | grep -o '"Developer ID Application: [^"]*"' | head -1 | tr -d '"' || true)"
if [[ -z "$identity" ]]; then
  echo "No valid 'Developer ID Application' certificate with its private key in your keychain." >&2
  invalid="$(security find-identity -p codesigning | grep 'Developer ID Application' || true)"
  if grep -q 'CSSMERR_TP_NOT_TRUSTED' <<< "$invalid"; then
    echo "It's there but not trusted: Apple's intermediate certificate is missing. Download 'Developer ID - G2'" >&2
    echo "(DeveloperIDG2CA.cer) from https://www.apple.com/certificateauthority/ and double-click it, then run this again." >&2
  elif [[ -n "$invalid" ]]; then
    echo "It's there but macOS doesn't accept it:" >&2
    echo "$invalid" >&2
  elif security find-certificate -c "Developer ID Application" > /dev/null 2>&1; then
    echo "The certificate is there without its private key (made on another Mac?). Import the .p12 you exported," >&2
    echo "or create a new one in Xcode: Settings > Accounts > your team > Manage Certificates > + > Developer ID Application." >&2
  else
    echo "Create one in Xcode: Settings > Accounts > your team > Manage Certificates > + > Developer ID Application" >&2
    echo "(only the team's Account Holder can), or import the .p12 you exported for GitHub." >&2
  fi
  exit 2
fi
team="$(sed -E 's/.*\(([A-Z0-9]{10})\)$/\1/' <<< "$identity")"
[[ "$team" =~ ^[A-Z0-9]{10}$ ]] || { echo "Couldn't read the team ID from '$identity'." >&2; exit 2; }
if ! xcrun notarytool history --keychain-profile "$profile" > /dev/null 2>&1; then
  echo "No working notarytool profile '$profile'. Store it once (see the top of this script):" >&2
  echo "  xcrun notarytool store-credentials $profile --key AuthKey_XXXXXXXXXX.p8 --key-id XXXXXXXXXX --issuer <issuer id>" >&2
  exit 2
fi

python3 -I "$root/packaging/release-notes.py" "$version" > /dev/null || exit 2 # before the long build: notes first

echo "Signing as: $identity"
out="$root/artifacts/release/$version"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$out"

"$root/native/macos/test.sh"
DSX_SIGN_IDENTITY="$identity" "$root/packaging/macos/test-update.sh" # an older build really updates to a newer one (F-8.13)
for rid in osx-arm64 osx-x64; do
  echo "== $rid =="
  DSX_SIGN_IDENTITY="$identity" "$root/packaging/macos/make-app.sh" "$rid" "$version" "$work/$rid"
  "$root/packaging/macos/check-app.sh" "$work/$rid/DataSynx.app"
  DSX_SIGN_IDENTITY="$identity" DSX_NOTARY_PROFILE="$profile" \
    "$root/packaging/macos/make-dmg.sh" "$work/$rid/DataSynx.app" "$out/DataSynx-Client-$version-macos-${rid#osx-}.dmg"
  "$root/packaging/macos/make-appcast.sh" "$out/DataSynx-Client-$version-macos-${rid#osx-}.dmg" "$version" "${rid#osx-}" "$out/appcast-${rid#osx-}.xml"
done

echo "== Linux =="
"$root/packaging/linux/in-docker.sh" "$version" "$out"

echo "== Server install files =="
python3 -I "$root/packaging/server/make-server-bundle.py" "$version" "$out" > /dev/null

(cd "$out" && shasum -a 256 ./*.dmg ./*.AppImage ./*.tar.gz > SHA256SUMS)
if [[ "${DSX_DRAFT:-}" == 1 ]]; then
  # A draft only: invisible to installed apps until Jon publishes it (D-65, D-68).
  # Publishing it also pushes the server's images to ghcr.io (server-images.yml, D-75).
  python3 -I "$root/packaging/release-notes.py" "$version" > "$work/notes.md"
  gh release create "v$version" "$out"/*.dmg "$out"/*.AppImage "$out"/*.tar.gz "$out"/appcast-*.xml "$out/SHA256SUMS" --draft --target "$(git -C "$root" rev-parse HEAD)" \
    --title "DataSynx $version" --notes-file "$work/notes.md"
fi
echo
echo "Done (the DMGs signed and notarised):"
ls -1 "$out"
