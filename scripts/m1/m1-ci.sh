#!/usr/bin/env bash
# The M1 run (docs/runbooks/m1-run.md) on one CI machine, driven end to end: the server (API + Workers, PostgreSQL) and two
# agents with their own data folders and sync folders, against a real cloud store. Run by .github/workflows/m1.yml on a
# Windows runner (Git Bash); every check of the runbook's §5 is automated here and must pass.
#
# Needs: DSX_M1_BUCKET, DSX_M1_REGION, the cloud credentials in the environment (OIDC), PostgreSQL on localhost with
# PGUSER/PGPASSWORD, the master keyring at $M1_DIR/keyring.json. Writes logs and hash listings to $M1_DIR/out.
set -euo pipefail

M1_DIR="${M1_DIR:?}"
command -v cygpath >/dev/null && M1_DIR="$(cygpath -m "$M1_DIR")"   # C:/… on Windows: one form both bash and .NET read
OUT="$M1_DIR/out"; mkdir -p "$OUT"
SERVER=http://localhost:5080
EMAIL="m1-${GITHUB_RUN_ID:-local}@example.com"
PREFIX="m1/${GITHUB_RUN_ID:-local}-${GITHUB_RUN_ATTEMPT:-1}/"
A_DATA="$M1_DIR/a-data"; B_DATA="$M1_DIR/b-data"
A="$M1_DIR/a-folder"; B="$M1_DIR/b-folder"
mkdir -p "$A_DATA" "$B_DATA" "$A" "$B"
EXT=""; [ -n "${WINDIR:-}" ] && EXT=".exe"

step() { echo; echo "=== $*"; }
fail() { echo "FAIL: $*" >&2; exit 1; }

# A process started in the background, stopped by its Windows PID when there is one (Git Bash's kill can't always reach it).
stop() {
  local pid="$1" how="${2:-}"
  if [ -n "${WINDIR:-}" ] && [ -r "/proc/$pid/winpid" ]; then
    taskkill //PID "$(cat "/proc/$pid/winpid")" //T //F >/dev/null 2>&1 || true
  else
    kill ${how:+-9} "$pid" 2>/dev/null || true
  fi
  wait "$pid" 2>/dev/null || true
}

# Path → SHA-256 of every file in a sync folder, leaving out the local trash and DataSynx's own temporary files.
listing() {
  (cd "$1" && find . -type f -not -path './.dsx-trash/*' -not -name '.dsx-*' -print0 | sort -z | xargs -0 -r sha256sum) | sed 's# \*\?\./# #'
}

# Waits until both folders hold the same files with the same content (and, optionally, until a condition holds).
converge() {
  local what="$1" timeout="${2:-600}" extra="${3:-true}" start=$SECONDS
  while [ $((SECONDS - start)) -lt "$timeout" ]; do
    if [ "$(listing "$A")" = "$(listing "$B")" ] && eval "$extra"; then
      echo "converged ($what) in $((SECONDS - start)) s"
      return 0
    fi
    sleep 2
  done
  diff <(listing "$A") <(listing "$B") || true
  fail "$what: the folders didn't converge in ${timeout} s"
}

status() { timeout 30 "$M1_DIR/agent/DataSynx.Agent$EXT" status --data "$1" 2>&1 || true; }

wait_status() {
  local data="$1" want="$2" timeout="${3:-120}" start=$SECONDS
  while [ $((SECONDS - start)) -lt "$timeout" ]; do
    case "$(status "$data")" in "$want"*) echo "status: $want"; return 0;; esac
    sleep 2
  done
  echo "last status: $(status "$data")"
  fail "status never became $want"
}

# ---- server ----

step "Publish"
dotnet publish src/DataSynx.Api -c Release -o "$M1_DIR/api" -v q -nologo
dotnet publish src/DataSynx.Workers -c Release -o "$M1_DIR/workers" -v q -nologo
dotnet publish src/DataSynx.Agent -c Release -o "$M1_DIR/agent" -v q -nologo

