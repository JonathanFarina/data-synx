#!/usr/bin/env bash
# The deployed-stack E2E suite (e2e.sh) against the docker compose install (F-9.1): see compose-install.sh.
#
#   deploy/test/compose-e2e.sh                 DSX_E2E_LARGE_MB=200 for a quicker run; DSX_E2E_KEEP=1 leaves it running
project=dsxe2e
source "$(dirname "$0")/compose-install.sh"

step "E2E"
run_tester e2e.sh
