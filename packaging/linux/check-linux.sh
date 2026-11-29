#!/usr/bin/env bash
# Checks the Linux packages (F-8.17) on a Linux machine of their architecture, and runs them for real:
#   - both hold the same folder (the app, its icon, the agent in agent/), built for the right architecture, and the
#     tarball's agent runs;
#   - the AppImage, mounted with FUSE as on a desktop, starts the app (in Xvfb, in a throwaway home); the app starts the
#     agent through the AppImage (a mount of its own), registers its menu entry and link handler pointing at the
#     .AppImage file with a lasting copy of the icon, and the agent's login item runs `<the .AppImage> agent serve`;
#   - once the app quits and its mount is gone, the agent still answers.
#
#   scripts/with-keyring.sh packaging/linux/check-linux.sh <tarball> <AppImage>
#
# Needs: the agent's Secret Service (scripts/with-keyring.sh), Xvfb, FUSE (/dev/fuse and fusermount3), and the X11,
# fontconfig and ICU libraries the app needs on any desktop (CI and in-docker.sh install them).
set -euo pipefail

tarball="$(readlink -f "${1:?the .tar.gz}")"
image="$(readlink -f "${2:?the .AppImage}")"
[[ "$(uname -s)" == Linux ]] || { echo "Check the Linux packages on Linux." >&2; exit 2; }
fail() { echo "check-linux: $*" >&2; exit 1; }

case "$(uname -m)" in x86_64) machine=3e00 ;; aarch64) machine=b700 ;; *) fail "unsupported machine $(uname -m)" ;; esac
elf_machine() { od -An -tx1 -j18 -N2 "$1" | tr -d ' \n'; } # e_machine, little-endian
[[ "$tarball" == *-linux-x64.tar.gz && "$image" == *-linux-x86_64.AppImage && $machine == 3e00 ]] \
  || [[ "$tarball" == *-linux-arm64.tar.gz && "$image" == *-linux-aarch64.AppImage && $machine == b700 ]] \
  || fail "the packages' names don't match this $(uname -m) machine (check each architecture on its own)"

work="$(mktemp -d)"
pids=()
cleanup() {
  for p in "${pids[@]}"; do kill "$p" 2> /dev/null || true; done
  pkill -u "$(id -u)" -f "$image agent serve" 2> /dev/null || true
  sleep 1
  rm -rf "$work"
}
trap cleanup EXIT

# --- The tarball -------------------------------------------------------------------------------------------------
mkdir "$work/tar"
tar -xzf "$tarball" -C "$work/tar"
folder="$work/tar/DataSynx"
for exe in datasynx agent/datasynx-agent; do
  [[ -x "$folder/$exe" ]] || fail "$exe is missing from the tarball or not executable"
  [[ "$(head -c4 "$folder/$exe" | od -An -c | tr -d ' ')" == '177ELF' ]] || fail "$exe isn't an ELF executable"
  [[ "$(elf_machine "$folder/$exe")" == "$machine" ]] || fail "$exe is built for another architecture"
done
[[ -f "$folder/datasynx.png" && -f "$folder/README.txt" ]] || fail "the tarball lacks the icon or the README"
[[ -z "$(find "$folder" -name '*.pdb')" ]] || fail "the tarball carries debug symbols"
[[ "$(tar --numeric-owner -tzvf "$tarball" | awk '{print $2}' | sort -u)" == "0/0" ]] || fail "the tarball's files should belong to 0/0 (root), not to whoever built it"
"$folder/agent/datasynx-agent" --help > /dev/null || fail "the tarball's agent doesn't run"

# --- The AppImage's contents -----------------------------------------------------------------------------------
[[ -x "$image" ]] || fail "the AppImage isn't executable"
[[ "$(od -An -tx1 -j8 -N3 "$image" | tr -d ' \n')" == 414902 ]] || fail "not a type 2 AppImage (no AI\\x02 magic)"
[[ "$(elf_machine "$image")" == "$machine" ]] || fail "the AppImage's runtime is for another architecture"
(cd "$work" && "$image" --appimage-extract > /dev/null) || fail "the AppImage doesn't extract"
root="$work/squashfs-root"
[[ -x "$root/AppRun" && -f "$root/com.datasynx.app.desktop" && -f "$root/datasynx.png" ]] || fail "AppRun, the desktop entry or the icon is missing"
diff <(cd "$folder" && find . | sort) <(cd "$root/usr/lib/datasynx" && find . | sort) > /dev/null \
  || fail "the AppImage's folder differs from the tarball's"
grep -qx 'Exec=datasynx %u' "$root/com.datasynx.app.desktop" || fail "the AppImage's entry doesn't open links with the app"

