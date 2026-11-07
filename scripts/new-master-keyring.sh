#!/usr/bin/env bash
# Prints a server master keyring (F-2.6) for ServerKeys:KeyringFile or ServerKeys__KeyringJson.
#   scripts/new-master-keyring.sh                          a new keyring with one random 256-bit key
#   scripts/new-master-keyring.sh --rotate keyring.json    that keyring plus a new key, made active (old keys kept)
# The output is a secret: write it straight to its destination, never into the repo. Never reads stdin.
set -euo pipefail
existing='{"active":"","keys":{}}'
if [ "${1:-}" = "--rotate" ]; then
  [ -f "${2:-}" ] || { echo "usage: $0 [--rotate existing-keyring.json]" >&2; exit 2; }
  existing="$(cat "$2")"
elif [ $# -gt 0 ]; then
  echo "usage: $0 [--rotate existing-keyring.json]" >&2; exit 2
fi
id="$(date -u +%Y-%m-%d)-$(openssl rand -hex 3)"
key="$(openssl rand -base64 32)"
python3 -I -c '
import json, sys
ring = json.loads(sys.argv[1]); ring.setdefault("keys", {})[sys.argv[2]] = sys.argv[3]; ring["active"] = sys.argv[2]
print(json.dumps(ring, indent=2))
' "$existing" "$id" "$key"
