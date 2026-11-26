#!/usr/bin/env bash
# One command on a Mac (F-8.12): tests the Finder extension's rules, then builds, signs and notarises the Apple Silicon
# and Intel DMGs, without GitHub Actions. Nothing is uploaded or published: the DMGs land in artifacts/release/<version>.
#
#   packaging/macos/release-local.sh <version>          e.g. 0.8.0
#
# Needs, once:
#   - Xcode (or its command line tools) and the .NET 10 SDK;
#   - the "Developer ID Application" certificate with its private key in the login keychain;
#   - a notarytool profile called datasynx-notary, stored in the keychain from the App Store Connect API key:
#       xcrun notarytool store-credentials datasynx-notary --key ~/Downloads/AuthKey_XXXXXXXXXX.p8 \
#         --key-id XXXXXXXXXX --issuer <issuer id>
#     (after that the .p8 file can be deleted).
set -euo pipefail

version="${1:?version, e.g. 0.8.0}"
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "The version must look like 1.2.3" >&2; exit 2; }
[[ "$(uname -s)" == Darwin ]] || { echo "Run this on a Mac." >&2; exit 2; }
root="$(cd "$(dirname "$0")/../.." && pwd)"
profile="${DSX_NOTARY_PROFILE:-datasynx-notary}"

missing=()
command -v dotnet > /dev/null || missing+=(".NET 10 SDK (https://dotnet.microsoft.com/download)")
command -v swiftc > /dev/null || missing+=("Xcode command line tools (xcode-select --install)")
[[ ${#missing[@]} -eq 0 ]] || { printf 'Missing: %s\n' "${missing[@]}" >&2; exit 2; }

identity="$(security find-identity -v -p codesigning | grep -o '"Developer ID Application: [^"]*"' | head -1 | tr -d '"' || true)"
[[ -n "$identity" ]] || { echo "No 'Developer ID Application' certificate with its private key in your keychain." >&2; exit 2; }
team="$(sed -E 's/.*\(([A-Z0-9]{10})\)$/\1/' <<< "$identity")"
[[ "$team" =~ ^[A-Z0-9]{10}$ ]] || { echo "Couldn't read the team ID from '$identity'." >&2; exit 2; }
if ! xcrun notarytool history --keychain-profile "$profile" > /dev/null 2>&1; then
  echo "No working notarytool profile '$profile'. Store it once (see the top of this script):" >&2
  echo "  xcrun notarytool store-credentials $profile --key AuthKey_XXXXXXXXXX.p8 --key-id XXXXXXXXXX --issuer <issuer id>" >&2
  exit 2
fi

echo "Signing as: $identity"
echo "App group:  $team.com.datasynx"
out="$root/artifacts/release/$version"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$out"

"$root/native/macos/FinderSync/test.sh"
for rid in osx-arm64 osx-x64; do
  echo "== $rid =="
  DSX_SIGN_IDENTITY="$identity" DSX_APP_GROUP="$team.com.datasynx" "$root/packaging/macos/make-app.sh" "$rid" "$version" "$work/$rid"
  "$root/packaging/macos/check-app.sh" "$work/$rid/DataSynx.app"
  DSX_SIGN_IDENTITY="$identity" DSX_NOTARY_PROFILE="$profile" \
    "$root/packaging/macos/make-dmg.sh" "$work/$rid/DataSynx.app" "$out/DataSynx-$version-macos-${rid#osx-}.dmg"
done

(cd "$out" && shasum -a 256 ./*.dmg > SHA256SUMS)
echo
echo "Done. Signed and notarised:"
ls -1 "$out"
