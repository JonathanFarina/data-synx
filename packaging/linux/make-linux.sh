#!/usr/bin/env bash
# Builds the Linux packages (F-8.17): a tarball and an AppImage of the desktop app with its self-contained .NET agent,
# for one architecture. No signing identity is needed. Runs on Linux (on a Mac: packaging/linux/in-docker.sh).
#
#   packaging/linux/make-linux.sh <linux-x64|linux-arm64> <version> <output folder>
#
# Writes DataSynx-Client-<version>-linux-<x64|arm64>.tar.gz and DataSynx-Client-<version>-linux-<x86_64|aarch64>.AppImage. Both hold the
# same folder: the app (datasynx), its icon, and the agent in agent/ (its .NET libraries differ from the app's, so they
# can't share one folder). The AppImage's AppRun starts the agent when its first argument is "agent" (AppImage.cs).
# appimagetool and the AppImage runtime are pinned by version and SHA-256, downloaded once into DSX_TOOLS_CACHE.
set -euo pipefail

rid="${1:?runtime: linux-x64 or linux-arm64}"
version="${2:?version, e.g. 0.8.0}"
out="${3:?output folder}"
case "$rid" in linux-x64) arch=x86_64 ;; linux-arm64) arch=aarch64 ;; *) echo "Unknown runtime $rid" >&2; exit 2 ;; esac
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "The version must look like 1.2.3" >&2; exit 2; }
[[ "$(uname -s)" == Linux ]] || { echo "Build the Linux packages on Linux (on a Mac: packaging/linux/in-docker.sh)." >&2; exit 2; }
for tool in dotnet curl sha256sum tar gzip file; do # file: appimagetool uses it
  command -v "$tool" > /dev/null || { echo "Missing: $tool" >&2; exit 2; }
done

root="$(cd "$(dirname "$0")/../.." && pwd)"
here="$root/packaging/linux"
mkdir -p "$out"
out="$(cd "$out" && pwd)"
stage="$(mktemp -d)"
trap 'rm -rf "$stage"' EXIT

# The pinned tools: appimagetool for this machine, the runtime (the AppImage's first part) for the target.
appimagetool_version=1.9.1
runtime_version=20251108
declare -A sums=(
  [appimagetool-x86_64.AppImage]=ed4ce84f0d9caff66f50bcca6ff6f35aae54ce8135408b3fa33abfc3cb384eb0
  [appimagetool-aarch64.AppImage]=f0837e7448a0c1e4e650a93bb3e85802546e60654ef287576f46c71c126a9158
  [runtime-x86_64]=2fca8b443c92510f1483a883f60061ad09b46b978b2631c807cd873a47ec260d
  [runtime-aarch64]=00cbdfcf917cc6c0ff6d3347d59e0ca1f7f45a6df1a428a0d6d8a78664d87444
)
cache="${DSX_TOOLS_CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/datasynx-packaging}"
mkdir -p "$cache"
fetch() { # <file name> <url>: into the cache, checked against its pinned SHA-256 every time it's used
  local file="$cache/$1"
  if [[ ! -f "$file" ]]; then
    curl -fsSL --retry 3 -o "$file.part" "$2"
    mv "$file.part" "$file"
  fi
  echo "${sums[$1]}  $file" | sha256sum --check --quiet - || { rm -f "$file"; echo "$1 doesn't match its pinned SHA-256" >&2; exit 1; }
  chmod +x "$file"
  printf '%s\n' "$file"
}
host="$(uname -m)"
case "$host" in x86_64|aarch64) ;; arm64) host=aarch64 ;; *) echo "No appimagetool for a $host machine" >&2; exit 2 ;; esac
appimagetool="$(fetch "appimagetool-$host.AppImage" "https://github.com/AppImage/appimagetool/releases/download/$appimagetool_version/appimagetool-$host.AppImage")"
runtime="$(fetch "runtime-$arch" "https://github.com/AppImage/type2-runtime/releases/download/$runtime_version/runtime-$arch")"

# The app and the agent, self-contained for the target.
publish() { dotnet publish "$root/src/$1/$1.csproj" -c Release -r "$rid" --self-contained -p:Version="$version" -o "$2" -nologo -v q; }
app="$stage/DataSynx"
publish DataSynx.Desktop "$app"
publish DataSynx.Agent "$app/agent"
mv "$app/DataSynx.Desktop" "$app/datasynx"           # the apphost finds DataSynx.Desktop.dll by its embedded name
mv "$app/agent/DataSynx.Agent" "$app/agent/datasynx-agent"
cp "$here/README.txt" "$app/README.txt"
find "$app" -name '*.pdb' -delete                    # symbols stay out of the packages
[[ -f "$app/datasynx.png" ]] || { echo "The app's icon (datasynx.png) wasn't published beside it" >&2; exit 1; }
chmod -R u=rwX,go=rX "$app"
chmod 0755 "$app/datasynx" "$app/agent/datasynx-agent"

case "$rid" in linux-x64) short=x64 ;; *) short=arm64 ;; esac
tarball="$out/DataSynx-Client-$version-linux-$short.tar.gz"
# Reproducible-ish: fixed owner, sorted names, the files' times set to the commit's.
stamp="$(git -C "$root" log -1 --format=%ct 2> /dev/null || date +%s)"
tar --sort=name --owner=0 --group=0 --numeric-owner --mtime="@$stamp" -C "$stage" -cf - DataSynx | gzip -9n > "$tarball"

# The AppImage: AppRun, the desktop entry and icon at the top (appimagetool's layout), the same folder in usr/lib.
appdir="$stage/DataSynx.AppDir"
mkdir -p "$appdir/usr/lib"
cp -a "$app" "$appdir/usr/lib/datasynx"
install -m 0755 "$here/AppRun" "$appdir/AppRun"
install -m 0644 "$here/com.datasynx.app.desktop" "$appdir/com.datasynx.app.desktop"
install -m 0644 "$app/datasynx.png" "$appdir/datasynx.png"
ln -s datasynx.png "$appdir/.DirIcon"
image="$out/DataSynx-Client-$version-linux-$arch.AppImage"
# APPIMAGE_EXTRACT_AND_RUN: appimagetool is itself an AppImage, and containers rarely have FUSE.
APPIMAGE_EXTRACT_AND_RUN=1 ARCH="$arch" VERSION="$version" SOURCE_DATE_EPOCH="$stamp" \
  "$appimagetool" --no-appstream --runtime-file "$runtime" "$appdir" "$image" > "$stage/appimagetool.log" 2>&1 \
  || { cat "$stage/appimagetool.log" >&2; exit 1; }
chmod 0755 "$image"

echo "Built:"
ls -l "$tarball" "$image"
