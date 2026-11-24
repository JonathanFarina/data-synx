#!/usr/bin/env bash
# One-time developer set-up for a DataSynx clone.
set -euo pipefail
cd "$(git rev-parse --show-toplevel)"
git config core.hooksPath .githooks
echo "Git hooks enabled (core.hooksPath=.githooks): secret scans before each commit and push (seconds). The full check runs once per stage: scripts/check.sh --full (D-62)."
command -v gitleaks >/dev/null 2>&1 || echo "WARNING: install gitleaks (brew install gitleaks) or commits will be blocked."
