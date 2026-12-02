#!/usr/bin/env bash
# The compose install for the deployed-stack tests (F-9.1, F-9.6), sourced by compose-e2e.sh and compose-dr.sh: the
# images built from this checkout, installed as the runbook says (init.sh, the bundled store, add-store), with Caddy's
# TLS from its private CA (local_certs) for the made-up host names api/web/s3.datasynx.test; then the agent built for
# this machine. run_tester runs a test script in a plain Ubuntu container on the install's network, trusting that CA,
# in a throwaway keyring, with the Docker CLI and Compose (the install folder is mounted at its own path, so compose
# commands and backup.sh/restore.sh work from inside).
#
# Set before sourcing: project (compose project name); optionally DSX_E2E_WORKERS_ENV (extra "Name: value" lines for
# the Workers' environment). DSX_E2E_KEEP=1 leaves the install running. DSX_E2E_RELEASE=<version> installs that
# published release instead, as a user would (F-9.2a): its DataSynx-Server bundle, and its images from ghcr.io.
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd)"
work="$(mktemp -d)"
case "$(uname -m)" in arm64|aarch64) rid=linux-arm64 platform=linux/arm64 ;; *) rid=linux-x64 platform=linux/amd64 ;; esac
api=api.datasynx.test web=web.datasynx.test s3=s3.datasynx.test
step() { echo; echo "##### $*"; }

compose() { docker compose -p "$project" --project-directory "$work" -f "$work/compose.yaml" -f "$work/compose.storage.yaml" -f "$work/compose.e2e.yaml" "$@"; }
# Files the containers wrote as root (the agent build, backups) can't be removed by this user on a Linux host: remove
# them from a container too.
remove_work() {
  rm -rf "$work" 2> /dev/null && return 0
  docker run --rm --platform "$platform" -v "$work:/w" mcr.microsoft.com/dotnet/sdk:10.0-noble find /w -mindepth 1 -delete > /dev/null 2>&1 || true
  rm -rf "$work"
}
cleanup() {
  status=$?
  if [[ $status -ne 0 ]]; then compose logs --no-color --tail=60 api workers web caddy seaweedfs 2>&1 | tail -150 || true; fi
  if [[ "${DSX_E2E_KEEP:-}" != 1 ]]; then compose down -v --remove-orphans > /dev/null 2>&1 || true; remove_work; else echo "Left running: $work (project $project)"; fi
  exit $status
}
trap cleanup EXIT

