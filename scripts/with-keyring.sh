#!/bin/bash
# Runs a command inside a D-Bus session with an unlocked, throwaway GNOME Keyring (Linux, for the agent's Secret Service
# store, F-5.16). CI's Linux job runs the checks this way; locally: scripts/with-keyring.sh scripts/check.sh --full.
# Needs dbus-run-session and gnome-keyring-daemon (Debian/Ubuntu: apt install dbus gnome-keyring).
export XDG_DATA_HOME="$(mktemp -d)"
exec dbus-run-session -- bash -c 'echo -n test | gnome-keyring-daemon --unlock --components=secrets >/dev/null; "$@"' _ "$@"
