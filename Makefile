# DataSynx task runner (PLAN F-0.5). Run `make help` for the list.
SHELL := /usr/bin/env bash
SLN   := DataSynx.slnx
export DOTNET_CLI_TELEMETRY_OPTOUT := 1
export DOTNET_NOLOGO := 1

.PHONY: help setup build test test-db check up down reset smoke logs server

help: ## Show targets
	@grep -E '^[a-z-]+:.*## ' $(MAKEFILE_LIST) | awk -F':.*## ' '{printf "  %-8s %s\n", $$1, $$2}'

setup: ## One-time clone set-up (git hooks)
	scripts/setup-dev.sh

build: ## Build the solution (Release)
	dotnet build $(SLN) -c Release

test: ## Run all tests
	dotnet test --solution $(SLN) -c Release

test-db: ## Database tests against the dev stack's Postgres (run `make up` first)
	DSX_TEST_PG="Host=127.0.0.1;Port=5432;Username=datasynx;Password=$${DSX_DEV_PG_PASSWORD:-datasynx-dev-only};Database=postgres" \
	DSX_REQUIRE_PG=1 dotnet test --project tests/DataSynx.Data.Tests -c Release

check: ## Everything CI's Linux job runs (do this before every push)
	scripts/check.sh

# Creates the dev bucket only if it isn't there yet (make up runs again on every make server).
BUCKET_INIT := docker compose exec -T seaweedfs sh -c "echo 's3.bucket.list' | weed shell -master=localhost:9333 2>/dev/null | grep -q datasynx-dev || echo 's3.bucket.create -name datasynx-dev' | weed shell -master=localhost:9333 >/dev/null"

up: ## Start the local dev stack and wait until healthy
	docker compose up -d --wait --wait-timeout 180
	$(BUCKET_INIT)

down: ## Stop the dev stack (keeps data)
	docker compose down

reset: ## Stop the dev stack, delete its data, start fresh
	docker compose down -v --remove-orphans
	docker compose up -d --wait --wait-timeout 180
	$(BUCKET_INIT)

smoke: ## Prove every dev service answers
	scripts/dev-env-smoke.sh

logs: ## Follow dev stack logs
	docker compose logs -f

server: ## Run a whole DataSynx server here to try the apps (Docker services, API, web app); Ctrl+C stops it
	scripts/dev-server.sh

