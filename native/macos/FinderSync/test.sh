#!/usr/bin/env bash
# Runs the Finder extension's badge-rule tests (macOS, Swift toolchain).
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
out="$(mktemp -d)"
trap 'rm -rf "$out"' EXIT
swiftc -O "$here/BadgeFile.swift" "$here/AppLinkURL.swift" "$here/Tests/main.swift" -o "$out/badge-tests"
"$out/badge-tests" "$here/Tests/badges.json"
