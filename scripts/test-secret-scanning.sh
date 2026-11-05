#!/usr/bin/env bash
# Proves secret scanning works (PLAN F-0.1). Run locally or in CI.
#  1. The repository's full history is clean.
#  2. A planted secret is detected by the scanner with our config.
#  3. The pre-commit hook blocks a commit containing a planted secret.
#  4. The pre-commit hook allows a clean commit.
# Planted secrets are generated at runtime so none is ever committed.
set -euo pipefail

root="$(git rev-parse --show-toplevel)"
config="$root/.gitleaks.toml"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
fail() { echo "FAIL: $*" >&2; exit 1; }
pass() { echo "PASS: $*"; }

fake_aws_key() { printf 'AKIA%s' "$(LC_ALL=C tr -dc 'A-Z2-7' </dev/urandom | head -c 16)"; }

# 1. Full history of the current repo is clean.
gitleaks git --log-opts="--all" --redact --no-banner --config "$config" "$root" \
  || fail "secrets found in repository history"
pass "repository history is clean"

# 2. Planted secret is detected.
mkdir -p "$work/scan"
printf 'aws_access_key_id = %s\n' "$(fake_aws_key)" > "$work/scan/settings.ini"
if gitleaks dir --redact --no-banner --config "$config" "$work/scan" >/dev/null 2>&1; then
  fail "planted AWS key was NOT detected"
fi
pass "planted secret detected"

# 3 + 4. Pre-commit hook blocks a secret and allows clean content.
repo="$work/repo"
git init -q "$repo"
cp "$config" "$repo/.gitleaks.toml"
mkdir -p "$repo/.githooks" && cp "$root/.githooks/pre-commit" "$repo/.githooks/pre-commit"
git -C "$repo" config core.hooksPath .githooks
git -C "$repo" config user.email test@example.invalid
git -C "$repo" config user.name "hook test"

echo "hello" > "$repo/readme.txt"
git -C "$repo" add readme.txt .gitleaks.toml .githooks
git -C "$repo" commit -q -m "clean commit" >/dev/null 2>&1 || fail "hook blocked a clean commit"
pass "pre-commit allows clean commit"

printf 'aws_access_key_id = %s\n' "$(fake_aws_key)" > "$repo/settings.ini"
git -C "$repo" add settings.ini
if git -C "$repo" commit -q -m "leak" >/dev/null 2>&1; then
  fail "pre-commit hook allowed a commit containing a secret"
fi
pass "pre-commit blocks planted secret"

echo "All secret-scanning checks passed."
