#!/usr/bin/env bash
# The Linux packages (F-8.17) from a Mac (or any machine with Docker): builds both architectures in a .NET SDK container,
# then checks each in a plain Ubuntu container of its architecture, without .NET (check-linux.sh). The other architecture
# runs emulated (OrbStack and Docker Desktop do this).
#
#   packaging/linux/in-docker.sh <version> <output folder>
#
# DSX_CHECK_ONLY=1 checks packages already in the output folder without building them again.
#
# The container gets a copy of the working tree's files (tracked and untracked, not ignored), never the folder itself:
# a restore inside it would rewrite the Mac's obj/ folders.
set -euo pipefail

version="${1:?version, e.g. 0.8.0}"
out="${2:?output folder}"
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "The version must look like 1.2.3" >&2; exit 2; }
command -v docker > /dev/null && docker info > /dev/null 2>&1 || { echo "Docker isn't running (OrbStack or Docker Desktop)." >&2; exit 2; }
root="$(cd "$(dirname "$0")/../.." && pwd)"
mkdir -p "$out"
out="$(cd "$out" && pwd)"

sdk=mcr.microsoft.com/dotnet/sdk:10.0-noble
desktop=ubuntu:24.04
case "$(uname -m)" in arm64|aarch64) native=arm64 ;; *) native=amd64 ;; esac

# No extended attributes or AppleDouble (._*) files: macOS's tar would add them.
tree() { (cd "$root" && git ls-files -z -co --exclude-standard | COPYFILE_DISABLE=1 tar --no-xattrs --null -T - -cf -); }

[[ "${DSX_CHECK_ONLY:-}" == 1 ]] || {
echo "== building linux-x64 and linux-arm64 =="
tree | docker run --rm -i --platform "linux/$native" \
  -v datasynx-nuget:/root/.nuget/packages -v datasynx-packaging-tools:/root/.cache/datasynx-packaging -v "$out:/out" \
  "$sdk" bash -euo pipefail -c "
    apt-get update -qq > /dev/null && DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends file > /dev/null
    mkdir /work && tar -C /work -xf -
    for rid in linux-x64 linux-arm64; do /work/packaging/linux/make-linux.sh \"\$rid\" '$version' /out; done"
}

check() { # <docker platform> <tar suffix> <AppImage suffix>
  echo "== checking $2 on linux/$1 =="
  tree | docker run --rm -i --platform "linux/$1" --device /dev/fuse --cap-add SYS_ADMIN --security-opt apparmor=unconfined \
    -v "$out:/out:ro" "$desktop" bash -euo pipefail -c "
      apt-get update -qq > /dev/null
      DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends \
        xvfb fuse3 dbus gnome-keyring libicu74 libfontconfig1 libx11-6 libice6 libsm6 procps > /dev/null
      mkdir /work && tar -C /work -xf -
      useradd -m tester
      cp -r /work /home/tester/work && chown -R tester /home/tester/work
      su tester -c '/home/tester/work/scripts/with-keyring.sh /home/tester/work/packaging/linux/check-linux.sh \
        /out/DataSynx-Client-$version-linux-$2.tar.gz /out/DataSynx-Client-$version-linux-$3.AppImage'"
}
check arm64 arm64 aarch64
check amd64 x64 x86_64
echo "Done:"
ls -l "$out"/DataSynx-Client-"$version"-linux-*
