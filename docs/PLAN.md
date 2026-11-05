# DataSynx Build Plan

The master checklist. Work proceeds top to bottom, respecting `deps`. An item is ticked only when it meets the **Definition of Done** in [GUARDRAILS.md §G5](GUARDRAILS.md#g5-definition-of-done-for-ticking-any-plan-item).

**How to tick:** change `- [ ]` to `- [x]` and append `· ✅ YYYY-MM-DD · PR #n`.
**Markers:** 👤 = needs an action by Jon. All open questions were resolved on 2026-11-05 (defaults accepted, see [DECISIONS.md](DECISIONS.md) D-19–D-25).

## Progress

| Phase | Items | Done |
|---|---|---|
| 0 · Foundations | 6 | 0 |
| 1 · Core formats & crypto | 9 | 0 |
| 2 · Storage & multi-cloud | 8 | 0 |
| 3 · Accounts & auth | 9 | 0 |
| 4 · Namespace, journal & transfer coordination | 10 | 0 |
| 5 · Sync agent | 13 | 0 |
| 6 · Desktop apps | 13 | 0 |
| 7 · On-demand files *(post-v1.0)* | 3 | 0 |
| 8 · Production readiness & v1.0 | 8 | 0 |
| **Total** | **79** (76 for v1.0) | **0** |

**Milestones**
- **M1 — Engine proven headless:** Phases 0–5 done. Two agents on two machines sync real folders through a deployed server and real cloud storage. No UI yet.
- **M2 — Installable apps:** Phase 6 done. Signed, auto-updating macOS and Windows apps.
- **M3 — v1.0:** Phase 8 done.
- **M4 — On-demand files:** Phase 7 done (post-v1.0).

Parallelism: Phases 1 and 2 are independent once F-0.3 is done. Phase 3 can start once F-1.4/F-1.5 land.

---

## Phase 0 — Foundations

- [ ] **F-0.1 Credential clean-up & secret scanning** 👤 · deps: — · **blocked: waiting for Jon to confirm the rotation is done**
  - Jon rotates or revokes the AWS key, the Azure storage keys and the VM SSH key (see [assessment](assessment/existing-code.md)).
  - History purged with `git filter-repo` and force-pushed **after Jon's explicit go-ahead**.
  - gitleaks runs as a pre-commit hook and a CI job. A planted test secret fails the build.
- [ ] **F-0.2 Archive legacy & create clean `main`** · deps: F-0.1
  - Tag `legacy-2022` on the purged history. New `main` contains `/docs`, `.gitignore`, `.editorconfig` and the skeleton. The GitHub default branch is switched to it.
- [ ] **F-0.3 Solution skeleton & architecture tests** · deps: F-0.2
  - Every project in [overview §5](architecture/overview.md#5-repository-layout-target) exists and builds on .NET 10.
  - `Directory.Build.props` (nullable, warnings-as-errors, analyzers), `Directory.Packages.props`, `.editorconfig`.
  - Architecture tests encode G1.2, G1.3, G3.1, G3.2 and G3.6. A deliberately planted violation fails them.
- [ ] **F-0.4 CI pipeline** · deps: F-0.3
  - GitHub Actions: Linux build + test on every PR, plus a macOS and Windows build/test matrix. Coverage report, NuGet vulnerability audit, gitleaks, and a nightly workflow skeleton.
- [ ] **F-0.5 Local dev environment** · deps: F-0.3
  - `docker compose up` brings up Postgres, MinIO, Azurite, fake-gcs-server and Mailpit, all with health checks.
  - Task runner targets: `build`, `test`, `up`, `down`, `reset`. The quickstart in the root README works from a clean clone on macOS.
- [ ] **F-0.6 Observability & configuration baseline** · deps: F-0.3
  - OpenTelemetry (traces, metrics, logs) wired into Api, Workers and Agent. Options are validated at start-up.
  - Log-scrubbing test helper is in place (asserts no secret or name-like data is logged).

## Phase 1 — Core formats & crypto (`DataSynx.Core`)

- [ ] **F-1.1 FastCDC content-defined chunker** · deps: F-0.3
  - Streaming over `Stream`/`PipeReader`. Boundaries are deterministic (golden vectors).
  - A 1-byte insert or delete changes at most 2 chunks.
  - Throughput benchmark recorded. Parameters finalised against a test corpus, then documented and versioned.
- [ ] **F-1.2 BLAKE3 hashing (keyed + incremental)** · deps: F-0.3
  - Official BLAKE3 test vectors pass on all three OSes. Throughput benchmark recorded.
- [ ] **F-1.3 zstd compression with incompressibility detection** · deps: F-0.3
  - Round-trip property tests. The "keep only if it saves at least 5%" rule holds. The trial-compression heuristic is validated on jpg/mp4/zip/text samples.
- [ ] **F-1.4 Crypto module** · deps: F-0.3
  - Misuse-resistant API over AES-256-GCM, HKDF-SHA256, Argon2id, X25519, Ed25519 and a CSPRNG, plus a `SecretBytes` type with zeroing.
  - Standard test vectors pass on Linux, macOS and Windows: NIST GCM, RFC 5869, RFC 9106, RFC 7748, RFC 8032.
  - Banned-API analyzer active outside the module.
- [ ] **F-1.5 Key hierarchy & lifecycle** · deps: F-1.4
  - AMK and recovery key (24-word mnemonic) generation, wrap/unwrap, password change re-wrap, key epochs, device key pairs, AMK wrap to a device.
  - Every row of [encryption.md §5](architecture/encryption.md#5-account-lifecycle-and-its-consequences) is covered by tests. A wrong password or wrong recovery key fails cleanly. Golden vectors.
- [ ] **F-1.6 Chunk envelope v1** · deps: F-1.2, F-1.3, F-1.4
  - Seal and open. Swapping the chunk ID or any header byte fails authentication. Golden vectors.
- [ ] **F-1.7 Pack format v1** · deps: F-1.6
  - Writer and reader. The reader works from range reads alone. Corrupt or truncated footers are detected. Golden vectors.
- [ ] **F-1.8 File manifest v1 (with paging)** · deps: F-1.6
  - A 1,000,000-chunk manifest round-trips with bounded memory. Pages are encrypted and authenticated.
- [ ] **F-1.9 Encrypted names, name index, version MAC** · deps: F-1.4
  - NFC/NFD and case-folding tests (including Turkish ı/İ, German ß and emoji). AAD stops a name being moved to another node. A forged version MAC is rejected.

## Phase 2 — Storage & multi-cloud (`DataSynx.Storage.*`)

- [ ] **F-2.1 `IBlobStore`, `TransferTicket`, ticket executor, conformance suite** · deps: F-0.3
  - Contract per [storage doc §2.1](architecture/storage-and-multicloud.md#21-the-contract). Generic HTTP executor for tickets, with streaming, checksum headers and ranges.
  - The conformance suite covers ticket expiry, checksum mismatch rejection, ranges, missing objects, list paging, idempotent delete and large objects.
- [ ] **F-2.2 File-system provider (+ server-proxied ticket endpoint)** · deps: F-2.1
  - Passes 100% of the conformance suite.
- [ ] **F-2.3 S3 provider (AWS + S3-compatible)** · deps: F-2.1
  - 100% conformance against MinIO in CI. Nightly run against a real AWS bucket 👤 (test account).
- [ ] **F-2.4 Azure Blob provider** · deps: F-2.1
  - 100% conformance against Azurite in CI. Nightly run against a real Azure account 👤.
- [ ] **F-2.5 Google Cloud Storage provider** · deps: F-2.1
  - 100% conformance against fake-gcs-server in CI. Nightly run against a real GCS bucket 👤.
- [ ] **F-2.6 Storage profiles, placement, health** · deps: F-2.2
  - Per-account storage profile. Credentials bound from a secret store. Health checks and a circuit breaker per store. Switching providers changes **no** client or API code (proven by running the E2E suite against each provider).
- [ ] **F-2.7 Cross-cloud replication & read failover** · deps: F-2.6, F-4.4
  - The replication worker copies packs to replicas and lag is visible as a metric. With the primary store forced down, downloads keep working from the replica (chaos test).
- [ ] **F-2.8 Bucket baseline (IaC modules)** · deps: F-2.3, F-2.4, F-2.5
  - Terraform modules per cloud: private, public access blocked, SSE on, abort-incomplete-multipart lifecycle rule, access logging.

## Phase 3 — Accounts & auth (`DataSynx.Api`)

- [ ] **F-3.1 Postgres schema, migrations & test harness** · deps: F-0.5
  - Migrations apply from empty and upgrade cleanly. Integration tests run against real Postgres (Testcontainers).
- [ ] **F-3.2 Registration & email verification** · deps: F-3.1, F-1.5
  - The client creates keys locally. The server stores only verifier and wrapped keys. Verification email goes via an SMTP abstraction (Mailpit in dev). Uploads are blocked until the email is verified.
- [ ] **F-3.3 Login, tokens, device registration** · deps: F-3.2
  - PreLogin resists enumeration. Split-key login. ES256 access tokens. Rotating refresh tokens with reuse detection. Tokens are bound to the device.
- [ ] **F-3.4 MFA (TOTP + backup codes)** · deps: F-3.3
- [ ] **F-3.5 Change password & recovery-key reset** · deps: F-3.3
  - After either flow, all data written before it is still decryptable (tested).
- [ ] **F-3.6 Device management & approval** · deps: F-3.3
  - List, rename and revoke devices. A revoked device's refresh fails immediately. Optional AMK epoch rotation. A new device can be approved from an existing one without typing the password.
- [ ] **F-3.7 Abuse controls & audit log** · deps: F-3.3
  - Rate limits, exponential lockout, audit events for every security action, and a user-visible audit list.
- [ ] **F-3.8 Tiers & quotas** · deps: F-3.1
- [ ] **F-3.9 Account deletion** · deps: F-4.7
  - 7-day cancellation window, then metadata purge and blob GC (verified: no objects remain).

## Phase 4 — Namespace, journal & transfer coordination

- [ ] **F-4.1 Protocol v1 contracts** · deps: F-0.3
  - `.proto` files for all services in [server doc §1](architecture/server-and-ops.md#1-api-surface-datasynxprotocol-v1-grpc). A versioning policy is documented, and a breaking-change check runs in CI.
- [ ] **F-4.2 Namespace model & change feed** · deps: F-3.1, F-4.1
  - Nodes, versions and journal. `GetSnapshot` and `ListChanges` are paged by cursor. Each account's sequence is gap-free and strictly increasing under concurrency (tested).
- [ ] **F-4.3 Commit protocol** · deps: F-4.2, F-1.9
  - Atomic multi-op commits. Base-version conflicts are returned with the current state. Name uniqueness is enforced via `name_index`. Idempotency keys make retries safe. Exercised by concurrency tests with 50 parallel committers.
- [ ] **F-4.4 Upload/download coordination** · deps: F-4.2, F-2.6
  - `PrepareUpload` (missing chunks + tickets in one call), `ConfirmPack`, `GetDownloadTickets`. Chunk pins. Chunk refcounts are maintained transactionally on commit.
- [ ] **F-4.5 Change notifications** · deps: F-4.2
  - `WatchChanges` stream. Fan-out across ≥ 2 API instances via LISTEN/NOTIFY. p95 under 500 ms in the test environment.
- [ ] **F-4.6 Version history, trash & restore** · deps: F-4.3
  - Retention 30 days by default, configurable per tier. Restore of a version or a deleted folder tree works end to end.
- [ ] **F-4.7 GC, compaction & upload janitor** · deps: F-4.4
  - Refcount-zero chunks are reclaimed. Packs below 50% live are compacted without keys. 7-day delete grace period. A randomised GC-vs-upload race test shows no live chunk is ever lost.
- [ ] **F-4.8 Quota accounting** · deps: F-4.3, F-3.8
- [ ] **F-4.9 Scrub worker** · deps: F-4.4
  - A deliberately corrupted or deleted pack is detected and repaired from a replica, or alerted on if there is no replica.
- [ ] **F-4.10 Encrypted namespace export for DR** · deps: F-4.3
  - Namespace can be rebuilt from the export plus pack footers in a restore test.

## Phase 5 — Sync agent (`DataSynx.Sync`, `DataSynx.Transfer`, `DataSynx.Agent`)

- [ ] **F-5.1 Local state DB (three trees)** · deps: F-0.3
  - SQLite in WAL mode, migrations. Survives `kill -9` at any point without corruption (fault-injection test).
- [ ] **F-5.2 Agent session & secret storage** · deps: F-3.3, F-5.1
  - `ISecretStore` for macOS Keychain and Windows DPAPI/Credential Manager, tested on the matching CI runners. Login, token refresh, and unlock after reboot without the password.
- [ ] **F-5.3 Watchers, scanner, settle logic, file identity** · deps: F-5.1
  - FSEvents and ReadDirectoryChangesW implementations. Overflow triggers a rescan. A 1M-file tree is rescanned with no rehash when nothing changed. Files still being written are not uploaded half-written.
- [ ] **F-5.4 Planner** · deps: F-5.1
  - Every row of the three-tree table is covered. A model-based/property test of random operation sequences on two replicas always converges with no data loss.
- [ ] **F-5.5 Upload pipeline** · deps: F-1.7, F-1.8, F-4.4, F-5.4
  - Bounded channels and pack builder with idle flush. Memory stays under 300 MB during a 50 GB upload.
- [ ] **F-5.6 Download pipeline** · deps: F-5.5
  - Range coalescing, sparse temp file, full verification, atomic swap. Corrupted ciphertext is detected and re-fetched.
- [ ] **F-5.7 Transfer scheduler** · deps: F-5.5, F-5.6
  - AIMD adaptive concurrency, priority lanes, bandwidth caps, pause on metered network or battery.
  - Benchmark: at least 90% of available link throughput on a shaped 1 Gbps link. Small-file sync is unaffected by a concurrent 20 GB transfer.
- [ ] **F-5.8 Resume after crash / network loss** · deps: F-5.7
  - Kill the agent or drop the network mid-transfer. On recovery no more than one pack per worker is redone, and the result is byte-identical.
- [ ] **F-5.9 Conflicts & safety rails** · deps: F-5.4, F-5.6
  - Conflicted copies, local trash, mass-delete guard. Each is proven by an E2E scenario.
- [ ] **F-5.10 Cross-platform naming, ignore list, symlink policy** · deps: F-5.3
- [ ] **F-5.11 Selective sync** · deps: F-5.4
- [ ] **F-5.12 Local IPC API** · deps: F-5.1
  - gRPC over a Unix domain socket or named pipe. Only the same OS user can connect, plus token auth. Status, progress, control and settings endpoints.
- [ ] **F-5.13 Multi-device E2E suite** · deps: F-5.9
  - 2–3 agents against a real server and each storage emulator. Scenarios: concurrent edits, rename storms, deletes, offline edits, crash-kill, clock skew, and a 50 GB file (nightly). Latency test asserts the G4.4 targets.
  - **→ Milestone M1** once this passes against a deployed staging server and real cloud storage.

## Phase 6 — Desktop apps (`DataSynx.Desktop` + native)

- [ ] **F-6.1 Avalonia app shell, IPC client, design system** · deps: F-5.12
- [ ] **F-6.2 Onboarding** · deps: F-6.1
  - Sign-up, login and MFA. Recovery key shown and confirmed (re-enter 3 words). Folder choice. Initial selective sync.
- [ ] **F-6.3 Tray / menu-bar status & activity** · deps: F-6.1
- [ ] **F-6.4 Preferences** · deps: F-6.1
- [ ] **F-6.5 Problems, version history & trash UI** · deps: F-6.1, F-4.6
- [ ] **F-6.6 Security screens** · deps: F-6.1, F-3.5, F-3.6
- [ ] **F-6.7 macOS host integration** · deps: F-6.1
  - Login item, Keychain, arm64 and x64 builds, bundle ID `com.wckdrzr.datasynx`.
- [ ] **F-6.8 macOS Finder Sync extension** · deps: F-6.7
- [ ] **F-6.9 Windows host integration** · deps: F-6.1
- [ ] **F-6.10 Windows Explorer integration** · deps: F-6.9
- [ ] **F-6.11 Packaging & signing** 👤 · deps: F-6.7, F-6.9
  - Notarised DMG and signed Setup.exe, produced by a CI release workflow on tags. Needs the Apple Developer account and a Windows signing identity.
- [ ] **F-6.12 Auto-update (Velopack)** · deps: F-6.11
- [ ] **F-6.13 Opt-in crash reporting & telemetry** · deps: F-6.1
  - **→ Milestone M2**

## Phase 7 — On-demand files (post-v1.0)

- [ ] **F-7.1 macOS File Provider (replicated) extension** · deps: M2
- [ ] **F-7.2 Windows Cloud Files placeholders & hydration** · deps: M2
- [ ] **F-7.3 Pin/unpin & eviction policy** · deps: F-7.1, F-7.2

## Phase 8 — Production readiness & v1.0

- [ ] **F-8.1 Infrastructure as code (Azure UK South)** 👤 · deps: M1
  - Terraform for Postgres Flexible Server, Container Apps, Front Door/App Gateway, Key Vault, Communication Services, plus storage buckets in AWS, Azure and GCP. Needs Jon's Azure subscription (and AWS/GCP accounts for storage).
- [ ] **F-8.2 CD pipeline (staging → prod, migrations, rollback)** · deps: F-8.1
- [ ] **F-8.3 Dashboards, alerts, SLOs, synthetic canary** · deps: F-8.2
- [ ] **F-8.4 Security hardening** 👤 · deps: M1
  - "Server is blind" canary test passes. SAST and dependency scans are clean. Threat model re-reviewed. External crypto review and pen-test arranged by Jon, with findings fixed.
- [ ] **F-8.5 Load, soak & chaos testing** · deps: F-8.2
  - Many concurrent agents. A 1M-file account. API instance kills, DB failover, provider outage leading to failover.
- [ ] **F-8.6 Backup & DR drill** · deps: F-4.10, F-8.1
  - Point-in-time restore plus namespace export restore executed and documented.
- [ ] **F-8.7 User help, ops runbook, privacy notice** · deps: M2
  - The privacy notice states the metadata the server can see.
- [ ] **F-8.8 Beta → v1.0 release** 👤 · deps: Phases 0–6 and F-8.1–F-8.7
  - **→ Milestone M3**

---

## Backlog (not in v1 unless promoted)
E2EE shared folders · public share links (key in URL fragment) · web client · iOS/Android · Linux client · LAN sync · team/org admin · billing & payments · OPAQUE login · background re-encryption on key rotation · encrypted device names · HTTP/3 transfers.
