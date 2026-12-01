#!/usr/bin/env bash
# Installs the XcodeGen release DataSynx.xcodeproj is generated with, checked by its SHA-256, into <dir>/xcodegen, and
# prints its bin folder. CI uses it so a new Homebrew XcodeGen can't change the generated project under us; test.sh
# compares the project only when this version is installed. To move to a newer XcodeGen: update both lines, run this,
# regenerate (xcodegen in native/macos), and commit the project.
#
#   PATH="$(native/macos/install-xcodegen.sh "$RUNNER_TEMP"):$PATH"
set -euo pipefail
XCODEGEN_VERSION=2.49.0
XCODEGEN_SHA256=ae5598b33a19ad1e23e775d6648f97375c3529c970905f489358a21055b65e53

[[ "${1:-}" == --version ]] && { echo "$XCODEGEN_VERSION"; exit 0; }
dir="${1:?usage: install-xcodegen.sh <dir> | --version}"
mkdir -p "$dir"
zip="$dir/xcodegen-$XCODEGEN_VERSION.zip"
curl -fsSL --retry 3 -o "$zip" "https://github.com/yonaskolb/XcodeGen/releases/download/$XCODEGEN_VERSION/xcodegen.zip"
echo "$XCODEGEN_SHA256  $zip" | shasum -a 256 -c - > /dev/null || { echo "XcodeGen download failed its SHA-256 check" >&2; exit 1; }
rm -rf "$dir/xcodegen"; unzip -q "$zip" -d "$dir"; rm -f "$zip"
echo "$dir/xcodegen/bin"