release="${DSX_E2E_RELEASE:-}"
if [[ -n "$release" ]]; then
  [[ "$release" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "DSX_E2E_RELEASE must be a version like 1.2.3" >&2; exit 2; }
  step "Install release $release: its server bundle, its images from ghcr.io (nothing built)"
  curl -fsSL "https://github.com/JonathanFarina/data-synx/releases/download/v$release/DataSynx-Server-$release.tar.gz" \
    | tar -xz -C "$work" --strip-components 2 "datasynx-server-$release/compose"
  "$work/init.sh" "$api" "$web" "$s3" > /dev/null
  grep -qx "DSX_IMAGE_PREFIX=ghcr.io/jonathanfarina/datasynx" "$work/.env" && grep -qx "DSX_VERSION=$release" "$work/.env" \
    || { cat "$work/.env"; echo "init.sh didn't point the install at release $release's images" >&2; exit 1; }
else
  step "Images (from this checkout)"
  for t in api workers web; do
    docker build -q --platform "$platform" -f "$root/deploy/docker/Dockerfile" --target "$t" -t "datasynx/$t:e2e" "$root" > /dev/null
  done

  step "Install: init.sh, the bundled store, Caddy with its private CA"
  cp -R "$root/deploy/compose/." "$work/"
  rm -f "$work/.env" "$work/secrets.env"; rm -rf "$work/storage"
  "$work/init.sh" "$api" "$web" "$s3" > /dev/null
  sed -i.bak -e 's/^DSX_VERSION=.*/DSX_VERSION=e2e/' "$work/.env"
fi
cat >> "$work/secrets.env" <<'EOF'
Email__Smtp__Host=127.0.0.1
Email__Smtp__Port=2525
Email__Smtp__Security=None
EOF
cat > "$work/compose.e2e.yaml" <<EOF
# Test only: no host ports, the made-up names resolve to Caddy on the network, its private CA, and the CA trusted.
services:
  caddy:
    ports: !reset []
    environment: { DSX_CADDY_OPTIONS: local_certs }
    networks:
      datasynx: { aliases: [$api, $web, $s3] }
  api:
    volumes: ["./ca-bundle.crt:/etc/dsx/ca-bundle.crt:ro"]
    environment: { SSL_CERT_FILE: /etc/dsx/ca-bundle.crt }
  workers:
    volumes: ["./ca-bundle.crt:/etc/dsx/ca-bundle.crt:ro"]
    environment:
      SSL_CERT_FILE: /etc/dsx/ca-bundle.crt
$(printf '%s\n' "${DSX_E2E_WORKERS_ENV:-}" | sed '/^$/d; s/^/      /')
EOF
touch "$work/ca-bundle.crt"
compose up -d --no-build postgres seaweedfs seaweedfs-bucket web caddy
root_ca=/data/caddy/pki/authorities/local/root.crt
for _ in $(seq 1 60); do compose exec -T caddy test -f "$root_ca" && break; sleep 1; done
compose exec -T caddy cat "$root_ca" > "$work/caddy-root.crt"
{ compose exec -T caddy cat /etc/ssl/certs/ca-certificates.crt; cat "$work/caddy-root.crt"; } > "$work/ca-bundle.crt"
chmod 0644 "$work/ca-bundle.crt"
compose up -d --no-build api workers
for _ in $(seq 1 60); do [[ "$(docker inspect -f '{{.State.Status}}' "$project-seaweedfs-bucket-1")" == exited ]] && break; sleep 2; done

step "Storage: add-store (probed) and the default profile"
for _ in $(seq 1 30); do compose logs api 2>&1 | grep -q "Now listening" && break; sleep 2; done
compose run --rm --no-deps -T -v "$work/storage/settings.json:/store/settings.json:ro" workers \
  add-store --id bundled --provider s3 --name "Bundled store" --settings /store/settings.json --credentials /dev/stdin < "$work/storage/credentials.json"
compose run --rm --no-deps -T workers set-default-profile --id main --store bundled

step "The agent (self-contained, $rid)"
(cd "$root" && git ls-files -z -co --exclude-standard | COPYFILE_DISABLE=1 tar --no-xattrs --null -T - -cf -) \
  | docker run --rm -i --platform "$platform" -v "$work:/out" -v datasynx-nuget:/root/.nuget/packages mcr.microsoft.com/dotnet/sdk:10.0-noble bash -euo pipefail -c "
      mkdir /w && tar -C /w -xf -
      dotnet publish /w/src/DataSynx.Agent/DataSynx.Agent.csproj -c Release -r $rid --self-contained -o /out/agent -nologo -v q" > /dev/null

# What differs per install, as commands the test scripts run (through the Docker socket, inside the test container).
mkdir -p "$work/hooks"
cat > "$work/hooks/psql.sh" <<EOF
#!/bin/sh
exec docker exec -i $project-postgres-1 psql -U datasynx -d datasynx -v ON_ERROR_STOP=1 -tA "\$@"
EOF
cat > "$work/hooks/confirm.sh" <<EOF
#!/bin/sh
exec $work/hooks/psql.sh -c "UPDATE accounts SET email_verified_at = now() WHERE email_normalized = '\$EMAIL'"
EOF
printf '#!/bin/sh\nexec docker stop %s\n' "$project-api-1" > "$work/hooks/stop-api.sh"
printf '#!/bin/sh\nexec docker start %s\n' "$project-api-1" > "$work/hooks/start-api.sh"
cat > "$work/hooks/compose.env" <<EOF
export COMPOSE_PROJECT_NAME=$project COMPOSE_FILE=compose.yaml:compose.storage.yaml:compose.e2e.yaml
EOF
chmod +x "$work"/hooks/*.sh

run_tester() { # <script in deploy/test> [docker run options…]
  local script="$1"; shift
  case "$(uname -m)" in arm64|aarch64) darch=aarch64 ;; *) darch=x86_64 ;; esac
  docker run --rm --platform "$platform" --network "${project}_datasynx" -v /var/run/docker.sock:/var/run/docker.sock -v "$work:$work" \
    -v "$root/deploy/test:/tests:ro" -v "$root/scripts/with-keyring.sh:/usr/local/bin/with-keyring.sh:ro" \
    -e DSX_E2E_API="https://$api" -e DSX_E2E_WEB="https://$web" -e DSX_E2E_AGENT="$work/agent/DataSynx.Agent" \
    -e DSX_E2E_CONFIRM="$work/hooks/confirm.sh" -e DSX_E2E_STOP_API="$work/hooks/stop-api.sh" -e DSX_E2E_START_API="$work/hooks/start-api.sh" \
    -e DSX_E2E_PSQL="$work/hooks/psql.sh" -e DSX_E2E_INSTALL="$work" -e DSX_E2E_LARGE_MB="${DSX_E2E_LARGE_MB:-1024}" -e DSX_E2E_DIR=/root/e2e \
    "$@" ubuntu:24.04 bash -euo pipefail -c "
      apt-get update -qq > /dev/null
      DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends ca-certificates curl openssl dbus gnome-keyring libicu74 > /dev/null
      cp $work/caddy-root.crt /usr/local/share/ca-certificates/caddy-e2e.crt && update-ca-certificates > /dev/null
      curl -fsSL https://download.docker.com/linux/static/stable/$darch/docker-28.5.2.tgz | tar -xz -C /tmp && mv /tmp/docker/docker /usr/local/bin/
      mkdir -p /usr/local/lib/docker/cli-plugins
      curl -fsSL -o /usr/local/lib/docker/cli-plugins/docker-compose https://github.com/docker/compose/releases/download/v2.40.3/docker-compose-linux-$darch
      chmod +x /usr/local/lib/docker/cli-plugins/docker-compose
      with-keyring.sh /tests/$script"
}
