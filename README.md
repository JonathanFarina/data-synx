# DataSynx

End-to-end encrypted, multi-cloud file sync for macOS and Windows, by WCKDRZR Ltd.

Everything about what we're building, how, and how far along it is lives in [`docs/`](docs/README.md). Start there.

## Quickstart (macOS)

Prerequisites: [.NET 10 SDK](https://dotnet.microsoft.com/download), any 10.0 release (`brew install --cask dotnet-sdk`, check with `dotnet --list-sdks`), Docker Desktop (or another Docker engine with Compose v2), and gitleaks (`brew install gitleaks`).

```bash
git clone https://github.com/JonathanFarina/data-synx.git
cd data-synx
make setup      # enable the secret-scanning pre-commit hook
make check      # restore, build, test, vulnerability + secret checks (same as CI)
make up         # start Postgres, S3 (SeaweedFS), Azure (Azurite), GCS (fake-gcs-server), Mailpit
make smoke      # prove every service answers
```

| Service | Local endpoint | Dev credentials |
|---|---|---|
| PostgreSQL 18 | `localhost:5432`, db `datasynx` | `datasynx` / `datasynx-dev-only` |
| S3 (SeaweedFS) | `http://localhost:8333`, bucket `datasynx-dev` | `datasynx-dev` / `datasynx-dev-only` |
| Azure Blob (Azurite) | `http://localhost:10000/devstoreaccount1` | Azurite's well-known dev account |
| GCS (fake-gcs-server) | `http://localhost:4443`, bucket `datasynx-dev` | none |
| Mail (Mailpit) | SMTP `localhost:1025`, UI http://localhost:8025 | none |

These are throw-away, local-only values bound to 127.0.0.1. `make reset` wipes all dev data, and `make help` lists every target.
