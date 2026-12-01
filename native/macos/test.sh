#!/usr/bin/env bash
# The native macOS app's checks (F-8.18, D-66), on a Mac with Xcode:
#   1. the Swift agent API matches agent.proto (generate-protos.sh --check);
#   2. DataSynx.xcodeproj matches project.yml (when XcodeGen is installed);
#   3. DataSynxKit's tests, including the wire tests against the real agent (built here);
#   4. the Finder extension's badge tests, and the Share extension's;
#   5. the app builds (Release, unsigned).
#
#   native/macos/test.sh
#
# Needs: Xcode 26 or later, the .NET SDK, and brew install protobuf swift-protobuf protoc-gen-grpc-swift (XcodeGen optional: install-xcodegen.sh pins its version).
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

echo "== Swift agent API"
"$here/generate-protos.sh" --check

echo "== Xcode project"
pinned="$("$here/install-xcodegen.sh" --version)"
installed="$(command -v xcodegen > /dev/null && xcodegen --version 2>/dev/null | awk '{print $NF}' || true)"
if [[ -n "$installed" && "$installed" != "$pinned" ]]; then
  # Another XcodeGen release can generate a slightly different project: compare only with the one it was made with.
  [[ -z "${CI:-}" ]] || { echo "XcodeGen $installed installed, the project is made with $pinned (install-xcodegen.sh)" >&2; exit 1; }
  echo "XcodeGen $installed isn't the pinned $pinned: skipped (native/macos/install-xcodegen.sh installs it)."
elif [[ -n "$installed" ]]; then
  cp -R "$here/project.yml" "$here/App" "$here/FinderSync" "$here/ShareExtension" "$work/"
  ln -s "$here/DataSynxKit" "$work/DataSynxKit"
  (cd "$work" && xcodegen generate --quiet --spec project.yml)
  diff -q "$here/DataSynx.xcodeproj/project.pbxproj" "$work/DataSynx.xcodeproj/project.pbxproj" > /dev/null \
    || { echo "DataSynx.xcodeproj is out of date: run xcodegen in native/macos" >&2; exit 1; }
  echo "DataSynx.xcodeproj is current."
else
  [[ -z "${CI:-}" ]] || { echo "XcodeGen isn't installed (install-xcodegen.sh)" >&2; exit 1; }
  echo "XcodeGen isn't installed: skipped (native/macos/install-xcodegen.sh installs it)."
fi

echo "== DataSynxKit tests"
env -i HOME="$HOME" PATH="$PATH" TMPDIR="${TMPDIR:-/tmp}" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 \
  dotnet build "$root/src/DataSynx.Agent" -c Debug -o "$work/agent" -nologo -v q
DATASYNX_TEST_AGENT="$work/agent/DataSynx.Agent" swift test --package-path "$here/DataSynxKit"

echo "== Finder extension"
"$here/FinderSync/test.sh"
echo "== Share extension"
"$here/ShareExtension/test.sh"

echo "== App build"
xcodebuild -project "$here/DataSynx.xcodeproj" -scheme DataSynx -configuration Release -derivedDataPath "$work/dd" \
  CODE_SIGNING_ALLOWED=NO build -quiet
echo "native/macos: all checks passed."
