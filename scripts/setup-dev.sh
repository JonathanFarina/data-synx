#!/usr/bin/env bash
# One-time developer set-up for a DataSynx clone.
set -euo pipefail
cd "$(git rev-parse --show-toplevel)"
git config core.hooksPath .githooks
echo "Git hooks enabled (core.hooksPath=.githooks): pre-commit secret scan, pre-push full check."
command -v gitleaks >/dev/null 2>&1 || echo "WARNING: install gitleaks (brew install gitleaks) or commits will be blocked."
