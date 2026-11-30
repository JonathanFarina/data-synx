#!/usr/bin/env bash
# The disaster-recovery drills (F-9.6), against an installed DataSynx (compose-dr.sh), with real agents:
#
#   1. The database is restored from a backup (backup.sh, restore.sh). Changes made after the backup (new, edited and
#      deleted files) must never be lost or overwritten on the devices (G2.1); the devices bring the server up to date,
#      and a new device then gets every file intact.
#   2. The database and its backups are lost: a fresh database, the store re-added, every account restored from its
#      encrypted export (restore-namespace --all, F-4.10). Devices sign in again; a new device gets every file intact.
#
# Times are measured and printed (RTO: from the restore's start until the API answers again).
# Needs, from compose-install.sh: DSX_E2E_API, DSX_E2E_AGENT, DSX_E2E_CONFIRM, DSX_E2E_PSQL, DSX_E2E_INSTALL, DSX_E2E_DIR.
set -euo pipefail

API="${DSX_E2E_API:?}"; AGENT="${DSX_E2E_AGENT:?}"; PSQL="${DSX_E2E_PSQL:?}"; INSTALL="${DSX_E2E_INSTALL:?}"
: "${DSX_E2E_CONFIRM:?}"
DIR="${DSX_E2E_DIR:-$(mktemp -d)}"; OUT="$DIR/out"; mkdir -p "$OUT"
RUN="$(date +%s)-$RANDOM"
source "$INSTALL/hooks/compose.env"
pids=()

step() { echo; echo "=== $*"; }
fail() { echo "FAIL: $*" >&2; for f in "$OUT"/agent-*.log; do [ -f "$f" ] && { echo "--- $f"; tail -15 "$f"; }; done; exit 1; }
cleanup() { for p in "${pids[@]}"; do kill "$p" 2> /dev/null || true; done; wait 2> /dev/null || true; }
trap cleanup EXIT
stop() { kill "$1" 2> /dev/null || true; wait "$1" 2> /dev/null || true; }
listing() { (cd "$1" && find . -type f -not -path './.dsx-trash/*' -not -name '.dsx-*' -print0 | sort -z | xargs -0 -r sha256sum) | sed 's# \*\?\./# #'; }
until_true() { # what timeout condition
  local start=$SECONDS
  while [ $((SECONDS - start)) -lt "$2" ]; do eval "$3" && { echo "ok ($1) in $((SECONDS - start)) s"; return 0; }; sleep 2; done
  fail "$1: not within $2 s"
}
same() { [ "$(listing "$1")" = "$(listing "$2")" ]; }
status() { timeout 30 "$AGENT" status --data "$1" 2>&1 || true; }
start_agent() { # name data folder → PID in AGENT_PID
  "$AGENT" run --data "$2" --folder "$3" >> "$OUT/agent-$1.log" 2>&1 &
  AGENT_PID=$!; pids+=("$AGENT_PID")
  until_true "agent $1 up" 120 "case \"\$(status \"$2\")\" in UpToDate*|Syncing*) true;; *) false;; esac"
}
signup() { # email data name
  printf '%s\n%s\n' "$PASSWORD" "$PASSWORD" | "$AGENT" signup --server "$API" --email "$1" --data "$2" > "$DIR/signup.txt" || { cat "$DIR/signup.txt"; fail "sign-up for $1"; }
  rm -f "$DIR/signup.txt"
  EMAIL="$1" bash -c "$DSX_E2E_CONFIRM" > /dev/null || fail "confirming $1"
  signin "$1" "$2" "$3"
}
signin() { printf '%s\n' "$PASSWORD" | "$AGENT" signin --server "$API" --email "$1" --name "$3" --data "$2" > /dev/null || fail "sign-in for $3"; }
api_up() { curl -fsS -o /dev/null "$API/healthz"; }
check_nothing_lost() { # folder: every content of the state after the post-backup changes is still there (outside the
  # trash): at its path, or as a conflicted copy where the restored server had another version (G2.1)
  local folder="$1" missing
  missing="$(comm -23 <(awk '{print $1}' "$OUT/after-changes.txt" | sort -u) <(listing "$folder" | awk '{print $1}' | sort -u))"
  [ -z "$missing" ] || { grep -F "$missing" "$OUT/after-changes.txt"; return 1; }
}

PASSWORD="dr-$(openssl rand -hex 16)"
A_EMAIL="dr-a-$RUN@example.com"; X_EMAIL="dr-x-$RUN@example.com"
for d in a b x a3 x2; do mkdir -p "$DIR/$d-data" "$DIR/$d"; done

step "Two accounts, three devices, some files"
signup "$A_EMAIL" "$DIR/a-data" "A laptop"
signin "$A_EMAIL" "$DIR/b-data" "A desktop"
signup "$X_EMAIL" "$DIR/x-data" "X laptop"
mkdir -p "$DIR/a/Docs" "$DIR/x/Notes"
for f in alpha beta gamma; do echo "$f, first version" > "$DIR/a/Docs/$f.txt"; done
head -c 52428800 /dev/urandom > "$DIR/a/photos.bin"
echo "X's own note" > "$DIR/x/Notes/note.txt"
start_agent a "$DIR/a-data" "$DIR/a"; A_PID=$AGENT_PID
start_agent b "$DIR/b-data" "$DIR/b"; B_PID=$AGENT_PID
start_agent x "$DIR/x-data" "$DIR/x"; X_PID=$AGENT_PID
until_true "A's devices agree" 300 'same "$DIR/a" "$DIR/b" && [ -f "$DIR/b/photos.bin" ]'

