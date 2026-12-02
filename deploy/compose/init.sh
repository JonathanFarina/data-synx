#!/usr/bin/env bash
# Prepares this folder for `docker compose up` (F-9.1): .env (the host names) and secrets.env (a random database
# password, a new master keyring, and SMTP settings to fill in). With a third host name, also the bundled store's
# access key and the files add-store needs (storage/). Never overwrites existing secrets: the keyring protects the
# server's stored credentials, and a new one would make them unreadable.
#
#   ./init.sh <api host> <web host> [<storage host>]     e.g. ./init.sh api.example.com web.example.com s3.example.com
set -euo pipefail
cd "$(dirname "$0")"   # the folder holding compose.yaml
api="${1:?usage: ./init.sh <api host> <web host> [<storage host>]}"
web="${2:?usage: ./init.sh <api host> <web host> [<storage host>]}"
s3="${3:-}"
host_re='^[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?$'
for h in "$api" "$web" ${s3:+"$s3"}; do [[ "$h" =~ $host_re ]] || { echo "'$h' isn't a host name" >&2; exit 2; }; done
for tool in openssl python3; do command -v "$tool" > /dev/null || { echo "Missing: $tool" >&2; exit 2; }; done
[[ ! -e secrets.env ]] || { echo "secrets.env already exists: it holds this server's master key; not overwriting it." >&2; exit 1; }

# A release's server bundle carries VERSION: pull that release's images. A source checkout builds its own.
if [[ -f VERSION ]]; then
  image_version="$(tr -d '[:space:]' < VERSION)"
  [[ "$image_version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "VERSION holds '$image_version', not a version" >&2; exit 1; }
  image_prefix=ghcr.io/jonathanfarina/datasynx images_note="this release's, from GitHub's container registry."
else
  image_version=local image_prefix=datasynx images_note="built from this checkout (docker compose -f compose.yaml -f compose.build.yaml build)."
fi

umask 077
cat > .env <<ENV
# Host names (DNS must point them at this server). Not secret.
DSX_API_HOST=$api
DSX_WEB_HOST=$web
DSX_S3_HOST=$s3
# The origin your storage's upload and download links use (your bucket's https URL, or the bundled store's).
DSX_STORAGE_ORIGIN=${s3:+https://$s3}
# A global Caddy option (optional), e.g. "email you@example.com" for Let's Encrypt's expiry notices.
DSX_CADDY_OPTIONS=
# Images: $images_note
DSX_IMAGE_PREFIX=$image_prefix
DSX_VERSION=$image_version
ENV
chmod 0644 .env

password="$(openssl rand -hex 24)"
# A new master keyring (the format of scripts/new-master-keyring.sh): one random 256-bit key, active.
key_id="$(date -u +%Y-%m-%d)-$(openssl rand -hex 3)"
keyring="$(python3 -I -c 'import json,sys; print(json.dumps({"active": sys.argv[1], "keys": {sys.argv[1]: sys.argv[2]}}, separators=(",", ":")))' "$key_id" "$(openssl rand -base64 32)")"
cat > secrets.env <<ENV
# Secrets for the database, the API and the Workers. Keep this file (0600) and back it up with the database:
# without ServerKeys__KeyringJson, the stored storage credentials can't be decrypted.
POSTGRES_PASSWORD=$password
Database__ConnectionString=Host=postgres;Database=datasynx;Username=datasynx;Password=$password
ServerKeys__KeyringJson=$keyring
# Email (sign-up confirmation, sharing notices): your SMTP relay.
Email__Smtp__Host=smtp.example.com
Email__Smtp__Port=587
Email__Smtp__Username=
Email__Smtp__Password=
Email__Smtp__From=DataSynx <no-reply@$web>
ENV

if [[ -n "$s3" ]]; then
  mkdir -p storage
  access="dsx$(openssl rand -hex 8)"
  secret="$(openssl rand -hex 24)"
  printf '{"identities":[{"name":"datasynx","credentials":[{"accessKey":"%s","secretKey":"%s"}],"actions":["Admin","Read","List","Tagging","Write"]}]}\n' "$access" "$secret" > storage/s3.json
  chmod 0644 storage/s3.json   # SeaweedFS reads it inside its container
  printf '{"bucket":"datasynx","service_url":"https://%s","force_path_style":true}\n' "$s3" > storage/settings.json
  chmod 0644 storage/settings.json
  printf '{"access_key_id":"%s","secret_access_key":"%s"}\n' "$access" "$secret" > storage/credentials.json
fi

echo "Wrote .env and secrets.env${s3:+ (and storage/ for the bundled store)}."
echo "Next: fill in the SMTP settings in secrets.env, point DNS at this server, then:"
[[ "$image_version" != local ]] || echo "  docker compose -f compose.yaml -f compose.build.yaml build      # the images, from this checkout"
if [[ -n "$s3" ]]; then
  echo "  docker compose -f compose.yaml -f compose.storage.yaml up -d"
else
  echo "  set DSX_STORAGE_ORIGIN in .env, then: docker compose up -d"
fi
echo "and follow https://github.com/JonathanFarina/data-synx/blob/main/docs/runbooks/deploy.md to add the storage and the first admin."