# --- The AppImage, run as on a desktop ------------------------------------------------------------------------
[[ -e /dev/fuse ]] && command -v fusermount3 > /dev/null || fail "FUSE is needed (/dev/fuse, fusermount3) to run the AppImage as a desktop does"
command -v Xvfb > /dev/null || fail "Xvfb is needed to start the app"
home="$work/home"
mkdir -p "$home"
export HOME="$home" XDG_DATA_HOME="$home/.local/share" XDG_CONFIG_HOME="$home/.config" XDG_DATA_DIRS="$work/no-system-entries"
unset DATASYNX_DATA DATASYNX_AGENT APPIMAGE APPDIR
data="$XDG_DATA_HOME/DataSynx"
mkdir -p "$data"
printf '{\n  "StartAtLogin": true\n}\n' > "$data/settings.json" # as after onboarding: the agent keeps its login item current

display=":$((100 + RANDOM % 400))"
Xvfb "$display" -nolisten tcp -screen 0 1280x800x24 > "$work/xvfb.log" 2>&1 &
pids+=($!)
export DISPLAY="$display"
sleep 1

"$image" --background > "$work/app.log" 2>&1 &
runtime_pid=$!
pids+=("$runtime_pid")
wait_for() { # <seconds> <what> <command…>
  local seconds="$1" what="$2"
  shift 2
  for _ in $(seq 1 "$((seconds * 2))"); do "$@" && return 0; sleep 0.5; done
  echo "--- app log"; cat "$work/app.log"; echo "--- processes"; ps -u "$(id -u)" -o pid,ppid,comm,args --forest | cut -c1-200; echo "--- FUSE mounts"; grep fuse /proc/mounts || true; fail "timed out waiting for $what"
}
entry="$XDG_DATA_HOME/applications/com.datasynx.app.desktop"
wait_for 90 "the app to register its menu entry" test -f "$entry"

app_pid="$(pgrep -u "$(id -u)" -x datasynx | head -1)"
agent_pid="$(pgrep -u "$(id -u)" -x datasynx-agent | head -1)"
[[ -n "$app_pid" && -n "$agent_pid" ]] || fail "the app and the agent should both be running"
env_of() { tr '\0' '\n' < "/proc/$1/environ" | sed -n "s/^$2=//p"; }
app_mount="$(env_of "$app_pid" APPDIR)"
agent_mount="$(env_of "$agent_pid" APPDIR)"
[[ -n "$app_mount" && -n "$agent_mount" && "$app_mount" != "$agent_mount" ]] || fail "the agent should run from a mount of its own (app: '$app_mount', agent: '$agent_mount')"
[[ "$(readlink "/proc/$agent_pid/exe")" == "$agent_mount/usr/lib/datasynx/agent/datasynx-agent" ]] || fail "the agent isn't the AppImage's"
[[ "$(env_of "$agent_pid" APPIMAGE)" == "$image" ]] || fail "the agent wasn't started through the .AppImage file"

grep -qxF "Exec=\"$image\" %u" "$entry" || { cat "$entry"; fail "the menu entry should run the .AppImage file"; }
icon="$XDG_DATA_HOME/icons/hicolor/256x256/apps/com.datasynx.app.png"
grep -qxF "Icon=$icon" "$entry" && cmp -s "$icon" "$root/datasynx.png" || { cat "$entry"; fail "the menu entry should use a lasting copy of the icon"; }
grep -qxF 'x-scheme-handler/datasynx=com.datasynx.app.desktop;' "$XDG_CONFIG_HOME/mimeapps.list" || fail "DataSynx isn't the datasynx: link handler"
login="$XDG_CONFIG_HOME/autostart/com.datasynx.agent.desktop"
wait_for 30 "the agent's login item" test -f "$login"
grep -qxF "Exec=\"$image\" \"agent\" \"serve\" \"--data\" \"$data\"" "$login" || { cat "$login"; fail "the agent's login item should run it through the .AppImage file"; }

# The app quits; its mount goes; the agent carries on.
kill "$app_pid"
# (The runtime execs AppRun, so the app is the process started; a helper serving the mount unmounts it once it's gone.)
wait_for 30 "the app to exit" bash -c "! kill -0 $runtime_pid 2> /dev/null"
wait_for 30 "the app's mount to go" test ! -e "$app_mount/AppRun"
kill -0 "$agent_pid" 2> /dev/null || fail "the agent stopped when the app quit"
"$image" agent status > "$work/status.txt" 2>&1 || { cat "$work/status.txt"; fail "the agent doesn't answer once the app has quit"; }
kill "$agent_pid"
echo "The Linux packages look right: $(basename "$tarball"), $(basename "$image")."
