#!/usr/bin/env bash
# The deployed-stack E2E suite (F-9.1): real agents against an installed DataSynx (compose, Helm on k3s, a cloud), over
# its real TLS. It needs only the server's addresses and a few commands for what differs per install:
#
#   DSX_E2E_API        https://api.example.com          the API, as the apps use it
#   DSX_E2E_WEB        https://web.example.com          the web host
#   DSX_E2E_AGENT      path to datasynx-agent (Linux, self-contained)
#   DSX_E2E_CONFIRM    command confirming the address in $EMAIL (no mail is read; e.g. psql through docker/kubectl)
#   DSX_E2E_STOP_API   command taking the API away (every instance), for the offline check
#   DSX_E2E_START_API  command bringing it back
#   DSX_E2E_LARGE_MB   size of the large file (default 1024)
#   DSX_E2E_DIR        working folder (default: a new temporary one)
#
# Runs in a Secret Service session (scripts/with-keyring.sh): the agents keep device secrets only there (G1.6).
# Checks, each must pass: sign-up and two devices; a folder, a note and a large file arrive intact; rename, move and
# delete carry over (the delete to the local trash); a conflict keeps both versions; the server goes away, the agent
# says offline, keeps working and catches up; a kill mid-transfer resumes; final listings identical; a mass delete is
# held (last, as the hold stays); another account gets a shared folder, its updates, and loses it on revoke; the web
# host serves the link viewer and the API accepts the browser's calls from it.
set -euo pipefail

API="${DSX_E2E_API:?}"; WEB="${DSX_E2E_WEB:?}"; AGENT="${DSX_E2E_AGENT:?}"
: "${DSX_E2E_CONFIRM:?}" "${DSX_E2E_STOP_API:?}" "${DSX_E2E_START_API:?}"
LARGE_MB="${DSX_E2E_LARGE_MB:-1024}"
DIR="${DSX_E2E_DIR:-$(mktemp -d)}"
OUT="$DIR/out"; mkdir -p "$OUT"
RUN="$(date +%s)-$RANDOM"
A_DATA="$DIR/a-data"; B_DATA="$DIR/b-data"; C_DATA="$DIR/c-data"
A="$DIR/a-folder"; B="$DIR/b-folder"; C="$DIR/c-folder"
mkdir -p "$A_DATA" "$B_DATA" "$C_DATA" "$A" "$B" "$C"
pids=()

step() { echo; echo "=== $*"; }
fail() { echo "FAIL: $*" >&2; for f in "$OUT"/agent-*.log; do [ -f "$f" ] && { echo "--- $f"; tail -20 "$f"; }; done; exit 1; }
cleanup() { for p in "${pids[@]}"; do kill "$p" 2> /dev/null || true; done; wait 2> /dev/null || true; }
trap cleanup EXIT
stop() { kill ${2:+-9} "$1" 2> /dev/null || true; wait "$1" 2> /dev/null || true; }

listing() { # path → SHA-256 of every file, without the local trash and DataSynx's temporary files
  (cd "$1" && find . -type f -not -path './.dsx-trash/*' -not -path './Shared with me/*' -not -name '.dsx-*' -print0 | sort -z | xargs -0 -r sha256sum) | sed 's# \*\?\./# #'
}
converge() { # what, timeout, extra condition
  local what="$1" timeout="${2:-600}" extra="${3:-true}" start=$SECONDS
  while [ $((SECONDS - start)) -lt "$timeout" ]; do
    if [ "$(listing "$A")" = "$(listing "$B")" ] && eval "$extra"; then echo "converged ($what) in $((SECONDS - start)) s"; return 0; fi
    sleep 2
  done
  diff <(listing "$A") <(listing "$B") || true
  fail "$what: the folders didn't converge in ${timeout} s"
}
until_true() { # what, timeout, condition
  local what="$1" timeout="$2" start=$SECONDS
  while [ $((SECONDS - start)) -lt "$timeout" ]; do eval "$3" && { echo "ok ($what) in $((SECONDS - start)) s"; return 0; }; sleep 2; done
  fail "$what: not within ${timeout} s"
}
status() { timeout 30 "$AGENT" status --data "$1" 2>&1 || true; }
wait_status() { until_true "status $2" "${3:-120}" "case \"\$(status \"$1\")\" in \"$2\"*) true;; *) false;; esac"; }
start_agent() { # data folder log → AGENT_PID
  "$AGENT" run --data "$1" --folder "$2" >> "$3" 2>&1 &
  AGENT_PID=$!; pids+=("$AGENT_PID")
  until_true "agent up ($1)" 90 "case \"\$(status \"$1\")\" in UpToDate*|Syncing*) true;; *) false;; esac"
}
account() { # email password data name
  printf '%s\n%s\n' "$2" "$2" | "$AGENT" signup --server "$API" --email "$1" --data "$3" > "$DIR/signup.txt" || { cat "$DIR/signup.txt"; fail "sign-up for $1"; }
  grep -q "Account created" "$DIR/signup.txt" || fail "sign-up for $1"
  rm -f "$DIR/signup.txt"                      # it holds the recovery key
  EMAIL="$1" bash -c "$DSX_E2E_CONFIRM" > /dev/null || fail "confirming $1"
  printf '%s\n' "$2" | "$AGENT" signin --server "$API" --email "$1" --name "$4" --data "$3" > /dev/null || fail "sign-in for $4"
}

