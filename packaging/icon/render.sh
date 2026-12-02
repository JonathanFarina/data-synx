#!/usr/bin/env bash
# Renders datasynx-icon.svg into every PNG the apps and emails use, and the Windows .ico (rsvg-convert, in Docker, so it's the same anywhere).
# Run it after changing the SVG, and commit the PNGs it writes.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"; repo="$(cd "$here/../.." && pwd)"
mac="native/macos/App/Assets.xcassets/AppIcon.appiconset"
targets=(
  "16 $mac/icon_16x16.png" "32 $mac/icon_16x16@2x.png"
  "32 $mac/icon_32x32.png" "64 $mac/icon_32x32@2x.png"
  "128 $mac/icon_128x128.png" "256 $mac/icon_128x128@2x.png"
  "256 $mac/icon_256x256.png" "512 $mac/icon_256x256@2x.png"
  "512 $mac/icon_512x512.png" "1024 $mac/icon_512x512@2x.png"
  "256 src/DataSynx.Desktop/Assets/app.png"
  "128 src/DataSynx.Mail/Resources/datasynx-icon.png"
  "16 packaging/icon/.ico/16.png" "24 packaging/icon/.ico/24.png" "32 packaging/icon/.ico/32.png"
  "48 packaging/icon/.ico/48.png" "64 packaging/icon/.ico/64.png" "128 packaging/icon/.ico/128.png"
  "256 packaging/icon/.ico/256.png"
)
mkdir -p "$repo/packaging/icon/.ico"
trap 'rm -rf "$repo/packaging/icon/.ico"' EXIT
script=""; files=()
for t in "${targets[@]}"; do
  set -- $t; files+=("$2")
  script+="rsvg-convert -w $1 -h $1 packaging/icon/datasynx-icon.svg -o '$2' && "
done
docker run --rm --platform linux/amd64 -v "$repo:/w" -w /w alpine:3.22 sh -c \
  "apk add --no-cache -q rsvg-convert > /dev/null 2>&1 || apk add --no-cache -q librsvg > /dev/null; ${script} chown $(id -u):$(id -g) $(printf "%s " "${files[@]}") && echo rendered ${#targets[@]} PNGs"
# The Windows executable's icon (F-8.16): those sizes in one .ico.
python3 -I "$here/make-ico.py" "$repo/src/DataSynx.Desktop/Assets/datasynx.ico" "$repo"/packaging/icon/.ico/{16,24,32,48,64,128,256}.png
echo "wrote src/DataSynx.Desktop/Assets/datasynx.ico"