export ASPNETCORE_ENVIRONMENT=Production DOTNET_ENVIRONMENT=Production
export Database__ConnectionString="Host=localhost;Database=datasynx;Username=${PGUSER:?};Password=${PGPASSWORD:?}"
export Database__MigrateOnStartup=true
export ServerKeys__KeyringFile="$M1_DIR/keyring.json"
export App__PublicBaseUrl="$SERVER"
export Registration__Open=true
# No mail is sent in this run: the address is confirmed in the database instead (runbook §4, fallback).
export Email__Smtp__Host=127.0.0.1 Email__Smtp__Port=2525 Email__Smtp__Security=None Email__Smtp__From="DataSynx <no-reply@localhost>"
# gRPC over cleartext HTTP/2 on the loopback interface only (no certificate on a CI machine).
export Kestrel__Endpoints__Grpc__Url="$SERVER" Kestrel__Endpoints__Grpc__Protocols=Http2

start_api() {
  "$M1_DIR/api/DataSynx.Api$EXT" >> "$OUT/api.log" 2>&1 &
  API_PID=$!
  for _ in $(seq 1 120); do
    if (exec 3<>/dev/tcp/127.0.0.1/5080) 2>/dev/null; then sleep 2; return 0; fi
    sleep 1
  done
  tail -50 "$OUT/api.log"; fail "the API didn't start"
}

step "Start the API (migrates the database)"
start_api

step "Add the store and make it the default"
printf '{"bucket":"%s","region":"%s","key_prefix":"%s"}' "${DSX_M1_BUCKET:?}" "${DSX_M1_REGION:?}" "$PREFIX" > "$M1_DIR/store-settings.json"
(cd "$M1_DIR/workers" && "./DataSynx.Workers$EXT" add-store --id m1-store --provider s3 --name "M1 store" --settings "$M1_DIR/store-settings.json") | tee "$OUT/add-store.txt"
(cd "$M1_DIR/workers" && "./DataSynx.Workers$EXT" set-default-profile --id main --store m1-store)
"$M1_DIR/workers/DataSynx.Workers$EXT" >> "$OUT/workers.log" 2>&1 &
WORKERS_PID=$!

# ---- account and devices ----

step "Create the account (the recovery key goes to a file that isn't kept)"
PASSWORD="m1-$(openssl rand -hex 16)"
printf '%s\n%s\n' "$PASSWORD" "$PASSWORD" | "$M1_DIR/agent/DataSynx.Agent$EXT" signup --server "$SERVER" --email "$EMAIL" --data "$A_DATA" > "$M1_DIR/signup.txt"
grep -q "Account created" "$M1_DIR/signup.txt" || fail "sign-up"
rm -f "$M1_DIR/signup.txt"
psql -h localhost -d datasynx -c "UPDATE accounts SET email_verified_at = now() WHERE email_normalized = '$EMAIL'" | grep -q "UPDATE 1" || fail "email confirmation"

step "Sign in two devices"
printf '%s\n' "$PASSWORD" | "$M1_DIR/agent/DataSynx.Agent$EXT" signin --server "$SERVER" --email "$EMAIL" --name "Machine A" --data "$A_DATA"
printf '%s\n' "$PASSWORD" | "$M1_DIR/agent/DataSynx.Agent$EXT" signin --server "$SERVER" --email "$EMAIL" --name "Machine B" --data "$B_DATA"

# The agents inherit the server's Kestrel__* variables on purpose: the agent's local API must ignore them.
start_agent() { # data folder sync-folder log → PID in AGENT_PID
  "$M1_DIR/agent/DataSynx.Agent$EXT" run --data "$1" --folder "$2" >> "$3" 2>&1 &
  AGENT_PID=$!
  for _ in $(seq 1 60); do
    case "$(status "$1")" in UpToDate*|Syncing*) return 0;; esac
    sleep 1
  done
  tail -30 "$3"; fail "an agent didn't start"
}

