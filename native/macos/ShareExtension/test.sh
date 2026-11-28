#!/usr/bin/env bash
# Runs the Share extension's tests (macOS, Swift toolchain).
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
out="$(mktemp -d)"
trap 'rm -rf "$out"' EXIT
swiftc -O "$here/ShareItems.swift" "$here/../FinderSync/AppLinkURL.swift" "$here/Tests/main.swift" -o "$out/share-tests"
"$out/share-tests"
