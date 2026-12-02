#!/usr/bin/env bash
# Runs a complete DataSynx server on this machine for trying the apps (development only, never production):
#   - the Docker services from compose.dev.yaml (Postgres, SeaweedFS as S3, Mailpit for email; make up);
#   - the API: http://localhost:5100 for the desktop app and agent (gRPC over HTTP/2), http://localhost:5101 for the browser;
#   - the web app: http://localhost:5080 (email links and public links open here);
#   - on the first run, SeaweedFS's bucket as the storage for every account.
# Ctrl+C stops the API and the web app; `make down` stops the Docker services (`make reset` also deletes their data).
#
#   scripts/dev-server.sh
#
# In the app: "Create account", server http://localhost:5100. The verification email is at http://localhost:8025; paste
# its link into the app.
# Its master keyring is made once in artifacts/dev (git-ignored) and is for this machine's throw-away data only.
# DSX_DEV_NO_DOCKER=1 skips Docker when Postgres (5432), SeaweedFS (8333) and an SMTP catcher (1025) already run.
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
cd "$root"
dev="$root/artifacts/dev"
mkdir -p "$dev"
chmod 700 "$dev"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

command -v dotnet > /dev/null || { echo "Install the .NET 10 SDK first (https://dotnet.microsoft.com/download)." >&2; exit 2; }
command -v npm > /dev/null || { echo "Install Node.js 22 or later first (https://nodejs.org), for the web app's pages." >&2; exit 2; }
if [[ "${DSX_DEV_NO_DOCKER:-}" != 1 ]]; then
  command -v docker > /dev/null || { echo "Docker isn't installed (OrbStack or Docker Desktop on a Mac)." >&2; exit 2; }
  docker info > /dev/null 2>&1 || { echo "Docker isn't running: start OrbStack or Docker Desktop, then try again." >&2; exit 2; }
  echo "Starting the Docker services…"
  make up > "$dev/compose.log" 2>&1 || { cat "$dev/compose.log" >&2; exit 1; }
fi

if [[ ! -s "$dev/keyring.json" ]]; then
  (umask 077; scripts/new-master-keyring.sh > "$dev/keyring.json")
fi

# Settings shared by the API and the Workers: appsettings.Development.json (database, Mailpit, open registration)
# plus the keyring and where the web app lives.
export ASPNETCORE_ENVIRONMENT=Development DOTNET_ENVIRONMENT=Development
export ServerKeys__KeyringFile="$dev/keyring.json"
export App__PublicBaseUrl=http://localhost:5080

echo "Building…"
# The web app's pages (link viewer, admin console) are built from web/ into its wwwroot, which git ignores.
if [[ ! -d web/node_modules || web/package-lock.json -nt web/node_modules ]]; then
  (cd web && npm ci --no-audit --no-fund) > "$dev/build.log" 2>&1 || { tail -30 "$dev/build.log" >&2; exit 1; }
fi
(cd web && npm run build) >> "$dev/build.log" 2>&1 || { tail -30 "$dev/build.log" >&2; exit 1; }
dotnet build src/DataSynx.Api -c Debug -v q -nologo >> "$dev/build.log" 2>&1 || { tail -30 "$dev/build.log" >&2; exit 1; }
dotnet build src/DataSynx.Workers -c Debug -v q -nologo >> "$dev/build.log" 2>&1 || { tail -30 "$dev/build.log" >&2; exit 1; }
dotnet build src/DataSynx.Web -c Debug -v q -nologo >> "$dev/build.log" 2>&1 || { tail -30 "$dev/build.log" >&2; exit 1; }

pids=()
stop() {
  for pid in "${pids[@]}"; do kill "$pid" 2> /dev/null || true; done
  wait 2> /dev/null || true
  echo
  echo "Stopped the API and the web app. The Docker services keep running: 'make down' stops them."
}
trap stop EXIT
trap 'exit 0' INT TERM

wait_for() { # port, name, log
  for _ in $(seq 1 90); do
    if (exec 3<> "/dev/tcp/127.0.0.1/$1") 2> /dev/null; then return 0; fi
    sleep 1
  done
  echo "$2 didn't start: the end of $3:" >&2
  tail -30 "$3" >&2
  exit 1
}

echo "Starting the API…"
mkdir -p src/DataSynx.Api/wwwroot # development mode expects one; empty, so git ignores it
(
  export Kestrel__Endpoints__Grpc__Url=http://localhost:5100 Kestrel__Endpoints__Grpc__Protocols=Http2
  export Kestrel__Endpoints__Browser__Url=http://localhost:5101 Kestrel__Endpoints__Browser__Protocols=Http1
  export Web__Origins__0=http://localhost:5080
  cd src/DataSynx.Api && exec dotnet run --no-build --no-launch-profile -c Debug
) > "$dev/api.log" 2>&1 &
pids+=($!)
wait_for 5100 "The API" "$dev/api.log"

# The first time: SeaweedFS's dev bucket as everyone's storage (the dev credentials are in deploy/dev, not secret).
if [[ ! -f "$dev/store-added" ]]; then
  echo "Adding the local S3 store…"
  printf '%s\n' '{ "bucket": "datasynx-dev", "service_url": "http://127.0.0.1:8333", "force_path_style": true }' > "$dev/store-settings.json"
  (umask 077; printf '%s\n' '{ "access_key_id": "datasynx-dev", "secret_access_key": "datasynx-dev-only" }' > "$dev/store-credentials.json")
  (cd src/DataSynx.Workers && dotnet run --no-build --no-launch-profile -c Debug -- add-store --id dev-s3 --provider s3 --name "Local SeaweedFS" \
     --settings "$dev/store-settings.json" --credentials "$dev/store-credentials.json") > "$dev/add-store.log" 2>&1 \
    || { cat "$dev/add-store.log" >&2; exit 1; }
  (cd src/DataSynx.Workers && dotnet run --no-build --no-launch-profile -c Debug -- set-default-profile --id main --store dev-s3) >> "$dev/add-store.log" 2>&1 \
    || { cat "$dev/add-store.log" >&2; exit 1; }
  rm -f "$dev/store-credentials.json"
  touch "$dev/store-added"
fi

echo "Starting the web app…"
(
  export ASPNETCORE_URLS=http://localhost:5080 Web__ApiUrl=http://localhost:5101 Web__StorageOrigins__0=http://127.0.0.1:8333
  cd src/DataSynx.Web && exec dotnet run --no-build --no-launch-profile -c Debug
) > "$dev/web.log" 2>&1 &
pids+=($!)
wait_for 5080 "The web app" "$dev/web.log"

cat <<EOF

DataSynx is running on this machine.
  Desktop app / agent:   server http://localhost:5100   ("Create account" the first time)
  Verification email:    http://localhost:8025 (Mailpit). Copy the link from the email and paste it into the app
                         (the web app has no verify-email page yet).
  Web app:               http://localhost:5080: public links (/l/…) open here; health at /healthz
  Logs:                  $dev/api.log, $dev/web.log
Ctrl+C to stop.
EOF
wait
