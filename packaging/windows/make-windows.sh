#!/usr/bin/env bash
# Builds the Windows client (F-8.16, D-75) for one architecture, unsigned: a per-user installer (no admin rights) and a
# portable zip, both made by Velopack (vpk, pinned in .config/dotnet-tools.json). Runs on Windows (CI's runners, in Git
# Bash); vpk can also pack for Windows from macOS or Linux ("[win]").
#
#   packaging/windows/make-windows.sh <win-x64|win-arm64> <version> <output folder>
#
# Writes DataSynx-Client-<version>-windows-<x64|arm64>-Setup.exe and DataSynx-Client-<version>-windows-<x64|arm64>.zip.
# Both hold the app (DataSynx.exe) with the agent in agent\ (its .NET libraries differ from the app's), as on Linux.
# The installer puts it in %LOCALAPPDATA%\DataSynxClient (not ...\DataSynx: that's the agent's data folder) and adds
# Start menu and desktop shortcuts; uninstalling keeps the sync folder and the agent's data.
set -euo pipefail

rid="${1:?runtime: win-x64 or win-arm64}"
version="${2:?version, e.g. 0.9.8}"
out="${3:?output folder}"
case "$rid" in win-x64) short=x64 ;; win-arm64) short=arm64 ;; *) echo "Unknown runtime $rid" >&2; exit 2 ;; esac
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "The version must look like 1.2.3" >&2; exit 2; }
for tool in dotnet; do command -v "$tool" > /dev/null || { echo "Missing: $tool" >&2; exit 2; }; done

root="$(cd "$(dirname "$0")/../.." && pwd)"
mkdir -p "$out"
out="$(cd "$out" && pwd)"
stage="$(mktemp -d)"
trap 'rm -rf "$stage"' EXIT

# The app and the agent, self-contained for the target.
publish() { dotnet publish "$root/src/$1/$1.csproj" -c Release -r "$rid" --self-contained -p:Version="$version" -o "$2" -nologo -v q; }
app="$stage/DataSynx"
publish DataSynx.Desktop "$app"
publish DataSynx.Agent "$app/agent"
mv "$app/DataSynx.Desktop.exe" "$app/DataSynx.exe"            # the apphost finds DataSynx.Desktop.dll by its embedded name
mv "$app/agent/DataSynx.Agent.exe" "$app/agent/datasynx-agent.exe"
cp "$root/packaging/windows/README.txt" "$app/README.txt"
find "$app" -name '*.pdb' -delete                             # symbols stay out of the packages
[[ -f "$app/datasynx.png" ]] || { echo "The app's icon wasn't published beside it" >&2; exit 1; }

# Velopack: the installer and the portable zip (each with Velopack's updater, for F-8.22).
directive=()
[[ "$(uname -s)" == MINGW* || "$(uname -s)" == MSYS* || "$(uname -s)" == CYGWIN* ]] || directive=("[win]")
(cd "$root" && dotnet tool restore > /dev/null)
(cd "$root" && dotnet vpk "${directive[@]}" pack --packId DataSynxClient --packVersion "$version" --packDir "$app" \
  --mainExe DataSynx.exe --packTitle DataSynx --packAuthors "DataSynx" --icon "$root/src/DataSynx.Desktop/Assets/datasynx.ico" \
  --runtime "$rid" --channel "$rid" --outputDir "$stage/velopack")

setup="$(ls "$stage"/velopack/*Setup.exe)"
portable="$(ls "$stage"/velopack/*Portable.zip)"
cp "$setup" "$out/DataSynx-Client-$version-windows-$short-Setup.exe"
cp "$portable" "$out/DataSynx-Client-$version-windows-$short.zip"

echo "Built:"
ls -l "$out/DataSynx-Client-$version-windows-$short-Setup.exe" "$out/DataSynx-Client-$version-windows-$short.zip"
