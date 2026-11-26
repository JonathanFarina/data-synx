#!/usr/bin/env bash
# Packs a built DataSynx.app into a DMG (F-8.12), signs it, and with notary credentials has Apple notarise it and
# staples the ticket, so it opens without a Gatekeeper warning even offline.
#
#   packaging/macos/make-dmg.sh <path to DataSynx.app> <output .dmg>
#
# DSX_SIGN_IDENTITY: the Developer ID Application identity (unset: an unsigned DMG, for development).
# Notarise with either DSX_NOTARY_PROFILE (a notarytool keychain profile, as on a Mac: see release-local.sh) or
# DSX_NOTARY_KEY (path to an App Store Connect API key, .p8), DSX_NOTARY_KEY_ID and DSX_NOTARY_ISSUER (as in CI).
# Nothing here publishes anything: the DMG stays where it's written.
set -euo pipefail

app="${1:?path to DataSynx.app}"
dmg="${2:?output .dmg}"
[[ -d "$app/Contents/MacOS" ]] || { echo "$app isn't an app bundle" >&2; exit 2; }
identity="${DSX_SIGN_IDENTITY:--}"
stage="$(mktemp -d)"
trap 'rm -rf "$stage"' EXIT

mkdir -p "$stage/DataSynx"
cp -R "$app" "$stage/DataSynx/"
ln -s /Applications "$stage/DataSynx/Applications"
rm -f "$dmg"
hdiutil create -volname "DataSynx" -srcfolder "$stage/DataSynx" -fs APFS -format UDZO -ov "$dmg" > /dev/null

if [[ "$identity" != "-" ]]; then
  codesign --force --sign "$identity" --timestamp "$dmg"
  codesign --verify --strict "$dmg"
fi

if [[ -n "${DSX_NOTARY_PROFILE:-}" ]]; then
  notary=(--keychain-profile "$DSX_NOTARY_PROFILE")
elif [[ -n "${DSX_NOTARY_KEY:-}" ]]; then
  : "${DSX_NOTARY_KEY_ID:?the API key's ID}" "${DSX_NOTARY_ISSUER:?the API key's issuer ID}"
  notary=(--key "$DSX_NOTARY_KEY" --key-id "$DSX_NOTARY_KEY_ID" --issuer "$DSX_NOTARY_ISSUER")
else
  notary=()
fi

if [[ ${#notary[@]} -gt 0 ]]; then
  [[ "$identity" != "-" ]] || { echo "Notarising needs a Developer ID signature (DSX_SIGN_IDENTITY)." >&2; exit 2; }
  result="$stage/notary.json"
  xcrun notarytool submit "$dmg" "${notary[@]}" --wait --timeout 1h --output-format json > "$result"
  status="$(plutil -extract status raw -o - "$result" 2>/dev/null || true)"
  if [[ "$status" != "Accepted" ]]; then
    id="$(plutil -extract id raw -o - "$result" 2>/dev/null || true)"
    echo "Notarisation was '$status'." >&2
    [[ -n "$id" ]] && xcrun notarytool log "$id" "${notary[@]}" >&2 || true
    exit 1
  fi
  xcrun stapler staple "$dmg"
  xcrun stapler validate "$dmg"
  spctl --assess --type open --context context:primary-signature --verbose "$dmg"
fi

echo "$dmg"
