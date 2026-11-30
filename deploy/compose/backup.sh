#!/usr/bin/env bash
# Backs up the compose install (F-9.6): the database, then the bundled store (if any), then the settings and secrets,
# into one folder. In that order on purpose: a store copy taken after the dump holds every object the dump refers to
# (objects are only deleted after Maintenance:PackGracePeriod, 7 days, so finish within that). Restore with restore.sh.
#
#   ./backup.sh [<folder>]          default: backups/<UTC time>; keep the result somewhere else too
#
# The folder holds secrets.env (the master key): store it like the secrets it is.
set -euo pipefail
cd "$(dirname "$0")"
: "${COMPOSE_FILE:=compose.yaml$([[ -f storage/s3.json ]] && printf ':compose.storage.yaml')}"
export COMPOSE_FILE
out="${1:-backups/$(date -u +%Y%m%d-%H%M%S)}"
umask 077
mkdir -p "$out"
started=$SECONDS

echo "Database…"
docker compose exec -T postgres pg_dump -U datasynx -d datasynx --format=custom > "$out/database.dump.part"
mv "$out/database.dump.part" "$out/database.dump"

if [[ "$COMPOSE_FILE" == *compose.storage.yaml* ]]; then
  echo "Bundled store (paused while it's copied; the apps retry)…"
  store="$(docker compose ps -q seaweedfs)"
  docker compose pause seaweedfs > /dev/null
  trap 'docker compose unpause seaweedfs > /dev/null 2>&1 || true' EXIT
  docker run --rm --volumes-from "$store" --entrypoint tar chrislusf/seaweedfs:4.52 -C /data -czf - . > "$out/storage.tgz.part"
  docker compose unpause seaweedfs > /dev/null
  trap - EXIT
  mv "$out/storage.tgz.part" "$out/storage.tgz"
fi

echo "Settings and secrets…"
cp .env secrets.env "$out/"
[[ -d storage ]] && cp -R storage "$out/storage-config"
(cd "$out" && find . -type f ! -name SHA256SUMS -print0 | sort -z | xargs -0 sha256sum > SHA256SUMS)
echo "Backed up to $out in $((SECONDS - started)) s."