start_agent "$A_DATA" "$A" "$OUT/agent-a.log"; A_PID=$AGENT_PID
start_agent "$B_DATA" "$B" "$OUT/agent-b.log"; B_PID=$AGENT_PID

# ---- the runbook's checks ----

step "1. A new folder, a note and 1 GB of random data arrive intact"
mkdir -p "$A/Docs"
echo "first note" > "$A/Docs/notes.txt"
head -c 1073741824 /dev/urandom > "$A/big.bin"
converge "1 GB" 900

step "2. Rename, move and delete carry over; the delete goes to the local trash"
mv "$A/Docs" "$A/Papers"
mv "$A/Papers/notes.txt" "$A/notes.txt"
rm "$A/big.bin"
converge "rename/move/delete" 300 '[ -d "$B/Papers" ] && [ -f "$B/notes.txt" ] && [ ! -e "$B/big.bin" ]'
find "$B/.dsx-trash" -name 'big.bin*' | grep -q . || fail "big.bin isn't in B's local trash"

step "3. Both edit one file with B stopped: both versions survive as a conflict"
stop "$B_PID"
echo "edited on A" > "$A/notes.txt"
sleep 5
echo "edited on B, while it was stopped" > "$B/notes.txt"
start_agent "$B_DATA" "$B" "$OUT/agent-b.log"; B_PID=$AGENT_PID
converge "conflict" 300 'ls "$A" | grep -q "conflicted copy"'
cat "$A"/notes*conflicted* | grep -q "edited on B" || fail "B's edit isn't in the conflicted copy"
grep -q "edited on A" "$A/notes.txt" || fail "A's edit lost"
case "$(status "$B_DATA")" in *" 0 conflicts"*) fail "B's status shows no conflict";; esac

step "4. The server is unreachable: A says offline, keeps working, and catches up"
stop "$API_PID"
echo "made while offline" > "$A/offline.txt"
echo "edited offline" >> "$A/notes.txt"
wait_status "$A_DATA" Offline 120
start_api
converge "offline" 300 '[ -f "$B/offline.txt" ]'

step "6. A is killed mid-transfer and resumes"
mkdir -p "$A/Bulk"
for i in $(seq 1 100); do head -c 1048576 /dev/urandom > "$A/Bulk/f$i.bin"; done
head -c 209715200 /dev/urandom > "$A/Bulk/large.bin"
sleep 4
stop "$A_PID" hard
start_agent "$A_DATA" "$A" "$OUT/agent-a.log"; A_PID=$AGENT_PID
converge "after a kill" 900 '[ -f "$B/Bulk/large.bin" ]'

step "Final comparison"
listing "$A" > "$OUT/listing-a.txt"
listing "$B" > "$OUT/listing-b.txt"
diff "$OUT/listing-a.txt" "$OUT/listing-b.txt" || fail "the final listings differ"
echo "$(wc -l < "$OUT/listing-a.txt") files identical on both devices"

step "5. Deleting more than a quarter of the files waits for confirmation; nothing is deleted on B"
bulk_files() { find "$1/Bulk" -type f -not -name '.dsx-*' | wc -l; }   # DataSynx's own temporary files don't count
before=$(bulk_files "$B")
rm "$A"/Bulk/f*.bin
wait_status "$A_DATA" WaitingForConfirmation 180
sleep 10
[ "$(bulk_files "$B")" = "$before" ] || fail "B lost files while the delete was held ($before before, $(bulk_files "$B") now)"

step "Sign out and stop"
stop "$A_PID"; stop "$B_PID"
"$M1_DIR/agent/DataSynx.Agent$EXT" signout --data "$A_DATA"
"$M1_DIR/agent/DataSynx.Agent$EXT" signout --data "$B_DATA"
stop "$WORKERS_PID"; stop "$API_PID"
echo; echo "M1 RUN PASSED"
