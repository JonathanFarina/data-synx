#!/usr/bin/env bash
# The disaster-recovery drills (dr-drill.sh, F-9.6) against the docker compose install: see compose-install.sh. The
# Workers run maintenance and exports every few seconds here, so drill 2 doesn't wait a day for its exports.
#
#   deploy/test/compose-dr.sh                  DSX_E2E_KEEP=1 leaves it running
project=dsxdr
DSX_E2E_WORKERS_ENV='Maintenance__Interval: "00:00:10"
Maintenance__ExportInterval: "00:00:05"'
source "$(dirname "$0")/compose-install.sh"

step "DR drills"
run_tester dr-drill.sh
