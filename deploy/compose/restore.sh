#!/usr/bin/env bash
# Restores the compose install from a backup.sh folder (F-9.6): the database always; the bundled store only with
# --with-storage, when the store itself was lost (restoring it otherwise would throw away files saved since the backup).
# The API and Workers are stopped meanwhile and started again after. Devices that changed files after the backup bring
# the server up to date themselves when they reconnect.
#
#   ./restore.sh <backup folder> [--with-storage]
set -euo pipefail
cd "$(dirname "$0")"
backup="${1:?usage: ./restore.sh <backup folder> [--with-storage]}"
with_storage="${2:-}"
: "${COMPOSE_FILE:=compose.yaml$([[ -f storage/s3.json ]] && printf ':compose.storage.yaml')}"
export COMPOSE_FILE
(cd "$backup" && sha256sum --quiet -c SHA256SUMS) || { echo "The backup is incomplete or damaged (SHA256SUMS)." >&2; exit 1; }
key_of() { sed -n 's/^ServerKeys__KeyringJson=//p' "$1"; }
[[ "$(key_of "$backup/secrets.env")" == "$(key_of secrets.env)" ]] \
  || { echo "This install's master keyring differs from the backup's: restore secrets.env from the backup first." >&2; exit 1; }
started=$SECONDS

docker compose stop api workers > /dev/null
echo "Database…"
docker compose exec -T postgres psql -U datasynx -d postgres -v ON_ERROR_STOP=1 -q \
  -c "DROP DATABASE IF EXISTS datasynx WITH (FORCE)" -c "CREATE DATABASE datasynx OWNER datasynx"
docker compose exec -T postgres pg_restore -U datasynx -d datasynx --no-owner --exit-on-error < "$backup/database.dump"

if [[ "$with_storage" == --with-storage ]]; then
  [[ -f "$backup/storage.tgz" ]] || { echo "This backup has no bundled store." >&2; exit 1; }
  echo "Bundled store…"
  store="$(docker compose ps -aq seaweedfs)"
  docker compose stop seaweedfs > /dev/null
  docker run --rm -i --volumes-from "$store" --entrypoint sh chrislusf/seaweedfs:4.52 -c 'rm -rf /data/* && tar -C /data -xzf -' < "$backup/storage.tgz"
  docker compose start seaweedfs > /dev/null
fi

docker compose start api workers > /dev/null
echo "Restored from $backup in $((SECONDS - started)) s. The API and Workers are starting."
