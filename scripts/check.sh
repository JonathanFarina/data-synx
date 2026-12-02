#!/usr/bin/env bash
# Fast local checks to run before every push to main (GUARDRAILS G7).
# Mirrors the Linux CI job: locked restore, Release build (warnings as errors, NuGet audit),
# all tests (incl. architecture tests), vulnerable-package check and secret scanning.
#
# Run it with --full once per stage, before that stage's CI run (D-62); CI runs only on demand. Use --full
# to require real PostgreSQL and the S3, Azure and GCS emulators, as CI's Linux job does, so nothing passes by
# skipping. Start them with `make up` (or point the DSX_TEST_* variables elsewhere).
set -euo pipefail
cd "$(git rev-parse --show-toplevel)"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

if [ "${1:-}" = "--full" ]; then
  # Same services as CI's Linux job, at the dev stack's addresses (compose.dev.yaml); existing values win.
  export DSX_REQUIRE_PG=1 DSX_REQUIRE_S3=1 DSX_REQUIRE_AZURE=1 DSX_REQUIRE_GCS=1
  : "${DSX_TEST_PG:=Host=127.0.0.1;Port=5432;Username=datasynx;Password=datasynx-dev-only;Database=postgres}"
  : "${DSX_TEST_S3_ENDPOINT:=http://127.0.0.1:8333}" "${DSX_TEST_S3_BUCKET:=datasynx-dev}"
  : "${DSX_TEST_S3_ACCESS_KEY:=datasynx-dev}" "${DSX_TEST_S3_SECRET_KEY:=datasynx-dev-only}"
  : "${DSX_TEST_AZURE_URL:=http://127.0.0.1:10000/devstoreaccount1}" "${DSX_TEST_AZURE_ACCOUNT:=devstoreaccount1}"
  : "${DSX_TEST_AZURE_KEY:=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==}"   # Azurite's published dev key
  : "${DSX_TEST_AZURE_CONTAINER:=datasynx-test}"
  # fake-gcs routes by host: use the one the dev stack's emulator announces (compose.dev.yaml: -public-host localhost:4443),
  # or signed ticket URLs land on a "bucket" named after the host and come back 404.
  : "${DSX_TEST_GCS_ENDPOINT:=http://localhost:4443}" "${DSX_TEST_GCS_BUCKET:=datasynx-test}"
  : "${DSX_E2E_LARGE_GB:=1}"   # the multi-device large-transfer test at 1 GB (D-51); needs about 3 GB of free disk
  export DSX_E2E_LARGE_GB
  export DSX_TEST_PG DSX_TEST_S3_ENDPOINT DSX_TEST_S3_BUCKET DSX_TEST_S3_ACCESS_KEY DSX_TEST_S3_SECRET_KEY \
    DSX_TEST_AZURE_URL DSX_TEST_AZURE_ACCOUNT DSX_TEST_AZURE_KEY DSX_TEST_AZURE_CONTAINER DSX_TEST_GCS_ENDPOINT DSX_TEST_GCS_BUCKET
  echo "==> full mode: PostgreSQL and the S3/Azure/GCS emulators are required"
fi

# Protocol lock (D-47): no unrecorded breaking change since what's already on origin/main.
lock=tests/DataSynx.Protocol.Tests/protocol-lock.txt
if git cat-file -e "origin/main:$lock" 2>/dev/null; then
  baseline="$(mktemp)"; trap 'rm -f "$baseline"' EXIT
  git show "origin/main:$lock" > "$baseline"
  export DSX_PROTOCOL_BASELINE="$baseline"
fi

echo "==> restore (locked)"
dotnet restore DataSynx.slnx --locked-mode
echo "==> build (Release)"
dotnet build DataSynx.slnx -c Release --no-restore
echo "==> web client (TypeScript, D-55): type check, the golden vectors under Node, and the built pages"
(cd web && npm ci --no-audit --no-fund --loglevel=error && npm test)
echo "==> test (the admin console's browser test uses the pages just built)"
dotnet test --solution DataSynx.slnx -c Release --no-build
if [ -n "${DSX_PLAYWRIGHT:-}" ] || node -e "require.resolve('playwright')" 2>/dev/null; then
  echo "==> web link viewer end-to-end (Chromium; CI adds Firefox, WebKit, Edge and the 5 GB download)"
  (cd web && node dist/test/viewer-e2e.mjs chromium)
fi
echo "==> vulnerable packages"
if dotnet list DataSynx.slnx package --vulnerable --include-transitive 2>&1 | tee /dev/stderr | grep -q "has the following vulnerable packages"; then
  echo "Vulnerable packages found." >&2; exit 1
fi
echo "==> secret scanning"
scripts/test-secret-scanning.sh
echo "All checks passed."
