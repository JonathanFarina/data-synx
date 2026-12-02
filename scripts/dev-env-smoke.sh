#!/usr/bin/env bash
# Proves every service in the local dev stack is up and usable (PLAN F-0.5).
# Run after `make up`. Exits non-zero on the first failure.
set -euo pipefail
cd "$(git rev-parse --show-toplevel)"
fail() { echo "FAIL: $*" >&2; exit 1; }
pass() { echo "PASS: $*"; }
retry() { for _ in $(seq 1 20); do "$@" && return 0; sleep 1; done; return 1; }

# PostgreSQL: run a query.
docker compose -f compose.dev.yaml exec -T postgres psql -U datasynx -d datasynx -tAc 'select 42' | grep -qx 42 \
  || fail "postgres query"
pass "postgres answers queries"

# S3 (SeaweedFS): endpoint answers with an S3 XML response, and the dev bucket exists.
retry sh -c 'curl -s http://127.0.0.1:8333/ | grep -q "<Error>\|ListAllMyBucketsResult"' || fail "s3 endpoint"
echo 's3.bucket.list' | docker compose -f compose.dev.yaml exec -T seaweedfs weed shell -master=localhost:9333 2>/dev/null | grep -q datasynx-dev \
  || fail "s3 bucket datasynx-dev missing"
pass "s3 (seaweedfs) endpoint up, bucket datasynx-dev exists"

# Azure Blob (Azurite): unauthenticated request gets an Azure storage error response (service alive).
retry sh -c 'curl -s -o /dev/null -w "%{http_code}" "http://127.0.0.1:10000/devstoreaccount1?comp=list" | grep -Eq "^(200|403)$"' \
  || fail "azurite blob endpoint"
pass "azure blob (azurite) endpoint up"

# GCS (fake-gcs-server): bucket listing includes the seeded dev bucket.
retry sh -c 'curl -sf http://127.0.0.1:4443/storage/v1/b | grep -q "\"datasynx-dev\""' || fail "gcs bucket datasynx-dev"
pass "gcs (fake-gcs-server) up, bucket datasynx-dev exists"

# Mail (Mailpit): send a message over SMTP and find it via the API.
marker="dsx-smoke-$$-$RANDOM"
printf 'From: smoke@datasynx.local\r\nTo: dev@datasynx.local\r\nSubject: %s\r\n\r\nhello\r\n' "$marker" > /tmp/dsx-mail.txt
curl -sf --url smtp://127.0.0.1:1025 --mail-from smoke@datasynx.local --mail-rcpt dev@datasynx.local --upload-file /tmp/dsx-mail.txt \
  || fail "smtp send"
retry sh -c "curl -sf 'http://127.0.0.1:8025/api/v1/search?query=subject:$marker' | grep -q '$marker'" || fail "mailpit did not receive mail"
pass "mail (mailpit) receives SMTP"

echo "Dev environment is healthy."
