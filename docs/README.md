# DataSynx — Project Docs

DataSynx is an end-to-end encrypted file sync service, similar to Dropbox, with:

- **Desktop clients** for macOS and Windows
- **User accounts** (sign-up, login, MFA, devices) and an **admin console**
- **Sharing**: files and folders shared between users with Viewer/Editor permissions, plus **public links** that open in any browser, all end-to-end encrypted
- **Zero-knowledge encryption**: stored blobs and metadata can only be decrypted with keys that exist on the account holder's devices
- **Very large file support**: streaming, content-defined chunking, resumable transfers, no file-size ceiling in the design
- **Efficient storage**: chunk-level de-duplication, compression, packing of small chunks
- **Multi-cloud**: the control plane runs on any cloud or on-premise, and storage (AWS S3 / any S3-compatible store such as SeaweedFS or Ceph, Azure Blob, Google Cloud Storage) is configured by admins at runtime behind one provider-agnostic abstraction
- **Fast sync**: saturates bandwidth for bulk transfers and keeps small edits propagating within seconds

This folder is the single source of truth for **what** we are building, **how**, and **how far along we are**.

## Map of the docs

| File | Purpose |
|---|---|
| [PLAN.md](PLAN.md) | **The master checklist.** Every feature, in build order, with acceptance criteria. Ticked off as each one is completed. |
| [GUARDRAILS.md](GUARDRAILS.md) | Rules that can't be broken while building (security, data safety, architecture boundaries, definition of done). |
| [OPEN-QUESTIONS.md](OPEN-QUESTIONS.md) | Decisions that need Jon's input. Each has a recommended default. |
| [DECISIONS.md](DECISIONS.md) | Architecture decision log: what was decided, why, and what was rejected. |
| [SESSION-LOG.md](SESSION-LOG.md) | One entry per working session: what was done, what's next, any blockers. |
| [architecture/overview.md](architecture/overview.md) | System context, components, and how data flows end to end. |
| [architecture/encryption.md](architecture/encryption.md) | Threat model, key hierarchy, cryptographic formats, sharing and public links. |
| [architecture/storage-and-multicloud.md](architecture/storage-and-multicloud.md) | Chunking, packs, the blob-store abstraction, admin-managed stores, garbage collection. |
| [architecture/sync-and-transfer.md](architecture/sync-and-transfer.md) | The sync model, conflict handling, and the transfer engine (bandwidth and latency). |
| [architecture/clients.md](architecture/clients.md) | macOS and Windows client structure, OS integration, packaging, updates. |
| [architecture/server-and-ops.md](architecture/server-and-ops.md) | Server API, database schema, accounts and auth, deployment, observability. |
| [assessment/existing-code.md](assessment/existing-code.md) | Review of the 2020–2022 code base and what (little) carries forward. |

## How we work across sessions

The build happens over many sessions. Every session follows the same loop so nothing gets lost between them:

1. **Start**: read `GUARDRAILS.md`, the last entry in `SESSION-LOG.md`, and `PLAN.md`.
2. **Pick**: take the next unticked item in `PLAN.md` whose dependencies are ticked, or built earlier in the same stage (D-62). (Jon can override the order.)
3. **Build**: implement it directly on `main` (D-30), following the guardrails.
4. **Prove**: the item's acceptance criteria are demonstrated by automated tests, run locally with the item's mutation checks; the item is marked *built*. Nothing is ticked on the strength of "it compiles."
5. **Close the stage** (D-62): when a stage's items are built, run the full local check (`scripts/check.sh --full`) and an on-demand CI run once, fix every failure, then tick the items `[x]` in `PLAN.md` with the date, the commit SHA and the CI run.
6. **Log**: append a `SESSION-LOG.md` entry covering what was done, decisions made, anything deferred, and the next item.

If a session uncovers new work, it is added to `PLAN.md` as a new item, in the right phase and with acceptance criteria. Silent scope creep isn't allowed, and neither are hidden TODOs.

## Status

**Plan accepted (2026-11-05), revised the same day for Jon's explicit answers** (sharing, cloud-agnostic, admin-configured storage, metering, direct-to-`main`). All decisions are in [DECISIONS.md](DECISIONS.md). The credentials have been rotated, so the build starts at **F-0.1**.