step "The web host and the API answer over TLS"
curl -fsS "$WEB/healthz" | grep -q ok || fail "$WEB/healthz"
page="$(curl -fsS -D "$OUT/link-headers.txt" "$WEB/l/$(cat /proc/sys/kernel/random/uuid)")" || fail "the link viewer page"
grep -qi '<html' <<< "$page" || fail "the link viewer page isn't HTML"
grep -i '^content-security-policy:' "$OUT/link-headers.txt" | grep -q "connect-src[^;]*${API#https://}" || fail "the link viewer may not call the API (CSP)"
curl -fsS "$WEB/config.json" | grep -q "\"$API\"" || fail "the web host doesn't point browsers at $API"
cors="$(curl -sS -o /dev/null -D - -X OPTIONS "$API/datasynx.sharing.v1.LinkService/GetLinkInfo" -H "Origin: $WEB" \
  -H 'Access-Control-Request-Method: POST' -H 'Access-Control-Request-Headers: content-type,x-grpc-web')"
grep -qi "^access-control-allow-origin: $WEB" <<< "$cors" || { echo "$cors"; fail "the API doesn't accept browser calls from $WEB (CORS)"; }

step "Two accounts; three devices"
PASSWORD="e2e-$(openssl rand -hex 16)"
A_EMAIL="e2e-a-$RUN@example.com"; C_EMAIL="e2e-c-$RUN@example.com"
account "$A_EMAIL" "$PASSWORD" "$A_DATA" "Machine A"
printf '%s\n' "$PASSWORD" | "$AGENT" signin --server "$API" --email "$A_EMAIL" --name "Machine B" --data "$B_DATA" > /dev/null || fail "sign-in for B"
account "$C_EMAIL" "$PASSWORD" "$C_DATA" "Machine C"
start_agent "$A_DATA" "$A" "$OUT/agent-a.log"; A_PID=$AGENT_PID
start_agent "$B_DATA" "$B" "$OUT/agent-b.log"; B_PID=$AGENT_PID
start_agent "$C_DATA" "$C" "$OUT/agent-c.log"; C_PID=$AGENT_PID

step "1. A new folder, a note and ${LARGE_MB} MB of random data arrive intact"
mkdir -p "$A/Docs"
echo "first note" > "$A/Docs/notes.txt"
head -c $((LARGE_MB * 1048576)) /dev/urandom > "$A/big.bin"
converge "large file" 1200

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
grep -q "edited on A" "$A/notes.txt" || fail "A's edit was lost"

step "4. The server goes away: A says offline, keeps working, and catches up"
bash -c "$DSX_E2E_STOP_API" > /dev/null || fail "stopping the API"
echo "made while offline" > "$A/offline.txt"
echo "edited offline" >> "$A/notes.txt"
wait_status "$A_DATA" Offline 180
bash -c "$DSX_E2E_START_API" > /dev/null || fail "starting the API"
converge "offline" 600 '[ -f "$B/offline.txt" ]'

step "5. A is killed mid-transfer and resumes"
mkdir -p "$A/Bulk"
for i in $(seq 1 100); do head -c 1048576 /dev/urandom > "$A/Bulk/f$i.bin"; done
head -c 209715200 /dev/urandom > "$A/Bulk/large.bin"
sleep 4
stop "$A_PID" hard
start_agent "$A_DATA" "$A" "$OUT/agent-a.log"; A_PID=$AGENT_PID
converge "after a kill" 900 '[ -f "$B/Bulk/large.bin" ]'
listing "$A" > "$OUT/listing-a.txt"; listing "$B" > "$OUT/listing-b.txt"
diff "$OUT/listing-a.txt" "$OUT/listing-b.txt" || fail "the final listings differ"
echo "$(wc -l < "$OUT/listing-a.txt") files identical on both devices"

step "6. Sharing with another account: it arrives, follows changes, and goes on revoke"
mkdir -p "$A/Papers"
echo "for C to read" > "$A/Papers/shared.txt"
converge "the shared folder's file" 300 '[ -f "$B/Papers/shared.txt" ]'
"$AGENT" share --path "$A/Papers" --email "$C_EMAIL" --data "$A_DATA" | tee "$OUT/share.txt"
until_true "the invitation reaches C" 120 '"$AGENT" shares --data "$C_DATA" | grep -q pending'
share_id="$("$AGENT" shares --data "$C_DATA" | awk '/pending/ {print $1; exit}')"
"$AGENT" accept --share "$share_id" --data "$C_DATA" | tee "$OUT/accept.txt"
mount="$(sed -n 's/^Accepted: it will appear in \(.*\)\.$/\1/p' "$OUT/accept.txt")"
[ -n "$mount" ] || fail "no mount path in: $(cat "$OUT/accept.txt")"
case "$mount" in /*) ;; *) mount="$C/$mount" ;; esac   # relative to C's sync folder
until_true "C has the shared file" 300 '[ "$(cat "$mount/shared.txt" 2> /dev/null)" = "for C to read" ]'
echo "changed by A" > "$A/Papers/shared.txt"
until_true "C has A's change" 300 '[ "$(cat "$mount/shared.txt" 2> /dev/null)" = "changed by A" ]'
"$AGENT" revoke --share "$share_id" --data "$A_DATA" | tee "$OUT/revoke.txt"
until_true "C's copy goes to its trash" 300 '[ ! -e "$mount/shared.txt" ]'

step "7. Deleting more than a quarter of the files waits for confirmation; nothing is deleted on B (last: the hold stays)"
bulk_files() { find "$1/Bulk" -type f -not -name '.dsx-*' | wc -l; }
before=$(bulk_files "$B")
rm "$A"/Bulk/f*.bin
wait_status "$A_DATA" WaitingForConfirmation 180
sleep 10
[ "$(bulk_files "$B")" = "$before" ] || fail "B lost files while the delete was held"

step "Sign out"
stop "$A_PID"; stop "$B_PID"; stop "$C_PID"
for d in "$A_DATA" "$B_DATA" "$C_DATA"; do "$AGENT" signout --data "$d" > /dev/null; done
echo; echo "E2E PASSED against $API"