step "Drill 1: backup, then changes the backup doesn't have"
(cd "$INSTALL" && ./backup.sh "$INSTALL/backups/drill1") | tee "$OUT/backup.txt"
echo "beta, edited after the backup" > "$DIR/a/Docs/beta.txt"
rm "$DIR/a/Docs/gamma.txt"
echo "made after the backup" > "$DIR/a/Docs/delta.txt"
mkdir -p "$DIR/a/New"; head -c 5242880 /dev/urandom > "$DIR/a/New/report.bin"
until_true "B has the changes" 300 'same "$DIR/a" "$DIR/b" && [ -f "$DIR/b/New/report.bin" ] && [ ! -e "$DIR/b/Docs/gamma.txt" ]'
listing "$DIR/a" > "$OUT/after-changes.txt"

step "Drill 1: the database is lost and restored from the backup"
started=$SECONDS
(cd "$INSTALL" && ./restore.sh "$INSTALL/backups/drill1") | tee "$OUT/restore.txt"
until_true "the API answers" 300 api_up
rto=$((SECONDS - started))
echo "RTO (restore started → API answering): ${rto} s"

step "Drill 1: the devices lose nothing and bring the server up to date"
sleep 15   # the devices reconnect, see the rewind, and sync
until_true "A and B agree again" 600 'same "$DIR/a" "$DIR/b" && case "$(status "$DIR/a-data")" in UpToDate*) true;; *) false;; esac'
check_nothing_lost "$DIR/a" || fail "A lost or reverted changes made after the backup"
check_nothing_lost "$DIR/b" || fail "B lost or reverted changes made after the backup"
[ ! -e "$DIR/a/Docs/gamma.txt" ] || echo "note: gamma.txt (deleted after the backup) came back from the restored server"
ls -R "$DIR/a" | grep -i "conflicted" && echo "note: conflicted copies above" || true
signin "$A_EMAIL" "$DIR/a3-data" "A new laptop"
start_agent a3 "$DIR/a3-data" "$DIR/a3"; A3_PID=$AGENT_PID
until_true "a new device gets every file" 600 'same "$DIR/a" "$DIR/a3"'
stop "$A3_PID"

step "Drill 2: wait for each account's export to cover its latest change"
until_true "exports up to date" 300 '[ "$("$PSQL" -c "SELECT count(*) FROM namespace_heads h WHERE NOT EXISTS (SELECT 1 FROM namespace_exports e WHERE e.account_id = h.account_id AND e.seq >= h.seq)")" = 0 ]'
listing "$DIR/a" > "$OUT/a-at-export.txt"; listing "$DIR/x" > "$OUT/x-at-export.txt"
stop "$A_PID"; stop "$B_PID"; stop "$X_PID"

step "Drill 2: the database and its backups are gone; restore every account from its export"
started=$SECONDS
cd "$INSTALL"
docker compose stop api workers > /dev/null
docker compose exec -T postgres psql -U datasynx -d postgres -v ON_ERROR_STOP=1 -q \
  -c "DROP DATABASE datasynx WITH (FORCE)" -c "CREATE DATABASE datasynx OWNER datasynx"
# The Workers migrate the empty database; the API stays down until the accounts (and the server's secrets) are back.
docker compose start workers > /dev/null
until_true "the schema is in place" 120 '"$PSQL" -c "SELECT count(*) FROM schema_migrations" > /dev/null 2>&1'
docker compose run --rm --no-deps -T -v "$INSTALL/storage/settings.json:/store/settings.json:ro" workers \
  add-store --id bundled --provider s3 --name "Bundled store" --settings /store/settings.json --credentials /dev/stdin < "$INSTALL/storage/credentials.json" > /dev/null
docker compose run --rm --no-deps -T workers set-default-profile --id main --store bundled > /dev/null
docker compose run --rm --no-deps -T workers restore-namespace --store bundled --all | tee "$OUT/restore-all.txt"
grep -q "2 account(s) found: 2 restored" "$OUT/restore-all.txt" || fail "not every account was restored"
docker compose run --rm --no-deps -T workers restore-namespace --store bundled --all | grep -q "0 restored, 2 already here" || fail "a second run should skip both"
docker compose restart workers > /dev/null
docker compose start api > /dev/null
until_true "the API answers" 300 api_up
cd - > /dev/null
echo "Recovery from exports: $((SECONDS - started)) s"

step "Drill 2: devices sign in again and lose nothing; a new device gets everything"
signin "$A_EMAIL" "$DIR/a-data" "A laptop"
signin "$X_EMAIL" "$DIR/x-data" "X laptop"
start_agent a "$DIR/a-data" "$DIR/a"; A_PID=$AGENT_PID
start_agent x "$DIR/x-data" "$DIR/x"; X_PID=$AGENT_PID
sleep 20
[ "$(listing "$DIR/a")" = "$(cat "$OUT/a-at-export.txt")" ] || { diff "$OUT/a-at-export.txt" <(listing "$DIR/a"); fail "A's files changed after the export restore"; }
[ "$(listing "$DIR/x")" = "$(cat "$OUT/x-at-export.txt")" ] || fail "X's files changed after the export restore"
signin "$X_EMAIL" "$DIR/x2-data" "X new laptop"
start_agent x2 "$DIR/x2-data" "$DIR/x2"
until_true "a new device of X gets every file" 600 'same "$DIR/x" "$DIR/x2"'
rm -rf "$DIR/a3" "$DIR/a3-data"; mkdir -p "$DIR/a3" "$DIR/a3-data"
signin "$A_EMAIL" "$DIR/a3-data" "A new laptop 2"
start_agent a3 "$DIR/a3-data" "$DIR/a3"
until_true "a new device of A gets every file" 600 'same "$DIR/a" "$DIR/a3"'

echo; echo "DR DRILLS PASSED (drill 1 RTO ${rto} s)"
