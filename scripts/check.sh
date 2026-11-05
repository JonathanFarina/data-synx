#!/usr/bin/env bash
# Fast local checks to run before every push to main (GUARDRAILS G7).
# Mirrors the Linux CI job: locked restore, Release build (warnings as errors, NuGet audit),
# all tests (incl. architecture tests), vulnerable-package check and secret scanning.
set -euo pipefail
cd "$(git rev-parse --show-toplevel)"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

echo "==> restore (locked)"
dotnet restore DataSynx.slnx --locked-mode
echo "==> build (Release)"
dotnet build DataSynx.slnx -c Release --no-restore
echo "==> test"
dotnet test --solution DataSynx.slnx -c Release --no-build
echo "==> vulnerable packages"
if dotnet list DataSynx.slnx package --vulnerable --include-transitive 2>&1 | tee /dev/stderr | grep -q "has the following vulnerable packages"; then
  echo "Vulnerable packages found." >&2; exit 1
fi
echo "==> secret scanning"
scripts/test-secret-scanning.sh
echo "All checks passed."
