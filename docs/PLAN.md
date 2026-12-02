# DataSynx Build Plan

The master checklist. Work proceeds top to bottom, respecting `deps`. An item is ticked only when it meets the **Definition of Done** in [GUARDRAILS.md §G5](GUARDRAILS.md#g5-definition-of-done-for-ticking-any-plan-item).

**How to tick:** change `- [ ]` to `- [x]` and append `· ✅ YYYY-MM-DD · <commit sha>`.
**Markers:** 👤 = needs an action by Jon.

*Revised 2026-11-05 for Jon's answers: sharing and public links in v1, cloud-agnostic control plane, admin-configured storage, usage metering, work directly on `main`. Phases were renumbered (see SESSION-LOG, session 3).*

## Progress

| Phase | Items | Done |
|---|---|---|
| 0 · Foundations | 6 | 6 |
| 1 · Core formats & crypto | 10 | 10 |
| 2 · Storage & multi-cloud | 10 | 6 |
| 3 · Accounts, auth & admin | 10 | 10 |
| 4 · Namespace, journal & transfer coordination | 10 | 10 |
| 5 · Sync agent | 17 | 16 |
| 6 · Sharing & public links | 8 | 8 |
| 7 · Web (link viewer + admin console) | 5 | 5 |
| 8 · Desktop apps | 20 | 15 |
| 9 · Production readiness & v1.0 | 10 | 3 |
| 10 · On-demand files *(post-v1.0)* | 3 | 0 |
| **Total** | **109** (106 for v1.0) | **89** |

**Milestones**
- **M1 — Engine proven headless:** Phases 0–5. Two agents on two machines sync real folders through a deployed server and real cloud storage.
  - **Reached 2026-11-23** (D-52): two agents on one CI machine, with a deployed server and real S3, M1 run 45189376289. A two-machine run over the internet waits for a staging server ([runbook](runbooks/m1-run.md)).
- **M2 — Sharing works:** Phases 6–7. Users share with each other with permissions, and public links open in a browser.
  - **Reached 2026-11-24:** every Phase 6 and 7 item ticked on batch run 45380488718 (Linux, macOS, and the link viewer in Chromium, Firefox, WebKit and Edge). Agents on Linux and macOS share, edit, view and revoke; links open, decrypt and stream in all four browser engines; the admin console runs against the real API.
- **M3 — Installable apps:** Phase 8. Signed, auto-updating macOS and Windows apps.
- **M4 — v1.0:** Phase 9.
- **M5 — On-demand files:** Phase 10 (post-v1.0).

Parallelism: Phases 1 and 2 are independent once F-0.3 is done. Phase 3 can start once F-1.4/F-1.5 land. Phase 7's link viewer can start once Phase 1 formats are frozen.

---

## Phase 0 — Foundations

- [x] **F-0.1 Credential clean-up & secret scanning** · deps: — · ✅ 2026-11-05 · history rewrite + e3fb6b2 (CI run 42010508669 green)
  - Jon has confirmed rotation (Q18, 2026-11-05). History is purged of the leaked AWS key, Azure storage keys, SSH key, `chromedriver` and build output with `git filter-repo`, and force-pushed.
  - gitleaks runs as a pre-commit hook and a CI job. A planted test secret fails the build.
- [x] **F-0.2 Archive legacy & create clean `main`** · deps: F-0.1 · ✅ 2026-11-05 · 844216b (default branch switched to `main` by Jon)
  - Legacy code preserved on branch `legacy-2022` (tag pushes are blocked from Claude's environment, D-32). New `main` (fresh history) contains `/docs`, `CLAUDE.md`, `.gitignore`, `.editorconfig` and the secret-scanning set-up (the solution skeleton follows in F-0.3), and becomes the GitHub default branch. PR #1 is closed (D-30).
- [x] **F-0.3 Solution skeleton & architecture tests** · deps: F-0.1 (needs `main` to exist; not blocked by the default-branch switch) · ✅ 2026-11-05 · 0826d65 (CI run 42011882128: Linux, macOS, Windows green, 24/24 tests)
  - Every `src/` project in [overview §5](architecture/overview.md#5-repository-layout-target) exists and builds on .NET 10 (`DataSynx.slnx`). Test projects are created alongside their first real tests, and `native/` in Phase 8, so no empty placeholders.
  - `global.json`, `Directory.Build.props` (nullable, warnings-as-errors, analyzers, NuGet audit, lock files), `Directory.Packages.props`, `.editorconfig`.
  - Architecture tests encode G1.2, G1.3, G3.1, G3.2, G3.6 and G3.7. Each rule has a planted-violation test, and a planted breach in the real tree turns the suite red.
- [x] **F-0.4 CI pipeline** · deps: F-0.3 · ✅ 2026-11-05 · c8a211b (CI run 42011882128 green)
  - GitHub Actions on every push to `main`: Linux build + test. macOS/Windows build + test when client or OS-specific paths change, and nightly.
  - Coverage, NuGet vulnerability audit, gitleaks, nightly workflow skeleton. A red `main` is fixed before any new work (G7).
- [x] **F-0.5 Local dev environment** · deps: F-0.3 · ✅ 2026-11-05 · 6a6985c (Linux CI run 42012551886 + Jon's macOS quickstart)
  - `make up` (docker compose) brings up Postgres, SeaweedFS (S3), Azurite, fake-gcs-server and Mailpit, all health-checked, and `make smoke` proves each one works (CI job `dev-env`). Task-runner targets: `build`, `test`, `check`, `up`, `down`, `reset`, `smoke`. The quickstart works from a clean clone on macOS.
- [x] **F-0.6 Observability & configuration baseline** · deps: F-0.3 · ✅ 2026-11-05 · 20caf7c (CI run 42013403142 green on Linux, macOS, Windows; 43/43 tests)
  - `DataSynx.Hosting`: OpenTelemetry (OTLP, vendor-neutral) traces, metrics and logs in Api, Workers, Web and Agent. Options validated at start-up, so invalid config stops the process.
  - `tests/DataSynx.Testing` log-leak detector (canaries, secret-shaped values, emails), proven against planted leaks. The API is shown not to log secrets from config, auth headers or cookies.

## Phase 1 — Core formats & crypto (`DataSynx.Core`)

- [x] **F-1.1 FastCDC content-defined chunker** · deps: F-0.3 · ✅ 2026-11-05 · f81e549 (CI run 42018931115 green on Linux, macOS, Windows)
  - Streaming with bounded memory. Boundaries deterministic, with golden vectors from an independent reference implementation. Benchmark recorded. Parameters finalised, documented and versioned.
  - Edit locality, measured on bytes re-uploaded (criterion revised 2026-11-05: "at most 2 chunks" isn't a FastCDC property, see [study](benchmarks/F-1.1-chunker.md)): for 1-byte inserts/deletes, median ≤ 1 chunk changed, p90 ≤ 2, and mean re-upload ≤ 1.5 × average chunk.
- [x] **F-1.2 BLAKE3 hashing (keyed + incremental)** · deps: F-0.3 · ✅ 2026-11-05 · c44cf45 + cb4b37b (CI run 42019469934 green on Linux, macOS, Windows)
  - Official test vectors pass on all three OSes. Benchmark recorded.
- [x] **F-1.3 zstd compression with incompressibility detection** · deps: F-0.3 · ✅ 2026-11-05 · 4919e55 (+ test fix eb4a3d3; CI run 42020752817 green on Linux, macOS, Windows)
  - Round-trip property tests. "Keep only if it saves at least 5%" rule holds. Heuristic validated on jpg/mp4/zip/text.
- [x] **F-1.4 Crypto module** · deps: F-0.3 · ✅ 2026-11-05 · 83d485f + docs 0772d43 (CI run 42023155684 green on Linux, macOS, Windows)
  - Misuse-resistant API over AES-256-GCM, HKDF-SHA256, Argon2id, X25519, Ed25519 and a CSPRNG, plus `SecretBytes`. NIST GCM, RFC 5869/7748/8032 and Wycheproof (AES-GCM, HKDF, X25519, Ed25519) vectors pass on Linux, macOS and Windows. Argon2id uses known-answer vectors from the reference implementation instead of RFC 9106's vector, which needs parallelism 4 and secret/AD inputs that libsodium doesn't support (D-34, criterion revised 2026-11-05). Banned-API analyzer active.
- [x] **F-1.5 Account keys & node key tree** · deps: F-1.4 · ✅ 2026-11-06 · 7eba5e5 (+ test fix a017a54; CI run 42200283098 green on Linux, macOS, Windows)
  - AMK, recovery key (24 words), identity keys, device keys, root key, per-node folder/file keys. Wrap, unwrap, and re-wrap on move.
  - Every row of [encryption.md §5](architecture/encryption.md#5-account-lifecycle) is tested. A wrong password or recovery key fails cleanly. Golden vectors.
- [x] **F-1.6 Chunk envelope v1** · deps: F-1.2, F-1.3, F-1.4 · ✅ 2026-11-06 · d10f846 (CI run 42203055183 green on Linux, macOS, Windows)
  - Seal and open. Swapping the chunk ID or any header byte fails authentication. Golden vectors.
- [x] **F-1.7 Pack format v1** · deps: F-1.6 · ✅ 2026-11-06 · 2e51fa4 (CI run 42203433098 green on Linux, macOS, Windows)
  - The reader works from range reads alone. Corrupt or truncated footers detected. Golden vectors.
- [x] **F-1.8 File manifest v1 (with paging)** · deps: F-1.6 · ✅ 2026-11-06 · 7c24f2c (CI run 42204446588 green on Linux, macOS, Windows)
  - A 1,000,000-chunk manifest round-trips with bounded memory.
- [x] **F-1.9 Encrypted names, name index, version MAC & author signature** · deps: F-1.5 · ✅ 2026-11-06 · a82daf1 + fix caf4214 (CI run 42206570519 green on Linux, macOS, Windows)
  - NFC/NFD and case-folding tests (Turkish ı/İ, ß, emoji). AAD stops a name moving to another node. Forged MAC or signature rejected.
- [x] **F-1.10 Share-grant sealing & link-key derivation** · deps: F-1.5 · ✅ 2026-11-06 · ebac0bf (CI run 42207092902 green on Linux, macOS, Windows)
  - Sealed grants open only with the recipient's key. A tampered grant or wrong recipient fails. Link derivation with and without password. Golden vectors.

## Phase 2 — Storage & multi-cloud (`DataSynx.Storage.*`)

- [x] **F-2.1 `IBlobStore`, `TransferTicket`, ticket executor, conformance suite** · deps: F-0.3 · ✅ 2026-11-06 · d051c81 (CI run 42225325802 green on Linux, macOS, Windows)
  - Contract per [storage doc §2.1](architecture/storage-and-multicloud.md#21-the-contract). The conformance suite covers expiry, checksum rejection, ranges, missing objects, list paging, idempotent delete and large objects.
- [x] **F-2.2 File-system provider (+ server-proxied ticket endpoint)** · deps: F-2.1 · ✅ 2026-11-06 · 9c9de51 + Windows fix e30a5a1 (CI run 42279641198 green on Linux, macOS, Windows)
  - 100% conformance.
- [x] **F-2.3 S3 provider (AWS + S3-compatible, incl. on-prem stores)** · deps: F-2.1
  - 100% conformance against SeaweedFS in CI (D-33). Nightly against a real AWS bucket 👤.
  - *Status 2026-11-06:* code complete, with SeaweedFS conformance green in CI. The real-AWS nightly job is wired (OIDC, dormant) and waits on **A10**; ticked once it runs green.
  - *Done 2026-11-21:* the real-AWS job ran green (CI run 44899745743): signed in by GitHub OIDC as `datasynx-ci-s3-conformance`, real S3 in `eu-north-1`, 18/18 tests passed (12 conformance + 6 S3-specific), none skipped.
- [ ] **F-2.4 Azure Blob provider** · deps: F-2.1
  - 100% conformance against Azurite in CI. Nightly against real Azure 👤.
  - *Status 2026-11-06:* code complete, with Azurite conformance green in CI. The real-Azure nightly job is wired (dormant) and waits on **A11**; ticked once it runs green.
- [x] **F-2.5 Google Cloud Storage provider** · deps: F-2.1
  - Conformance against fake-gcs-server in CI, with the emulator's two gaps declared (it ignores signed-URL expiry and `Content-MD5`; D-36). Ticket signatures, including the bound `Content-MD5`, are proven offline by an independent V4 verifier checked against Google's vectors. **100% (no gaps) against real GCS nightly** 👤, which is the tick gate.
  - *Status 2026-11-06:* code complete; emulator run green in CI. The real-GCS nightly job is wired (dormant) and waits on **A12**.
  - *Done 2026-12-01:* the real-GCS job ran green (CI run 46629973405, job `gcs-real`): real GCS bucket, signed by the dedicated service account, 46/46 tests passed (the 12 conformance checks with signed-URL expiry and `Content-MD5` enforced, plus the GCS-specific tests), none skipped.
- [x] **F-2.6 Server secret & master-key provider (cloud-agnostic)** · deps: F-0.6 · ✅ 2026-11-07 · 2054d02 (CI run 42352939392 green on Linux, macOS, Windows)
  - `IServerKeyProvider` with file/env/Kubernetes-secret implementations (the portable default). External KMS adapters are F-2.10.
  - Envelope encryption for store credentials, auth pepper and token-signing keys. Key rotation tested.
- [x] **F-2.7 Admin-managed store registry & storage profiles** · deps: F-2.2, F-2.6, F-3.10
  - Admins add, edit and disable stores (provider, endpoint, bucket, region, credentials) at runtime. Credentials are encrypted at rest (F-2.6). A connectivity and permission probe runs on save. Changes hot-reload without restart.
  - Profiles map stores to tiers or accounts, with a default profile.
  - The admin API calls for stores and profiles (`AdminService`, operator+, audited like every admin call) arrive here, moved from F-3.10 because the registry doesn't exist before this item.
  - Switching an account's profile to another provider changes **no** client or API code (proven by running the E2E suite against each provider).
  - *Status (Session 26):* built and tested: stores in the database with strict per-provider settings and envelope-encrypted credentials; a probe (write, head, read, list, tickets, delete) before every save, with S3 checksum discovery; hot reload in every instance via `NOTIFY` plus a 60 s fallback, rebuilding only changed stores; disable (never delete); storage profiles with account → tier → default resolution; the ten admin calls, audited (D-46, runbook `stores-and-profiles.md`). The provider-independence criterion is proven one layer down: the full conformance suite runs against stores created through the admin path and resolved for a real account by profile, on SeaweedFS, Azurite, fake-gcs-server and the file system, through the same `IBlobStore` the API uses. The client E2E run against each provider moves to **F-4.4** and Phase 5, which build the upload path it needs.
- [ ] **F-2.8 Store provisioning guides & reference modules** · deps: F-2.3, F-2.4, F-2.5
  - Documented least-privilege set-up for S3, Azure, GCS and self-hosted S3-compatible stores (SeaweedFS reference; private, SSE, abort-incomplete-multipart lifecycle, access logging), plus optional Terraform modules.
- [ ] **F-2.9 Workload-identity auth for stores** · deps: F-2.3, F-2.4, F-2.5
  - Stores can authenticate without long-lived keys where the host supports it: Azure via Entra ID (managed identity / workload identity) with **user-delegation SAS** tickets; GCS via service-account impersonation / Workload Identity; AWS via the default credential chain (IAM role / IRSA), already supported by `S3BlobStore` but not yet proven against real AWS.
  - Proven against each real cloud in the nightly jobs (👤 identity setup), and the nightly jobs switch to identity-based auth.
  - *Note 2026-11-21:* the AWS nightly already runs keyless: `S3BlobStore`'s default credential chain picked up the OIDC role's short-lived credentials (run 44899745743). Instance-profile / IRSA hosting is still unproven, and Azure and GCS are still to do.
- [ ] **F-2.10 External key-provider adapters** · deps: F-2.6
  - Optional `IServerKeyProvider` adapters: HashiCorp Vault / OpenBao Transit, Azure Key Vault, AWS KMS, GCP KMS. The master key never leaves the KMS; it only wraps and unwraps data keys.
  - Each is proven against an emulator in CI where one exists (Vault dev server, a KMS emulator for AWS, Lowkey Vault for Azure) and against the real service nightly (👤). Migrating from the local keyring to an adapter (re-wrap every secret) is tested.
  - *Status (Session 49):* built, not ticked (D-70). The adapters, a `Previous` provider for moves, a start-up check, and the Workers' re-wrap step (every envelope column and every export header; migration 0027). The one conformance suite passes against OpenBao, local-kms, Lowkey Vault and a Cloud KMS stand-in on every check, and against HashiCorp Vault 2.2.2; moving to another provider and keyring rotation are tested end to end on a real database and store. Mutation-checked: 11 of 11. **Waits on** the real Azure Key Vault run (action A18).
  - *AWS KMS proven 2026-12-02:* the real run (CI run 46897357874, job `kms-aws`, A10's OIDC role) passed the 9 conformance tests; the 2 AWS-specific tests that create and disable keys are emulator-only by design.
  - *Cloud KMS proven 2026-12-01:* the real run (CI run 46629973405, job `kms-gcp`, signed in by Workload Identity Federation from `main`, no key file) passed 24/24, none skipped.

## Phase 3 — Accounts, auth & admin (`DataSynx.Api`)

- [x] **F-3.1 Postgres schema, migrations & test harness** · deps: F-0.5 · ✅ 2026-11-07 · 669c42c (CI run 42364628738 green on Linux, macOS, Windows; DB tests on postgres:18.6)
  - Versioned SQL migrations (D-37) with a runner that is advisory-locked (safe with many instances), transactional, checksummed (edits refused), gap-detecting and tolerant of a newer database for rolling deploys. Destructive changes must be explicit `dsx:contract` steps.
  - Initial schema for accounts, identity keys, devices, sessions, MFA and the audit log, with key/verifier lengths and KDF bounds enforced by the database. Schema-snapshot diff on every change.
  - Fresh-database-per-test harness on real Postgres, required in CI. The host refuses to start on an old schema unless set to migrate.
- [x] **F-3.2 Registration & email verification** · deps: F-3.1, F-1.5
  - Keys are created on the client; the server stores only the verifier, wrapped keys and public keys. Email goes through `IEmailSender` over **SMTP** (any provider; Mailpit in dev). Uploads are blocked until the email is verified. Open sign-up sits behind a feature flag.
  - *Status (Session 17):* built and tested end to end (real gRPC, PostgreSQL, SMTP). The upload gate (`Registration.MayUploadAsync`) is built and tested here; the test that a real upload call is refused before verification moves to **F-4.4**, the first item with an upload call. Outbox: D-38.
- [x] **F-3.3 Login, tokens, device registration** · deps: F-3.2
  - PreLogin resists enumeration. Split-key login. Rotating refresh tokens with reuse detection. Device-bound tokens. Token-signing keys come from F-2.6.
  - *Status (Session 18):* built and tested end to end (gRPC, PostgreSQL). Decision D-39 (Ed25519 JWTs, device-signed refresh). Login rate limits and lockout stay with F-3.7.
- [x] **F-3.4 MFA (TOTP + backup codes)** · deps: F-3.3
  - *Status (Session 19):* built and tested end to end. Decision D-40. Login returns a challenge when MFA is on; keys and devices only after the second factor; replay-protected codes; keyed-hash backup codes; disable/regenerate need password + code. WebAuthn noted as a follow-up.
- [x] **F-3.5 Change password & recovery-key reset** · deps: F-3.3
  - All earlier data and received shares stay decryptable afterwards (tested).
  - Decide and test what happens to two-factor on a recovery-key reset when the phone and backup codes are lost (D-40).
  - *Status (Session 20):* built and tested end to end, including data and a received share opened from a fresh install after each change. D-41: recovery is signed by the identity key and always replaces the recovery key; with two-factor on it needs a code, or an emailed code that also turns two-factor off.
- [x] **F-3.6 Device management & approval** · deps: F-3.3
  - List, rename and revoke devices (revocation ends sessions at once). Approve a new device from a signed-in one without the password; a comparison phrase guards against a server swapping keys (D-42). Unknown addresses can't be told apart.
  - *Status (Session 21):* built and tested end to end, including a new device that, once approved, opens data and a share made before.
- [x] **F-3.7 Abuse controls & audit log** · deps: F-3.3
  - Rate limits per network address and per email on every unauthenticated account call, shared across instances. Exponential login lockout per address, counting second-factor failures, alike for unknown addresses. Nothing identifying stored by either. Trusted-proxy handling. A security log with network prefixes that users can page through (D-43).
  - *Status (Session 23):* built and tested; mutation-checked (15/15).
- [x] **F-3.8 Tiers, quotas & usage metering** · deps: F-3.1
  - Daily per-account snapshots of stored bytes (logical and physical after dedup), plus upload/download bytes and link-download bytes. Retained 24 months and exportable (CSV/JSON) for future billing (D-31).
  - *Status (Session 24):* built and tested: tiers (quota, basis, file-size limit, version retention), account overrides, quota check with row locking, transfer recording, daily snapshots in Workers (catch-up, 24-month purge), CSV/JSON export (`export-usage` command; admin API in F-3.10), `QuotaService.GetUsage` (D-44). Keeping the live counters exact is F-4.8; recording transfers is wired in by F-4.4 and F-6.
- [x] **F-3.9 Account deletion** · deps: F-4.7, F-6.6 · ✅ 2026-11-28 · dc3b53b, f8e4968 · local CI (Jon: no GitHub run)
  - 7-day window, then shares revoked, metadata purged and blobs GC'd (verified empty).
  - *Status (Session 48):* ticked 2026-11-28 on the local checks (D-69; Jon approved the mockup, https://claude.ai/artifact/Jns2pKW7KXUc52mXYDjEPp).
    - **Server:** `DeleteAccount` (password and code again) signs every device out and pauses the account's shares and links. Signing in within 7 days returns the date and a single-use keep token (`KeepAccount`); support can cancel at the user's request. The Workers' pass sends the day-6 reminder, then on day 7 ends the shares as a revoke does, queues every stored object, deletes the rows, sends recipients' mounts to their trash, and checks nothing is left in the database, the deletion queue or any store before the last email. HTML emails with the icon embedded.
    - **Agent and apps:** `DeleteAccount` and `KeepAccount` through the agent; paused shares stop syncing and keep their files. Mac and Avalonia: Settings › Account › Delete Account… (what happens, a box to tick, then the password and code), Keep My Account / Continue Deleting at sign-in, the deletion date on the welcome screen, paused shares under Shared with me. Admin console: the date in the user list and page, and Cancel deletion with a reason.
    - **Tests:** API end to end against PostgreSQL and a real file store (asking, signing out, pausing, keeping, admin cancel, the purge with its check, a stray object holding the check back); the real agent (delete, sign in, leave or keep; a recipient's agent pausing and resuming a share); Swift model tests; Avalonia view tests; the admin console in a browser. Mutation-checked: 8 of 9 server guards caught; the 9th (a link's owner leaving) is also caught by the check on its maker.
- [x] **F-3.10 Admin accounts, roles & admin API** · deps: F-3.3
  - System admins are separate from end users, with mandatory MFA. Roles: `owner`, `operator`, `support`.
  - Covers stores and profiles, tiers and quotas, users (search, suspend, quota override, usage), feature flags, link takedown, usage export. Every admin action is audited.
  - *Status (Session 25):* built and tested: separate admin principals (password + mandatory TOTP, one-time setup tokens, `create-admin` command for the first owner), sessions with idle and absolute limits, roles, optional network restriction, user search/details/usage/suspend/quota/tier, tiers, feature flags (open sign-up), usage export, admin management with a last-owner guard, and an audit trail of every call including denials (D-45). Stores and profiles move to **F-2.7** and link takedown to **F-6.7**, where those things are built.
  - **Admins can never see content or names**: proven by test.

## Phase 4 — Namespace, journal & transfer coordination

- [x] **F-4.1 Protocol v1 contracts** · deps: F-0.3
  - `.proto` files for every service in [server doc §1](architecture/server-and-ops.md#1-api-surface-datasynxprotocol-v1-grpc). Versioning policy. Breaking-change check in CI.
  - *Status (Session 27):* contracts for every service in §1: `NamespaceService` and `TransferService` (new packages `datasynx.namespace.v1`, `datasynx.transfer.v1`) and `KeyDirectoryService`, `SharingService` and `LinkService` (`datasynx.sharing.v1`), plus `AccountService.DeleteAccount` and `AdminService.TakedownLink`. Versioning policy in server-and-ops.md §1 and D-47. The check: a lock of every wire fact, compared on every test run (breaking changes rejected, additive ones need the lock regenerated) and against the previous push in CI; style rules and the doc table are tested too. Unbuilt services answer `UNIMPLEMENTED`.
- [x] **F-4.2 Namespace model & change feed** · deps: F-3.1, F-4.1
  - Nodes with wrapped node keys, versions, journal. Paged `GetSnapshot`/`ListChanges`. Per-account sequence gap-free under concurrency.
  - *Status (Session 28):* built and tested: migration 0011 (journal heads, nodes, versions, journal; a root and head for every account, new and existing), gap-free in-order positions (`NamespaceJournal`), state-based change feed and paged snapshots (`NamespaceReader`), and `NamespaceService.GetSnapshot` / `ListChanges` with opaque cursors and `reset_required`. Inline small-file tickets in `ListChanges` come with F-4.4, and calls through a share with F-6.3.
- [x] **F-4.3 Commit protocol** · deps: F-4.2, F-1.9
  - Atomic multi-op, base-version conflicts, name uniqueness, idempotency keys, moves with key re-wrap. 50-way concurrency test.
  - *Status (Session 29):* built and tested: `NamespaceCommitter` and `NamespaceService.Commit` with every operation except mounts (F-6.3), conflicts in the reply, per-account serialisation, version signature and manifest-hash checks, restores and copies via existing chunk sets (`version_chunks`), idempotency keys, and 50-way races (same name, same base, same retry). New content through upload sessions is wired in by F-4.4; quotas at commit by F-4.8.
- [x] **F-4.4 Upload/download coordination** · deps: F-4.2, F-2.7
  - `PrepareUpload` (missing chunks + tickets in one call), `ConfirmPack`, `GetDownloadTickets`, chunk pins, transactional refcounts. `PrepareUpload` refuses accounts whose email isn't verified (`Registration.MayUploadAsync`, F-3.2), proven by a test.
  - From F-4.3: `Commit` accepts versions whose chunks came through an upload session (`upload_id`): the session must hold every declared chunk and manifest page and match the declared count and digest; its chunk set becomes the version's (`version_chunks`).
  - From F-4.2: `ListChanges` returns download tickets for small files when asked (`include_small_file_tickets`), and `NamespaceService.GetManifest` serves roots too large to send inline.
  - From F-2.7: tickets come from the account's write store (`StoreRegistry.ResolveWriteStoreAsync`), each pack records its store in `pack_locations`, and reads use the recorded store. The upload/download path is proven against each provider (SeaweedFS, Azurite, fake-gcs-server, file system) by switching the account's profile, with no code change.
  - *Status (Session 30):* built and tested: migration 0013 (packs, pack locations, chunks with refcounts and pins, upload sessions and their declared chunks, manifest pages); `TransferService` (sessions, missing chunks and pack tickets in one call, packs checked against the store before they're trusted, coalesced ranged download tickets, manifest pages); commits from upload sessions with transactional refcounts and `stored_bytes`; `GetManifest`; small-file tickets in `ListChanges`; upload and download metering. The F-2.7 criterion is now proven at this level: the same calls work on the file system, SeaweedFS, Azurite and fake-gcs-server by switching only the account's profile. The agent-side E2E arrives with Phase 5.
- [x] **F-4.5 Change notifications** · deps: F-4.2
  - `WatchChanges` stream. Fan-out across ≥ 2 API instances via Postgres LISTEN/NOTIFY. p95 < 500 ms.
  - *Status (Session 31):* built and tested: a notify trigger on journal heads (migration 0014), one listening connection per instance (`ChangeNotifier`, reconnecting and re-signalling), coalesced per-stream signals, an immediate signal for cursors behind the head, and stream bounds (token expiry, 30 minutes, 64 per account per instance). Measured across two instances: p95 under 500 ms over 40 commits. Signals through shares (`access_lost`) come with F-6.3/F-6.6.
- [x] **F-4.6 Version history, trash & restore** · deps: F-4.3
  - 30-day default retention, configurable per tier.
  - *Status (Session 32):* built and tested: `GetVersions`, `ListTrash` and `PurgeFromTrash`; purged nodes kept as tombstones (migration 0015); restore through `Commit`; and the Workers' retention sweep, which removes expired versions and trash past the tier's retention and is safe on several instances.
- [x] **F-4.7 GC, compaction & upload janitor** · deps: F-4.4
  - Workers use the store registry (F-2.7) and listen for its changes like the API.
  - The janitor also removes idempotency keys older than 7 days (`commit_requests`, F-4.3).
  - From F-4.6: manifest pages whose version was deleted (purge or retention) are collected with their objects.
  - Randomised GC-vs-upload race test: no live chunk is ever lost.
  - *Status (Session 33):* built and tested: `DataSynx.Maintenance` (chunk GC, pack retirement and grace-period deletion, compaction, the upload janitor, manifest-page collection and a retried object-deletion queue, migration 0016), run by the Workers with the store registry; commits made safe against concurrent GC; and the randomised race test.
- [x] **F-4.8 Quota accounting** · deps: F-4.3, F-3.8
  - From F-4.3: `Commit` refuses versions over the tier's largest-file limit and commits that would take the owner over quota (`QUOTA_EXCEEDED`).
  - From F-4.6: purges and the retention sweep lower the usage counters by what they remove.
  - *Status (Session 34):* built and tested: live usage counters (migration 0017) charged by commits and released by purges and retention; largest-file and quota limits at commit (`QUOTA_EXCEEDED`) and at ticket time (`RESOURCE_EXHAUSTED`); a daily reconcile in the Workers; counters checked exact after the GC race.
- [x] **F-4.9 Scrub worker** · deps: F-4.4
  - *Status (Session 35):* built and tested: `PackScrubber` in each maintenance pass (existence, size and index every visit; full SHA-256/MD5 every 30 days), findings recorded once and resolved by a clean check (migration 0018), error log and metric per problem, unreachable stores skipped.
- [x] **F-4.10 Encrypted namespace export for DR** · deps: F-4.3
  - *Status (Session 36):* built and tested: `NamespaceExporter` (consistent snapshot, DSXE v1 framed AES-256-GCM under a keyring-wrapped key), daily exports of changed accounts to an export store with retention (migration 0019), `restore-namespace` in the Workers, exact round trips into the same and a fresh database, and every tampering case refused. Runbook: disaster-recovery.md.

## Phase 5 — Sync agent (`DataSynx.Sync`, `DataSynx.Transfer`, `DataSynx.Agent`)

- [x] **F-5.1 Local state DB (three trees)** · deps: F-0.3
  - SQLite WAL. Survives `kill -9` at any point (fault-injection test).
  - *Status (Session 37):* built and proven on Linux: `SyncStateDb` (Remote, Local and Synced trees plus the cursor; WAL with full syncs; explicit transactions; integrity check, schema version and account binding on open; one agent per database via a lock file). The fault-injection test kills a writer 25 times at random points and finds every committed transaction and nothing partial. Proven on macOS and Windows in CI run 45046682429 (Session 39). Windows needed a short retry of a transient I/O error during WAL recovery right after a crash.
- [x] **F-5.2 Agent session & secret storage** · deps: F-3.3, F-5.1
  - macOS Keychain and Windows DPAPI implementations tested on matching runners.
  - *Status (Session 38):* built; proven on Linux where it can be:
    - `ISecretStore` with a macOS Keychain store (Security.framework, after-first-unlock and this-device-only) and a Windows DPAPI store (`Core.Crypto.WindowsDataProtection`; each blob bound to its account and name);
    - `SessionStore`, which keeps the non-secret sign-in in `session.json` and the account master key, device keys and refresh token only in the OS store; it unlocks after a restart without the password, and an incomplete or damaged sign-in counts as signed out.
    - The Keychain and DPAPI tests run only on their own platforms.
    - Session 39: the Keychain test passed on macOS and the DPAPI test on Windows in CI run 45046682429.
- [x] **F-5.3 Watchers, scanner, settle logic, file identity** · deps: F-5.1
  - *Status (Session 39):* built and proven on Linux:
    - `FileIdentity` (device and inode via `lstat`; volume serial and 128-bit file ID via `FILE_ID_INFO`; links identified as themselves);
    - `LocalScanner` (full and subtree scans; changed `(size, mtime, fileId)` or kind clears the content hash; removals take their subtree; links unsupported; ignore list; NFC names with NFD on-disk spellings resolved; `ScanDirty` covers each dirty subtree once, from its nearest known ancestor);
    - `FileSettler` (300 ms stability window, extended while growing; share-deny-write; BLAKE3; re-stat after reading; settled, gone, busy, unstable and inaccessible outcomes; a hash is recorded only if the entry is still the same file);
    - `LocalWatcher` (FileSystemWatcher hints, deduplicated, both ends of a rename, ignored names skipped, lost events ask for a full scan).
    - Proven on Linux, macOS and Windows in CI run 45058851152 (Session 39).
- [x] **F-5.4 Planner** · deps: F-5.1
  - A model-based test of random operation sequences on two replicas always converges, with no data loss.
  - *Status (Session 39):* built and proven on Linux:
    - `SyncPlanner` (per-node three-way merge of placement and content; conflicted copies; delete against edit keeps the edit; folders survive if anything inside must; cycle and case-insensitive collision handling; local operations carry what they expect to find; one commit with at most one operation per node);
    - `MergeBase` (links, agreements, and per-node reconcile after each operation).
    - The model test runs random user operations on two real sync roots, interleaved with sync rounds and with users acting mid-round, against an in-memory server with the real commit rules. Both roots always end up matching the server, and no content a user didn't delete or overwrite having seen it is lost: 12 seeds per run, 400 seeds once.
    - Proven on Linux, macOS and Windows in CI run 45058851152 (Session 39).
- [x] **F-5.5 Upload pipeline** · deps: F-1.7, F-1.8, F-4.4, F-5.4
  - Memory under 300 MB during a 50 GB upload.
  - *Status (Session 39):* built and proven on Linux:
    - `UploadPipeline` (read, FastCDC, BLAKE3 → "which are missing?" per batch → zstd when it pays → AES-GCM envelopes → packs → ticket PUTs → `ConfirmPack`; paged manifests; bounded channels and fixed buffers; the root failure surfaced; packs within the store's limit);
    - `UploadedVersion.ToNewVersion` (sealed with the version MAC and the author's signature);
    - `GrpcTransferApi`;
    - the chunk-set digest shared with the server (`Core.Formats.ChunkSet`).
    - Tests:
      - round trips read back and decrypted;
      - dedup (same content sends nothing; a one-byte edit sends one or two chunks; repeats within a file go once);
      - an empty file and a paged manifest;
      - an end-to-end test against the real API and a file-system store (commit accepted, content decrypted back, an identical second version uploads nothing);
      - memory under 300 MB uploading 2 GiB in CI, and 8 GiB and 50 GiB by hand (`DSX_UPLOAD_MEMORY_GB`).
    - Proven on Linux, macOS and Windows in CI run 45058851152 (Session 39).
- [x] **F-5.6 Download pipeline** · deps: F-5.5
  - *Status (Session 39):* built and proven on Linux:
    - `DownloadPipeline` (manifest and pages, batched range tickets, parallel ranged GETs streamed through per-worker buffers, envelope authentication, decompression, chunk-ID check, positional writes into a sparse temporary file with repeats fetched once, then the whole-file BLAKE3 against the manifest; nothing is left behind on failure; `ReplaceAtomically` swaps it in);
    - `GrpcDownloadApi`.
    - Tests:
      - round trips, repeats, chunks shared with another version's packs (gaps skipped), paged and empty files;
      - each verification layer on its own (tampering, a correctly sealed envelope over the wrong content, a manifest sealed over the wrong hash, a chunk missing from the tickets, another file's keys);
      - the atomic swap;
      - the end-to-end test now downloads through the real API too.
    - Proven on Linux, macOS and Windows in CI run 45067303047 (Session 39).
- [x] **F-5.7 Transfer scheduler** · deps: F-5.5, F-5.6
  - At least 90% of available link throughput on a shaped 1 Gbps link. Small-file sync unaffected by a concurrent 20 GB transfer.
  - *Status (Session 39):* built and proven on Linux:
    - `TransferScheduler` (AIMD bulk concurrency 4–16 with a 5% step rule, halving on congestion via the executor's `OnCongestion`, interactive slots bulk can't take, borrowing, interactive-first dispatch, pause and resume);
    - `BandwidthLimiter` and `ThrottledStream` (caps);
    - both pipelines take one slot per transfer.
    - On a simulated shaped link (shared capacity, 20 ms RTT, a per-connection cap of an eighth of the link): uploads reach at least 90% of the link, and small-file p95 stays within 100 ms of the idle link while a saturating bulk transfer runs.
    - The link is scaled from 1 Gbps (64 MiB/s, 8 connections needed) and the bulk transfer is unbounded in the test, so the runs take seconds. A run on a real shaped 1 Gbps line belongs in the F-5.13 suite.
    - Proven on Linux, macOS and Windows in CI run 45067303047 (Session 39).
- [x] **F-5.8 Resume after crash / network loss** · deps: F-5.7
  - *Status (Session 39):* built and proven on Linux:
    - **Uploads:** an interrupted upload run again sends only what the server is still missing (the server is the source of truth), redoing at most the packs that were in flight; expired pack tickets are renewed.
    - **Downloads:** a progress record next to the temporary file lists chunks whose data is already flushed to disk, so a download called again with the same file fetches only the rest. A record from another version or size means starting afresh. Expired range tickets are renewed. A verification failure discards file and record; any other failure keeps both for the resume.
    - Tests: interrupted uploads and downloads with bounded rework, a stale or wrong record, expired tickets, and a fault-injection loop of repeated outages at random points.
    - Proven on Linux, macOS and Windows in CI run 45073035496 (Session 39).
- [x] **F-5.9 Conflicts & safety rails** · deps: F-5.4, F-5.6
  - *Status (Session 39):* built and proven on Linux:
    - **Conflicts:** content and name clashes are reported in each plan (`SyncPlan.Conflicts`) and recorded once in the state database's conflict log (schema v2) when their local move is done, for the UI (seen, dismissed).
    - **`LocalTrash`:** sync-caused removals go to `.dsx-trash` in the sync root (same volume, never synced), kept 7 days, with restore that never overwrites.
    - **`MassDeleteGuard`:** a plan whose remote deletes take more than 1,000 files, or more than 25% of the namespace from 50 files up, needs the user's confirmation.
    - **Missing root:** a missing sync folder stops the scan (`SyncRootMissingException`) instead of reading as "everything deleted".
    - The download path's verify-then-swap is F-5.6. The model test now trashes through `LocalTrash` and records conflicts.
    - Proven on Linux, macOS and Windows in CI run 45073035496 (Session 39).
- [x] **F-5.10 Cross-platform naming, ignore list, symlink policy** · deps: F-5.3
  - *Status (Session 39):* built and proven on Linux:
    - **`NameRules`:** what each platform can hold. On Windows: no `<>:"/\|?*` or control characters, no trailing dot or space, no `CON`, `PRN`, `AUX`, `NUL`, `COM1`–`9` or `LPT1`–`9`, whatever the extension.
    - **Planner:** nodes this device can't hold are left alone on both sides with everything inside them (never materialised, never deleted or renamed remotely for not being here), and listed in `SyncPlan.Unmaterializable` for the UI.
    - **Long paths:** paths past 260 characters work, and `FileIdentity`'s direct Win32 call now adds the `\\?\` prefix.
    - NFC names (with NFD spellings on disk), the extendable ignore list and symlinks as unsupported were built and tested in F-5.3.
    - Proven on Linux, macOS and Windows in CI run 45073035496 (Session 39).
- [x] **F-5.11 Selective sync** · deps: F-5.4
  - *Status (Session 39):* built and proven on Linux:
    - Folders excluded per device are kept in the state database (schema v3) and carried in snapshots.
    - The planner never materialises excluded nodes, never deletes them remotely for being absent here, and ignores what happens to them remotely.
    - Excluding a folder that's here removes it to the local trash, but only what's clean: unsynced changes inside go up first and are removed once clean.
    - The merge base forgets removed nodes, so including a folder again is a plain download.
    - A new local item with an excluded folder's name is renamed (a name conflict).
    - Proven on Linux, macOS and Windows in CI run 45073035496 (Session 39).
- [x] **F-5.12 Local IPC API** · deps: F-5.1
  - *Status (Session 39):* built and proven on Linux:
    - **`datasynx.agent.v1.AgentService`:** status (and a live stream), pause and resume, conflicts (list, seen, dismiss), "can't sync" items, selective sync, the local trash, the mass-delete decision, bandwidth caps.
    - **Served by the agent** (`DataSynx.Agent.Ipc`): Kestrel gRPC on a Unix domain socket (folder 0700, socket 0600) or a named pipe (an ACL that allows only the user's SID and denies network logons; the client checks the pipe belongs to the current user).
    - **Token:** every call must carry the per-boot token in `x-dsx-agent-token`, made at start, kept in the user's secret store, and compared in constant time.
    - **`AgentControl`** holds what the API shows, which the sync engine publishes to; `IpcEndpoint.Connect` is the UI's client.
    - Proven on Linux, macOS and Windows in CI run 45083020256 (Session 39).
- [x] **F-5.13 Multi-device E2E suite** · deps: F-5.9
  - Concurrent edits, rename storms, deletes, offline, crash-kill, clock skew, 50 GB nightly, latency targets (G4.4).
  - **→ M1** once this passes against a deployed staging server and real cloud storage.
  - *Status (Session 39):* the engine and the suite are built and pass on Linux (not ticked):
    - **`SyncEngine`** (`DataSynx.Agent.Engine`): rounds of scan and settle, fetch, plan, local operations, commit. It's woken by the watcher, the server stream or the local API, with no polling. Rounds woken by the watcher scan only dirty paths, with a full scan at start, after lost events and every 6 hours. It reports status, "can't sync" items and the mass-delete question through `AgentControl`, and sweeps unused temporary downloads.
    - **`RemoteFetcher` and `RemoteKeyring`** (`DataSynx.Sync.Remote`): the snapshot and change feed, decoded and authenticated (keys, names, manifests, version seals), with tombstoned subtrees and rebuilds from a snapshot.
    - **`RemoteCommitter`:** turns plans into sealed commits, with uploads, 1,000 operations per commit, and idempotent retries.
    - **Server fix:** an undelete now gives each restored node its own journal position, so the change feed carries restored subtrees (they were invisible to clients that saw the delete).
    - **Suite:** `SignInTests.Sync.cs` with 13 scenarios, including small-edit latency at p50 0.23 s and p95 0.25 s. `RemoteFetcherTests` and `RemoteKeyringTests` add unit tests.
    - **Mutation-checked:** 25 of 27 caught. Two are equivalent: the commit's per-node reconcile (the round's closing merge-base step does the same), and the pre-download disk check (the check before the swap catches it).
    - **Large transfer (D-51):** 1 GB between two devices instead of 50 GB, run in every full check and in CI (43 s locally).
    - **M1 run (D-52):** `.github/workflows/m1.yml` with `scripts/m1/m1-ci.sh` (server, two agents, real S3 through OIDC). It passed in run 45189376289 (Session 39):
      - every runbook check, including 1 GB intact, a conflict, offline catch-up, kill and resume, and a held mass delete;
      - 104 files identical on both devices.

      The four runs before it found and fixed: the local API taking Kestrel settings from the environment, a pipe connect without a timeout, deletes slipping past the mass-delete guard in slices (5-minute window, plus a 2-second quiet period while running), and two script issues.
    - Proven on Linux, macOS and Windows in CI run 45191070326 (Session 39).
- [x] **F-5.14 Headless agent host** · deps: F-5.12, F-5.13
  - `datasynx-agent` signs in (password, MFA), keeps the session (`SessionStore`, refreshed access tokens, rotated refresh token), runs the engine and the local API on a chosen folder, and signs out. This is what runs on each machine for the M1 run.
  - *Status (Session 39):* built; proven on Linux where it can be (not ticked):
    - **`AgentSignIn`:** pre-login, the password stretched on the device, a new device key pair with a signed proof, MFA, account keys unlocked, the device name sealed (`DeviceNames`, D-50), and the session saved. Sign-out ends the server session and clears everything locally.
    - **`AccessTokens`:** refreshes ahead of expiry with the device proof and saves each new refresh token at once. A refused refresh ends the session.
    - **`AgentHost`:** session → keys → engine (with scheduler and bandwidth caps) → local API, until stopped or signed out.
    - **CLI:** `signin`, `run`, `status`, `signout`.
    - **Tests:** an Api test of an MFA sign-in, the readable device name, session reload and refresh, a running host syncing with another device, and sign-out; CLI tests; a device-name golden vector against the Python reference.
    - **Mutation-checked:** 10 of 11 caught. The survivor is the device-name padding check, which only matters for a blob sealed by a key holder (authentication fails first for anyone else).
    - **Platforms:** it runs only where device secrets are OS-protected (macOS, Windows).
    - Proven on Linux, macOS and Windows in CI run 45083020256 (Session 39).
- [x] **F-5.15 M1 kit** · deps: F-5.14
  - What the M1 run needs that nothing else provides yet: account sign-up and email confirmation from the agent, server-side commands to add a store and make it the default (before the admin console), and the M1 runbook.
  - *Status (Session 39):* built; proven on Linux (not ticked):
    - **`AgentSignUp` and the CLI's `signup` and `verify-email`:** every key is made on the device, the registration proof is signed by the new identity key, and the recovery key is printed once.
    - **`StoreCommandLine` (`DataSynx.Workers add-store | set-default-profile`):** probe first, settings and credentials read from files (never the command line), and each change recorded in the admin audit trail without secret values.
    - **[`docs/runbooks/m1-run.md`](runbooks/m1-run.md):** deploy, store, account, two machines, six checks, and what to send back.
    - **Tests:** an Api test of sign-up, email confirmation and sign-in; store-command tests (saved, default profile, audit with no secrets, failed probe, bad input).
    - **Mutation-checked:** 5 of 5 caught.
    - Proven on Linux, macOS and Windows in CI run 45137820043 (Session 39); the 1 GB large-transfer test ran in its Linux job.

- [x] **F-5.16 Linux agent: Secret Service secret store** · deps: F-5.2
  - The agent signs in and runs on Linux, keeping device secrets in the user's Secret Service keyring through libsecret (D-53). With no Secret Service it refuses rather than fall back to a file.
  - *Status (Session 39):* built and proven on Linux (not ticked):
    - **`LibSecretSecretStore`:** schema `com.wckdrzr.datasynx` with `scope` and `name`, values base64 in native memory cleared before freeing, failures as `SecretStoreException`; `SecretStores.ForCurrentPlatform` returns it on Linux.
    - **Tests:** a real GNOME Keyring in a D-Bus session (`scripts/with-keyring.sh`), run in CI's Linux job and required there. A machine with no keyring skips cleanly.
    - **Ticked Session 41:** required and passing in CI's Linux job, both the checks and the coverage re-run (batch run 45380488718; the coverage step had been running outside the keyring).
- [ ] **F-5.17 Identical conflicted copies made on two devices merge** · deps: F-5.6
  - Found by the DR drill (Session 52): when two devices each keep the same local version as a conflicted copy (e.g. after a server restore), the second sees the first's copy arrive under the same name and makes a "conflicted copy of a conflicted copy". A local file with no node and a remote one with the same name and the same content should be linked, not renamed. Proven by a planner test and the DR drill showing one copy.

## Phase 6 — Sharing & public links

- [x] **F-6.1 Identity key directory, pinning & fingerprints** · deps: F-1.10, F-3.3
  - Publish and fetch public identity keys. Pin on first use. Key-change warnings. Safety-number fingerprints.
  - *Status (Session 39):* built and tested (ticked Session 41 on batch run 45380488718):
    - **`KeyDirectoryService`:** identity keys by account or address, with the fingerprint computed from the keys, and key history. Accounts being deleted are left out. Lookups are rate-limited per caller.
    - **Pinning:** `IdentityPins` in the agent's state database (schema 4). New, same and changed outcomes; a change is never used until accepted; a server fingerprint that doesn't match its keys is refused.
    - **Safety numbers:** `SafetyNumber`, with golden vectors added to `sharing-v1.json` by the Python reference.
    - **Mutation-checked:** 6 of 6 caught.
- [x] **F-6.2 Share grants API** · deps: F-6.1, F-4.2
  - Create, accept, decline, list, change permission, set expiry, revoke. Viewer/Editor plus can-reshare. Pending invites for non-users (email), completed automatically after sign-up.
  - *Status (Session 39):* the server API is built and tested (D-54). The owner's agent completes invites since Session 41 (`InviteCompleter`, F-6.5); revoking an invite needed migration 0024 (its status checks assumed every ended share once had a grant). Ticked Session 41 on batch run 45380488718.
    - **`SharingService`:** grants checked against current keys, node, kind, key generation, time and re-share limits; invites with emails that never name the item.
    - **Accept:** creates a mount through the commit protocol (`CreateMount`, also usable later to place a share again).
    - **Ending a share:** decline, revoke and narrowing cascade to re-shares, and the ended shares' mounts go to trash.
    - **Mutation-checked:** 26 of 27 caught. The survivor is equivalent: a granter check that the re-share path enforces anyway. Another survivor showed a clause that could never match, which was removed.
- [x] **F-6.3 Mounts & cross-account authorization** · deps: F-6.2
  - Shared nodes mount in the recipient's tree (default `Shared with me`). The change feed and tickets cover mounted subtrees. Authorization is checked on every RPC; a randomised test proves no access outside grants.
  - *Status (Session 39):* built and tested (ticked Session 41 on batch run 45380488718):
    - **Scopes on every namespace and transfer call:** the share is resolved on every call, and outside the subtree is `NOT_FOUND`.
    - **Feed and watches:** a feed through the share that follows moves in and out (migration 0021), and watch streams over several namespaces with `access_lost`.
    - **Proof:** a randomised test of reachability and feed convergence (12 seeds green locally), plus deterministic tests for mounts inside a share, trash above it, downloads and watches. Mutation-checked: 16 of 16 caught (2 after adding the deterministic test).
    - Placing a mount under `Shared with me` is the client's choice of parent, made in F-6.5.
- [x] **F-6.4 Editor writes** · deps: F-6.3, F-4.3
  - Commits into the owner's namespace, charged to the owner's quota, author-signed. Viewer writes are rejected. Clients reject versions whose author lacked edit rights.
  - *Status (Session 39):* built and tested (ticked Session 41 on batch run 45380488718):
    - **Server:** editor commits and uploads through a share stay inside it, are signed as the editor and are charged to the owner (migration 0022). Viewers are refused.
    - **Clients:** `ListShareGrants` lets a client fetch a share's grants, and `EditRights` checks an author's chain of grants. The agent applies it to every version in F-6.5.
    - **Mutation-checked:** 18 of 18 caught (one after adding a check that the owner can't commit an editor's upload).
- [x] **F-6.5 Agent sharing support** · deps: F-6.3, F-5.13
  - Syncs mounts. Viewer mounts are read-only on disk. A local edit in a viewer mount is saved as a copy in the user's own space, with a notification. Permission changes apply live.
  - *Status (Session 41):* built and tested (ticked Session 41 on batch run 45380488718), D-57:
    - **Accepting:** `datasynx-agent shares | accept | decline | trust-keys` through new local API calls. A share is checked first (the granter's pinned keys, then the grant), placed in `Shared with me` under a name sealed like any other, and accepted with its new mount. Folders only; shared files are listed.
    - **Syncing (`ShareMounts`):** one engine per mount through the share, with its own state database (schema 5 adds the mount's share). Shares are checked after each round and every 30 seconds, and an ended share, a role change or a renewed grant stops or restarts the engine at once, with a notice in `status`.
    - **Viewer mounts:** read-only files; edits and new files are copied to `<mount> (my changes)` and the share's version comes back.
    - **Authors (`GrantAuthors`):** every version by another account, in the own tree or a share, needs its author's pinned key and a chain of verified Editor grants from the owner. Otherwise sync stops with an error.
    - **Invites:** the owner's agent completes them once the invitee has signed up.
    - **Tests:** real agents on both sides (editor and viewer mounts, copies, a role change, revocation, leaving, name clashes, changed keys, file shares, invites), `GrantAuthorsTests` and fetcher tests. Mutation-checked: 24 of 27 caught, and two of the three gaps now have tests. The third is equivalent: a renewed grant is also picked up when the old key fails, which restarts the engine the same way.
- [x] **F-6.6 Revocation & re-key** · deps: F-6.3
  - Revocation is immediate. Re-key of the shared node. Optional "re-encrypt existing content" job.
  - *Status (Session 41):* built and tested (ticked Session 41 on batch run 45380488718), D-58:
    - **From the owner's agent:** `share`, `shared` and `revoke`. Revoking ends the share on the server, then re-keys the folder in one `RekeyNode` commit and gives the folder's other shares grants for the new key.
    - **Links:** a link stops when its node is re-keyed and is listed as needing a new secret; a new secret brings it back.
    - **Proof:** the revoked recipient's old key opens none of the re-sealed names; the remaining recipient keeps syncing; links stop and come back; mutation-checked with F-6.5.
    - **"Re-encrypt existing content"** moves to the backlog (D-58): it means uploading everything again and would orphan old versions.
- [x] **F-6.7 Public links** · deps: F-1.10, F-6.3
  - Create links to files and folders with expiry, optional password and download-only. LinkAuth verification. Live folder links. Owner-visible access log. Revoke. Admin takedown.
  - Admin takedown is an `AdminService` call (operator+, audited), moved from F-3.10 because links don't exist before this item.
  - *Status (Session 39):* built and tested (ticked Session 41 on batch run 45380488718):
    - **`LinkService` (migration 0023):** create, list, update (expiry, download-only, new secret), revoke and access log; anonymous info and open, rate-limited per network and per link; link sessions for browsing and download tickets inside the link, metered as link bytes.
    - **`AdminService.TakedownLink`:** operator and above, audited.
    - **Link metadata v1:** the linked item's sealed kind and name, with C#, TypeScript and Python implementations on shared golden vectors.
    - **Browsers:** gRPC-Web and CORS for the link and admin services.
    - **Secrets:** a test checks that none reach the logs.
  - Link secrets never reach server logs (tested).
- [x] **F-6.8 Sharing E2E suite** · deps: F-6.4, F-6.5, F-6.6, F-6.7
  - Multi-user scenarios: share/accept, editor edits, viewer write rejected, revoke mid-sync, re-share rules, link open/expire/revoke/password. "Server is blind" checks extended to shares and links.
  - *Status (Session 41):* built (ticked Session 41 on batch run 45380488718). `SignInTests.SharingE2E` runs owner, editor and viewer agents through sharing by address, an editor's edit everywhere, a viewer refused by the server itself, a password link opened and decrypted anonymously, a revocation while the editor is writing, and links that are revoked or expire. Then a canary in every name, file and link name must be in no database table, no stored byte and no server log. Re-share rules are covered by the sharing suite (F-6.2).

## Phase 7 — Web (`DataSynx.Web`)

- [x] **F-7.1 Web stack spike & skeleton** · deps: F-1.10
  - Decide between Blazor WebAssembly reusing `DataSynx.Core` (crypto via WebCrypto interop) and a TypeScript implementation of the formats. Criteria: golden vectors pass in Chrome, Safari, Firefox and Edge; bundle size; throughput. Record the decision.
  - *Status (Session 39):* decided: TypeScript (D-55).
    - **`web/`:** key wraps, node keys, names, manifests, chunk envelopes and links pass all 29 golden checks under Node and in Chromium. The bundle is 58 KB.
    - **Ticked Session 41:** Firefox, WebKit and Edge passed in CI's `web` job (batch run 45380488718).
    - **Skeleton (Session 40):**
      - **`DataSynx.Web`:** serves the bundle esbuild writes to `wwwroot` and the `/l/<id>` page, with a strict policy. The policy allows only this origin's scripts and styles, plus `'wasm-unsafe-eval'` for WebAssembly, which can't run JavaScript. Calls may go only to the API and the storage origins.
      - **Tests:** `DataSynx.Web.Tests` checks it, and a gRPC-Web client with no generated code calls the API (tested against the real API, CORS included).
- [x] **F-7.2 Public link viewer** · deps: F-7.1, F-6.7
  - Open a link, enter a password if set, browse a folder, preview images, PDF, text, audio and video (decrypted in the browser), download files and stream-zip folders. A 5 GB download works with bounded memory.
  - *Status (Session 40):* built and tested (ticked Session 41: CI's four-browser run passed on 45380488718):
    - **The viewer (`web/src/viewer`):** password prompt, browsing, previews (images, PDF, text, audio, video, up to 300 MB in memory), downloads through a service worker, and folders as a streaming ZIP64 archive.
    - **Checks along the way:** every chunk and the manifest against the version, and the whole file against its BLAKE3 hash before the download completes. A tampered chunk fails the download.
    - **End-to-end test (`test/viewer-e2e.ts`):** drives the real page in a browser against a fake link server sealed with the real formats. In Chromium every check passed, including a 5 GB download, byte-for-byte, with the page's memory peaking at 78 MiB. CI repeats it in Firefox, WebKit and Edge.
- [x] **F-7.3 Admin console** · deps: F-7.1, F-3.10, F-2.7
  - Web UI over the admin API: stores (with "test connection"), profiles, tiers, users, feature flags, usage export, link takedown, system health.
  - *Status (Session 41):* built and tested (ticked Session 41 on batch run 45380488718), D-59:
    - **`/admin` (`web/src/admin`):** first setup from a one-time link, sign-in with password and authenticator code, then health, users, tiers, storage (stores with "test connection", and profiles), feature flags, usage export, link takedown, admins and the audit trail.
    - **`AdminService.GetSystemHealth`** (support and up): version, schema, a database round trip, accounts, the email outbox, open uploads and the stores' last checks.
    - **Browser test:** the real API and web host on loopback ports, with every page clicked through in Chromium; then the server is checked for what changed.
- [x] **F-7.4 Web security hardening** · deps: F-7.2, F-7.3
  - Strict CSP, Subresource Integrity, no third-party scripts, published asset hashes, rate limiting on link endpoints, abuse-report flow for public links.
  - *Status (Session 41):* built and tested (ticked Session 41 on batch run 45380488718), D-60:
    - **Integrity:** SRI on both pages. `asset-hashes.json` (SHA-256 of every served file) is built, served and checked by the host at startup; a changed, missing or extra file stops it.
    - **Headers:** HSTS over https and `Cross-Origin-Resource-Policy`, on top of the existing policy.
    - **Abuse reports:** "Report this link" in the viewer (`ReportLink`, anonymous, rate-limited, migration 0025), and a report queue in the admin console with takedown and dismiss (`ListLinkReports`, `ResolveLinkReports`). Runbook: `docs/runbooks/web-host.md`.
    - **Tests:** server tests, the viewer's browser test (a report carries only the link's ID), the console's browser test (a reported link taken down from the queue), and Node checks of the built pages. Mutation-checked: 14 of 14 caught.
  - **→ M2** (with Phase 6)

- [x] **F-7.5 Email verification page** · deps: F-7.1, F-3.2 · ✅ 2026-11-28 · b984877 · local CI (Jon: no GitHub run)
  - Found in Session 47: the verification email links to `<web>/verify-email#<token>`, but the web host has no such page, so the link gives a 404. Add the page: it reads the token from the fragment (never sent to the server in the URL), calls `VerifyEmail`, and says what happened (verified, expired, already used). The app's paste-the-link step keeps working.
  - *Status (Session 48):* ticked on the local checks (Linux; macOS `check.sh --full` with Playwright, so the browser tests ran). `/verify-email` is now a web-host page (`web/src/verify`, `static/verify.html`) with SRI and the host's policy. It reads the token from the fragment, clears it from the address bar, and posts it to the API's existing `/api/verify-email`, which now allows the web origins (CORS policy `web`). The API's own inline copy of the page is gone. Outcomes: confirmed; expired or already used (the API deliberately doesn't say which, so neither does the page, unlike this item's first wording); too many tries or unreachable, with a Try again button that keeps the token in memory; an incomplete link. A link pasted into a tab already on the page is handled too (found by the browser test).
    - **Tests:** unit tests of the page's rules (Node); the web host serves it with `no-store` and a policy that allows calls to the API only; the API refuses the page itself and allows the web origin but not another (mutation-checked); and a browser test (Chromium, the real API and web host) runs a fresh sign-up's emailed link, then a reused link, a link pasted into the open tab, and a bare link, and checks the address is confirmed in the database. Mutation-checked in the browser: dropping the same-tab handling or the CORS grant fails it.

## Phase 8 — Desktop apps (`DataSynx.Desktop` + native)

- [x] **F-8.1 Avalonia app shell, IPC client, design system** · deps: F-5.12
  - *Status (Session 42):* built and tested (ticked 2026-11-24 on batch run 45415825927, 759745b), D-61:
    - **Background agent (`datasynx-agent serve`, `AgentDaemon`):** one per data folder (`agent.lock`). Its local API is up while signed out, and the session is handed to it (`AgentSupervisor`) while signed in. `WatchStatus` follows across sign-in and sign-out. A session that can't start shows `ERROR` with the reason and retries.
    - **IPC token:** now a 0600 file beside the socket (`agent-ipc-token`), replaced at each start and deleted at stop, so the app needn't open the keychain.
    - **The app (`DataSynx.Desktop`, Protocol only, G3.5):** `AgentConnection` (socket + token file, re-read per call), `AgentLauncher` (starts `serve` if needed), MVVM with CommunityToolkit.Mvvm, and a design system (`Styles/Theme.axaml`: light and dark tokens, type, spacing, control classes).
    - **Tests:** `DataSynx.Desktop.Tests` runs the real views headless against a fake agent through the real gRPC client, plus a wire test of the app's connection against the agent's real local API.
- [x] **F-8.2 Onboarding** · deps: F-8.1
  - Sign-up, login, MFA, recovery key shown and confirmed, folder choice, initial selective sync.
  - *Status (Session 42):* built and tested (ticked 2026-11-24 on batch run 45415825927, 759745b):
    - **Agent:** `GetSetup`, `SignUp` (the recovery key is returned once and kept until three of its words are confirmed), `VerifyEmail`, `SignIn` and `CompleteSignIn` (MFA as a second call), `ChooseFolder`, `ListRemoteFolders`, `StartSync` (the session holds off syncing until then) and `SignOut` (it ends the session on the server even when not syncing).
    - **App:** welcome, sign-in, the second factor (a wrong code starts again from the password), sign-up, the recovery key (copy, "written down" check, three words typed back), email confirmation by pasted link (then signed in), the folder (OS dialog), the first selection as a lazy tree, then the status. Reopened half way, it picks up where setup is.
    - **Tests:** three daemon tests against the real API (a new account and a returning one end to end, MFA in two steps, a missing folder reported and recovered) and the app's headless tests. Mutation-checked: agent 8 of 8 caught, app 10 of 10.
- [x] **F-8.3 Tray / menu-bar status & activity** · deps: F-8.1
  - *Status (Session 42):* built and tested (ticked 2026-11-24 on batch run 45415825927, 759745b):
    - **Agent:** `ListActivity` (the last 100 changes that synced, newest first, with full paths: uploaded, downloaded, deleted here, removed because deleted elsewhere, moved), and `bytes_pending` in the status for the time left.
    - **App:** a menu-bar / tray icon whose image follows the state, and a menu with the status, transfers (speed each way and time left), recent activity (a click opens the file's folder), open folder, pause/resume, open the window and quit. The status page shows the same activity. On macOS closing the window keeps the app in the menu bar.
    - **Tests:** the activity list and bytes left against the real API, the RPC's limits, and the tray menu headless.
- [x] **F-8.4 Preferences** · deps: F-8.1
  - *Status (Session 43):* built and tested (ticked 2026-11-24 on batch run 45438788639, 091dacb):
    - **Agent:** `GetPreferences` / `SetPreferences` (saved in `settings.json`): bandwidth limits applied at once; pausing on battery or a metered connection, checked every 30 seconds, with the reason in the status; starting at login (a LaunchAgent on macOS, an XDG autostart entry on Linux, for the agent and the app); ignore patterns and the proxy (system, none, or a given one) applied by restarting the session. `MoveFolder` stops syncing, moves the folder on the same disk and restarts there. `ListAccountDevices`, `RenameAccountDevice`, `RevokeAccountDevice` (names opened and sealed on the device; this device signs out instead).
    - **Power readings:** Linux from sysfs and NetworkManager; macOS battery from `pmset`. macOS can't report a metered connection without the native integration (F-8.8), so that option is shown disabled there.
    - **App:** Preferences with General, Account (devices: rename, revoke after confirming; sign out), Sync (move the folder, what syncs, names never synced) and Network (limits, proxy). It opens from the status page and the tray.
    - **Tests:** unit tests of saving, checking, power and login items, four end-to-end tests against the real API, and the app's screens headless. Mutation-checked: 15 of 15.
- [x] **F-8.5 Problems, version history & trash UI** · deps: F-8.1, F-4.6
  - *Status (Session 43):* built and tested (ticked 2026-11-24 on batch run 45450012878, d4e6f35):
    - **Agent:** `ListVersions` and `RestoreVersion`. A restore downloads and checks the old version here, then replaces the file only if it has no local change waiting (seen or not); otherwise, or when asked, it goes beside the file as "name (restored date time)". The next round uploads it, and only the version itself is sent because its chunks are already stored. `ListServerTrash` opens names and paths here. `RestoreFromServerTrash` (Undelete under the old folder and name, with the reason when that's taken or gone) and `PurgeFromServerTrash`.
    - **App:** "History and problems" with three tabs: Problems (conflicts and "can't sync" items explained, conflicts dismissed, a waiting mass delete decided); Version history (a file chosen or typed, with restore and restore as a copy); Deleted files (the account's trash: restore, delete for good after confirming; this computer's local trash: put back). It opens from the status page and the tray, which counts the problems.
    - **Tests:** two end-to-end tests against the real API (versions and both restores, including an edit seen offline; trash listing, restore with contents, a taken name, purge) and the app's screens headless. Mutation-checked: 12 of 14 caught; the other two are equivalent (the next fetch applies a restore anyway; the server refuses an empty purge the same way).
- [x] **F-8.6 Security screens** · deps: F-8.1, F-3.5, F-3.6
  - Change password, recovery key, device approval, contact key fingerprints.
  - *Status (Session 44):* built and tested (ticked 2026-11-24 on batch run 45472896439, ce5aec1):
    - **Server:** `AccountService.ReplaceRecoveryKey` swaps the recovery wrap of the account key, with the current auth key and the key-material version (stale: `Aborted`), bumps the version, audits it and emails the owner.
    - **Agent:** `GetSecurity` (two-step state, backup codes left, recent events in words), `ChangePassword` (derived and re-wrapped here; other devices are signed out and the agent restarts with the new session), `ReplaceRecoveryKey` (the new words returned once), `ListDeviceApprovals` / `ApproveDevice` (seals the account key to the new device's key after the user compared the phrase) / `DenyDevice`, `ListContacts` (pinned people with safety numbers) / `MarkContactVerified`. A device that isn't signed in asks with `RequestApproval`, which waits in the background and signs in when another device approves; `CancelApproval` stops it.
    - **App:** Security, from the status page and the tray: Account (two-step state, change password, a new recovery key shown until written down, recent events), New devices (phrase, approve or refuse), Contacts (safety numbers, "they match"). Sign-in has "Use another device…", which shows the phrase and waits, and explains a refusal or expiry.
    - **Tests:** four end-to-end tests against the real API (a password change with other devices signed out and syncing carrying on; a new recovery key replacing the old; a device joining by approval, and one refused; contacts with safety numbers), a server test of the replacement's guards, and the app's screens headless. Mutation-checked: 6 of 6 caught, after one gap got a test (the stale-version guard on `ReplaceRecoveryKey`).
- [x] **F-8.7 Sharing UI** · deps: F-8.1, F-6.8
  - Share dialog (invite by email, permission, expiry), manage shares and links, incoming invitations, Shared with me, open DataSynx links natively.
  - *Status (Session 44):* built and tested (ticked 2026-11-24 on batch run 45472896439, ce5aec1):
    - **Server:** `CreateLink` and `ListLinks` say where links open (`open_address`: the web host, `App:PublicBaseUrl`).
    - **Agent:** `CreateLink` (a file or folder in the user's own tree; optional password of at least 8 characters, expiry, download-only), `ListLinks` (path, address, status: active, expired, revoked, taken down, or needing a new address after a re-key), `UpdateLink` (expiry, download-only), `RevokeLink`, `GetLinkAccessLog`. Each link's secret is kept in this device's secret store, so its address can be copied later; it's forgotten when the link is revoked (here or elsewhere) and when this device signs out.
    - **App:** Sharing, from the status page and the tray, with three tabs. Shared with me: invitations (accept with a name, decline; changed keys must be trusted after comparing the safety number first), accepted shares (open, leave). Shared by me: share a folder by email (edit, share onward, expiry), with the safety number or the invitation explained; stop sharing, with what the re-key changed. Links: make one, copy it, switch download-only, see who opened it, revoke.
    - **Links to the app:** `datasynx://shares`, `datasynx://share?path=…`, `datasynx://link?path=…` and `datasynx://history?path=…` open those pages (from the command line, or from the OS on macOS). A public link (`https://…/l/<id>#…`) opens in the web viewer, which decrypts it. Registering the scheme with the OS is F-8.8 (macOS) and F-8.15 (Linux).
    - **Tests:** an end-to-end test against the real API (links refused, made, opened on the web host by URL with and without a password, listed, changed, revoked here and from another device, secrets removed at sign-out), the app's screens headless, and link parsing. Mutation-checked: 10 of 11 caught; the survivor showed the agent repeating the server's expiry check, which was removed.
- [x] **F-8.8 macOS host integration** · deps: F-8.1
  - *Status (Session 44):* built and tested (ticked 2026-11-24 on batch run 45472896439, ce5aec1, whose macOS job built and checked the bundle):
    - **App bundle:** `packaging/macos/make-app.sh` builds `DataSynx.app` for one architecture: the app and the agent, self-contained, with `datasynx-agent` beside the app where it looks for it. The `Info.plist` makes it a menu-bar app (no Dock icon), needs macOS 14, and registers `datasynx:` links. It's signed ad hoc; a Developer ID, notarising and the DMG are F-8.12. `check-app.sh` checks the result, and a test on every OS checks the `Info.plist` against the app.
    - **Metered connections:** the agent now reads macOS's network path from Network.framework. An expensive path (cellular, a personal hotspot) or a constrained one (Low Data Mode) counts as metered, so "pause on a metered connection" works on macOS too.
    - **Locked restores for the clients:** `src` projects list the client runtimes (`osx-arm64`, `osx-x64`, `linux-x64`, `linux-arm64`), so their lock files cover a self-contained publish.
- [x] **F-8.9 macOS Finder Sync extension** · deps: F-8.8
  - Badges, plus a context menu: Share…, Copy link, Version history.
  - *Status (Session 45):* built and tested (ticked 2026-11-25 on batch run 45597026469, bcb6d9b; loading it in Finder with the Team ID's group is a step of F-8.12). D-64:
    - **Agent:** `badges.json` in `<data folder>/Finder/`, read by the extension through a one-folder, read-only sandbox exception (D-67; first the app group's container, which macOS refused the agent). The engine now publishes each round's pending paths; can't-sync items, unseen conflict copies and stuck share mounts count as problems. It's rewritten only on change, 0600, and marked stopped at the end of a session. The group comes from the bundle's `Contents/Resources/app-group` (or `DATASYNX_APP_GROUP`).
    - **Extension:** `native/macos/FinderSync`. It badges the sync folder from the file (checked every 2 seconds, refreshing what Finder shows), and its menu items open `datasynx://share`, `link` and `history` links. Sandboxed, with only the app group.
    - **Bundle:** make-app.sh compiles it with `swiftc` into `Contents/PlugIns/DataSynxFinder.appex` and signs the agent and extension with the group (ad hoc until F-8.12). check-app.sh checks its plist, sandbox, group, and that it has no network access.
    - **Tests:** the agent's file and the Swift badge rules check the same fixture (a C# test in every run, and a Swift test in CI's macOS job). Also tests for the writer (sorting, capping, writing only on change, permissions, following a session to its end) and the packaging. Mutation-checked: 5 of 5 on the agent's side.
- [x] **F-8.10 Windows host integration** · deps: F-8.1 · ✅ 2026-12-02 · a507610 (windows.yml on GitHub's Windows runners: 1201/0; local CI Linux + macOS; mutation-checked 2 of 2)
  - *Resumed 2026-12-02 (D-75):* Jon asked for the full Windows client. Done when, proven on GitHub's Windows runners (`windows.yml`):
    - every test passes on Windows, and Windows is back in CI's cross-platform runs;
    - **start at login:** per-user `Run` entries (HKCU) for the agent (`serve --data …`) and the app (`--background`), written and removed by the start-at-login preference, with Windows command-line quoting;
    - **one app:** a second start, or a `datasynx:` link, is handed to the running app (the same Unix-domain socket as elsewhere: Windows 10 1803+ has them; in the per-user data folder); the app reaches the agent's pipe, whose name the agent writes beside the token, refusing a pipe another user made;
    - **`datasynx:` links** registered per user (HKCU\Software\Classes), pointing at the app wherever it now is;
    - **power and network:** battery from `GetSystemPowerStatus`, and a metered connection from Windows' connection-cost hint, so the pause-on-battery and pause-on-metered options work;
    - the sync folder defaults to `%USERPROFILE%\DataSynx`.
- [x] **F-8.11 Windows Explorer integration** · deps: F-8.10 · ✅ 2026-12-02 · 491f744 (navigation pane and menu tested on GitHub's Windows runners; status in the app and tray, D-76)
  - Status, plus a context menu: Share…, Copy link, Version history.
  - *Resumed 2026-12-02 (D-75).*
  - *Status (Session 54):* the navigation pane and the menu are built (`WindowsExplorer` in the agent): the sync folder pinned in Explorer's navigation pane, and "Share with DataSynx…", "Copy DataSynx link…" and "DataSynx version history" inside the sync folder only (under "Show more options" on Windows 11: unsigned), running the app with `--share`/`--link`/`--history <path>`. Rewritten when the app registers, the folder is chosen or moves; removed by the uninstaller. Tested on Windows with scratch keys. Status icons on files: **not on Windows** (Jon, D-76); sync status is shown in the app and the notification-area icon.
- [x] **F-8.12 macOS packaging & signing** 👤 · deps: F-8.8, F-8.9
  - Notarised DMG and signed Setup.exe from a CI release workflow on tags (needs action A3).
  - *Split (Session 46, A3's Apple part done):* this item is now macOS only. The signed Windows `Setup.exe` is F-8.16 (with the deferred Windows client), and Linux packages are F-8.17.
  - *Status (Session 46):* built, not ticked. It waits for one signed and notarised build (`release.yml` by hand, or `release-local.sh` on Jon's Mac) and for the Finder check below. The secrets are in (A8 done 2026-11-26). D-65:
    - **Signing:** with `DSX_SIGN_IDENTITY` set, `make-app.sh` signs inside out (every Mach-O library, the agent, the Finder extension, then the bundle) with the Developer ID, the hardened runtime and a secure timestamp. The app and the agent get JIT (needed by .NET) and keep library validation. Unset, it signs ad hoc as before.
    - **DMG:** `make-dmg.sh` packs the app with an Applications link, signs the DMG, has Apple notarise it (App Store Connect API key, `notarytool --wait`), staples the ticket and checks it with `spctl`. A rejection prints Apple's log.
    - **Workflow:** `.github/workflows/release.yml` builds Apple Silicon and Intel DMGs in a temporary keychain, which is deleted afterwards. The app group is `<Team ID>.com.datasynx`. A tag `vX.Y.Z` makes a **draft** release with the DMGs and SHA256SUMS, which Jon publishes. Run by hand, it only keeps the DMGs as artifacts.
    - **Tests:** packaging tests check the entitlements (JIT, no library-validation or debugging exceptions), the signing flags, that a tag only makes a draft, and that no secret is echoed. The ad-hoc path still runs in CI's macOS job.
    - **On a Mac, without Actions (Session 46):** `packaging/macos/release-local.sh <version>` does the same on Jon's Mac. It uses the certificate in his login keychain and a notarytool keychain profile (`datasynx-notary`), and writes the DMGs to `artifacts/release/<version>`. It exists because GitHub refused to start Actions jobs: account billing.
  - *Session 48:* `release-local.sh 0.9.0` built the native app for Apple Silicon and Intel, signed with the Developer ID (team 642GVV48WY, app group `642GVV48WY.com.datasynx`), notarised, stapled and accepted by `spctl` ("Notarized Developer ID"), in `artifacts/release/0.9.0` with SHA256SUMS. Nothing was published. What's left to tick: the Finder check below (action A13).
  - *Ticked 2026-11-28 (eb9b2e8, local CI per Jon: Linux, macOS `check.sh --full`, native tests, `release-local.sh 0.9.3`).* Jon's Finder check (A13): with 0.9.2 the extension loads, the sync folder shows badges, and Control-click › Share with DataSynx… opens the app. Along the way: the app group was dropped for a one-folder read-only exception (D-67), and each DMG now holds only its own architecture. The workflow's app group line above is out of date (D-67).
- [x] **F-8.16 Windows packaging & signing** 👤 · deps: F-8.10 · ✅ 2026-12-02 · 2ebe930 (0.9.8 published with x64 and arm64 installers and zips, each installed, run and uninstalled on its own architecture; unsigned by Jon's choice, A21 optional)
  - Split from F-8.12 (Session 46). A signed `Setup.exe` from the release workflow. *Resumed 2026-12-02 (D-75):* unsigned at first (Jon): a per-user Setup.exe and a portable zip on each release, `DataSynx-Client-<version>-windows-<x64|arm64>`; signing (A21) is an optional later upgrade.
  - *Status (Session 54):* built. `packaging/windows/make-windows.sh` (Velopack 1.2.161, `vpk` pinned): installer `DataSynx-Client-<v>-windows-<x64|arm64>-Setup.exe` and a zip; app `DataSynx.exe` with the agent in `agent\`, the icon from the SVG master (`datasynx.ico`). `check-windows.ps1` installs, runs and uninstalls them on GitHub's x64 and arm64 Windows runners: green on both. Uninstall hook: removes the Run entries and the `datasynx:` handler, stops the agent, keeps its data. `release.yml` builds and checks them for every release.
- [x] **F-8.17 Linux packages** · deps: F-8.15 · ✅ 2026-11-29 · 2077896 · local CI (Jon: no GitHub run)
  - Split from F-8.12 (Session 46). An AppImage and a tarball from the release workflow, with the desktop entry and icon (F-8.15). No signing identity needed.
  - *Status (Session 50):* built, not ticked (D-71). `packaging/linux/make-linux.sh` builds both for x64 and arm64 (pinned tools); `release.yml` builds and checks them on native runners and adds them to the draft; `release-local.sh` builds and checks them in Docker. The agent is started through the AppImage (a mount of its own), the menu entry and login items name the `.AppImage` file, the icon is copied out of the mount, and the app no longer hands its open files to programs it starts (the agent kept the app's mount alive). `check-linux.sh` runs the packages as a desktop would on both architectures (FUSE, Xvfb, keyring, no .NET): green. Unit tests for the paths, the agent's command, the icon copy and close-on-exec; mutation-checked: 5 of 5 caught. Ticked 2026-11-29 on the stage's local runs (macOS `check.sh --full`, CI's Linux job in Docker).
- [x] **F-8.18 Native macOS app (SwiftUI)** · deps: F-8.1–F-8.9, F-8.14 · ✅ 2026-11-27 · 482aa0c · local CI (Jon: no GitHub run)
  - Added with D-66 (Session 48). The approved layout: a menu-bar popover; a main window with a sidebar (Overview, Sharing, Problems, History & Trash, Security) and segmented tabs inside sections; a tabbed Settings window (⌘,) whose changes apply at once. Onboarding in its own window: sign in (with two-step code or approval from another device), create an account (recovery key shown, then three words checked, then email confirmed), choose the folder, choose what to sync.
  - Everything the Avalonia app does on macOS: every agent call it makes, `datasynx:` links (and links that arrive before setup is finished), starting the agent if it isn't running, `--background` at login, setting `app_path` for the login item, and app crash reports in the agent's format (F-8.14).
  - **Code:** `native/macos/DataSynxKit` (a Swift package: the agent client over the Unix socket, plus screen models with no SwiftUI in them) and `native/macos/DataSynx.xcodeproj` (the SwiftUI app plus the Finder extension target), generated from `project.yml` by XcodeGen. Both are committed, so the project opens in Xcode directly.
  - **Tests:** `swift test` covers the models against a fake agent over a real Unix socket (onboarding paths, status and its reconnects, every list and action, link routing, settings applied at once) and runs a wire test against the real `datasynx-agent serve`. `xcodebuild build` builds the app. Mutation-checked.
  - *Status (Session 48):* ticked 2026-11-27 on the stage's local checks (Jon asked for everything to run locally, not on GitHub): `scripts/check.sh --full` on macOS (1,506 passed), CI's Linux job in Docker with CI's pinned services and keyring (1,504 passed, coverage run 1,503), `native/macos/test.sh`, and a bundle built and checked.
    - **Tests:** `native/macos/test.sh`, all passing here: 52 Swift tests; the wire tests against the real agent; the end-to-end first run against `make server`; the badge rules; and a Release build. Mutation-checked: 7 of 7.
    - **Looked at:** a Debug build pictured every screen against a real account (`DATASYNX_SNAPSHOTS`).
    - **Found and fixed on the way:** the agent ignored SIGTERM (`serve` stayed half-stopped after logout or `kill`); grpc-swift's default `:authority` for a Unix socket was refused by Kestrel.
    - **Left out:** things the mockup showed that the agent's API doesn't offer: per-file transfer progress, account storage used, folder sizes in the sync selection, managing two-step verification, resending the verification email, and renaming can't-sync items. Each would need an agent change first, and none is in PLAN.
- [x] **F-8.19 macOS packaging builds the native app** · deps: F-8.18, F-8.12 · ✅ 2026-11-27 · 482aa0c · local CI (Jon: no GitHub run)
  - `make-app.sh` builds the Xcode project (unsigned) and adds the .NET agent, then signs inside out as before. `check-app.sh` checks the new executable (`DataSynx`), the macOS 15 minimum, the app group and the extension. `release.yml` and the CI macOS job run `generate-protos.sh --check`, `swift test` and the app build. `release-local.sh` and `make-dmg.sh` keep working unchanged in use.
  - F-8.12's signed, notarised build is then made of the native app.
  - *Status (Session 48):* ticked with F-8.18 on the same local checks; `release-local.sh` then built both DMGs from it (see F-8.12). Checked here: `make-app.sh osx-arm64` built a bundle that passed `check-app.sh`, and the bundle started its own agent. Not yet run: the Intel build, a signed build and notarisation. Those come with F-8.12's `release-local.sh` run, which now builds the native app.
- [x] **F-8.20 Avalonia app restyled to the shared layout (Linux, Windows)** · deps: F-8.18 · ✅ 2026-11-27 · 482aa0c · local CI (Jon: no GitHub run)
  - Added with D-66. The same structure as the macOS app: a sidebar with the same sections and the same tabs inside them, a separate tabbed Settings window whose changes apply at once, and onboarding in its own window. Neutral styling that sits well on GNOME/KDE and Windows 11. The tray menu follows the macOS popover's contents. The headless view tests are updated to the new structure.
  - *Status (Session 48):* ticked with F-8.18 on the same local checks. Jon approved the Linux & Windows mockup.
    - **Built:** the sidebar shell with badges; the five sections with tab strips; Share, Link, Password and Recovery-key dialogs; the Settings window applying changes as they're made (MB/s limits; refused changes put back); the tray menu with the Mac panel's contents; onboarding centred with progress dots; the theme; a title row drawn on Windows.
    - **Tests:** 74 desktop tests pass. They cover the new structure (the sidebar, one section at a time, badges, Settings, dialogs, the tray's "needs you" item). Mutation-checked: 8 of 8. Every screen was rendered to PNG headless (`SnapshotTests`) and checked against the mockup.
    - **Differences from the mockup:** onboarding stays inside the main window rather than a window of its own; the tray is a native menu, not a panel (the platforms' tray hosts only take menus); Linux keeps the desktop's own title bar.
- [x] **F-8.21 DataSynx in Finder's Share sheet** · deps: F-8.18, F-8.9 · ✅ 2026-11-28 · 5e58e8e · local CI (Jon: no GitHub run)
  - Added Session 48 (Jon, 2026-11-28): he looked for DataSynx in Finder's Share sheet first. A Share extension (`native/macos/ShareExtension`, `com.datasynx.app.share`) offered for exactly one file or folder. It shows nothing itself: it opens `datasynx://share?path=…` in the app, as the Finder menu's Share with DataSynx… does (D-64), and closes. The app's share dialog now says when the item isn't in the DataSynx folder, rather than opening blank. Sandboxed with no other entitlement.
  - *Status (Session 48):* built, not ticked. Tests: the extension's link rules (`ShareExtension/test.sh`, in `native/macos/test.sh`); the app's message for an item outside the folder (DataSynxKit, mutation-checked); packaging tests and `check-app.sh` for the plist, sandbox-only entitlements and signing. Jon's check in Finder (2026-11-28, 0.9.4): Share › DataSynx opens the share dialog. Ticked on the 0.9.4 local run (Linux, macOS, release).
- [x] **F-8.13 Auto-update on macOS (Sparkle)** · deps: F-8.12 · ✅ 2026-11-28 · b745282 · local CI (Jon: no GitHub run); 0.9.5 → 0.9.6 from the published release
  - Split (Session 48, D-68): macOS uses Sparkle 2; Windows and Linux keep Velopack, now F-8.22. Updates come from the repository's GitHub Releases (Q22), only once Jon publishes a release.
  - *Status (Session 48):* ticked 2026-11-28. With the repository public (A15) and the key backed up and in GitHub (A16), Jon published 0.9.6; his installed 0.9.5 offered it with its notes, installed it, and the new app restarted the agent (0.9.6 in `/Applications`, agent started after the update).
    - **Release notes:** the update window shows the version's section of `CHANGELOG.md`, carried in the feed as HTML (`packaging/release-notes.py`), not the whole GitHub page; the same text is the GitHub release's notes, and a release won't build without it.
    - **App:** Sparkle 2.10.1 (pinned), started only when the build has a feed (`SUFeedURL`, set per architecture by `make-app.sh`; Xcode and test builds have none). Updates must carry an EdDSA signature from the key whose public half is in `SUPublicEDKey`, checked before anything is unpacked. Daily checks; the controls Jon approved: Check for Updates… in the menu-bar ⋯ menu, and Settings › General › Updates (check automatically, download and install automatically, last checked, Check for Updates…).
    - **Agent:** after an update in place, the app restarts the older agent it finds running (`Setup.agent_version`, `Shutdown`).
    - **Releases:** `make-appcast.sh` signs each DMG with `sign_update` and writes `appcast-arm64.xml` / `appcast-x64.xml`. `release-local.sh` (keychain key; `DSX_DRAFT=1` makes the draft) and `release.yml` (`SPARKLE_ED_PRIVATE_KEY`) attach them to the draft. `make-app.sh` signs Sparkle inside out and drops its XPC services (for sandboxed apps); `check-app.sh` checks the key, the feed's architecture and Sparkle's signatures.
    - **Tests:** the daemon's version and Shutdown (mutation-checked); the restart rules, fake agents, and a wire test restarting the real agent; packaging tests for the plist, feed, signing order and release steps; and `packaging/macos/test-update.sh` (run by `release-local.sh`), where a real Developer ID–signed 0.9.90 reads a local feed signed with a throwaway key, downloads and stages 0.9.91, installs it on quit, and the updated app restarts the 0.9.90 agent.
- [ ] **F-8.22 Auto-update on Windows and Linux (Velopack)** · deps: F-8.16, F-8.17
  - Split from F-8.13 (Session 48, D-68). Velopack from the same GitHub Releases, once the Windows installer (F-8.16, deferred with the Windows client) and the Linux packages (F-8.17) exist.
- [x] **F-8.14 Opt-in crash reporting & telemetry** · deps: F-8.1
  - *Status (Session 44):* built and tested (ticked 2026-11-24 on batch run 45472896439, ce5aec1). D-63:
    - **Server:** `DiagnosticsService.Report` is anonymous and rate-limited per network. It refuses anything off its allow-list without echoing it, and writes what it takes into the server's telemetry: a warning log per crash, and counters for crashes, files moved and failed sessions (meter `DataSynx.Clients`). Nothing goes into the database.
    - **Agent:** a crash report holds the exception's type names (outermost first, at most 8) and the code locations it passed through (`Namespace.Type.Method`, at most 64); never its message or file paths. Reports come from unhandled exceptions and from sessions that fail in ways that look like bugs (not the network, the disk or a missing folder). They wait in `diagnostics/` in the data folder, at most 10. With the user's opt-in (Preferences, General, off by default) they go, with counts of files uploaded and downloaded and of failed sessions, two minutes after start and daily. Without it they're deleted unsent.
    - **App:** its own crashes are written there too, by the same rules, for the agent to send.
    - **Tests:** the server's allow-list (paths, addresses, sentences, oversized or malformed fields refused; nothing refused is logged) and its rate limit; the agent sending only after the opt-in, with no path, name or address reaching the server's logs; the sanitizer and the store; the app's reports matching the agent's. Mutation-checked: 6 of 6.
- [x] **F-8.15 Linux desktop integration** · deps: F-8.1
  - Added with D-61. XDG autostart for the agent, a `.desktop` entry, a tray icon (StatusNotifierItem), and the `datasynx:` link handler. Packaging (AppImage, tarball) is F-8.17.
  - *Status (Session 44):* built and tested (ticked 2026-11-24 on batch run 45472896439, ce5aec1):
    - **Menu entry and link handler:** at each start on Linux the app asks the agent (`RegisterApp`) to write `com.datasynx.app.desktop` in `$XDG_DATA_HOME/applications`. It opens `datasynx:` links (`%u`) with the icon shipped beside the app. The agent also sets `x-scheme-handler/datasynx` in `mimeapps.list` and keeps every other line there. A package's system-wide entry wins (then only the default is set). It's rewritten only when the app's path changes.
    - **One app per user:** a second start hands its link (or "show the window") to the running app over `app.sock` in the agent's 0700 data folder, then exits. A socket left by a crash is taken over.
    - **Login:** the app now honours `--background` (just the tray icon), which its autostart entry has passed since F-8.4 without effect. XDG autostart for the agent is F-8.4's.
    - **Tray:** Avalonia's StatusNotifierItem icon (F-8.3). GNOME shows it only with the AppIndicator extension, which Ubuntu ships.
    - **Tests:** the entry and `mimeapps.list` merging, the handoff (cut-short and oversized messages, a crashed app's socket), registration through the real agent, and the app's start. Mutation-checked: 7 of 7.
  - **→ M3**

## Phase 9 — Production readiness & v1.0

- [x] **F-9.1 Cloud-agnostic deployment artifacts** · deps: M1 · ✅ 2026-11-30 · 1706875 · local CI (Jon: no GitHub run)
  - OCI images for the API, Workers and web host; a **Helm chart** for any Kubernetes (AKS, EKS, GKE, on-prem k3s/RKE); **docker compose** for single-host or on-prem installs, with TLS and optional bundled S3-compatible storage.
  - A deployed-stack E2E suite (two devices: sync, rename/move/delete, conflict, offline and catching up, kill and resume, the mass-delete hold, sharing between accounts, a public link served) passes against the compose install and an on-prem **k3s** install (D-29).
  - *Split (Session 51):* the reference Terraform and the two-cloud runs are F-9.1b, because they need Jon's environments (A2).
  - *Status (Session 51):* built (D-73). `deploy/docker/Dockerfile` (api, workers, web; chiseled, non-root, amd64/arm64); `deploy/compose` (Caddy TLS, `init.sh`, optional bundled SeaweedFS); `deploy/helm/datasynx` (locked-down pods, existing or created Secret, `customCA`, `hostAliases`, per-host Ingresses); runbook `deploy.md`. `deploy/test/e2e.sh` with two harnesses: `compose-e2e.sh` and `k3s-e2e.sh` (rancher/k3s, Traefik, Helm). Both green. Fixed on the way: a published web host never started (publish compression), Npgsql's Kerberos probe in the images, `add-store --settings-json`, `share --path` with a full path. Mutation-checked: 8 of 8 caught.
- [ ] **F-9.1b Reference Terraform & two-cloud proof** 👤 · deps: F-9.1
  - Reference Terraform for one managed Kubernetes + PostgreSQL per cloud (AWS, Azure, GCP), installing the Helm chart. Examples, not requirements.
  - The deployed-stack E2E suite passes on **at least two different clouds** (A2).
- [x] **F-9.2a Release the server: images and install files** · deps: F-9.1 · ✅ 2026-12-02 · 30b59c4 (0.9.8's bundle installed with its ghcr.io images alone passed the deployed-stack E2E: `DSX_E2E_RELEASE=0.9.8 deploy/test/compose-e2e.sh`)
  - Split from F-9.2 (D-75, Jon 2026-12-02). Each release carries `DataSynx-Server-<version>.tar.gz` (compose files set to that release's images, and the Helm chart), and publishing it pushes `ghcr.io/jonathanfarina/datasynx/{api,workers,web}` for amd64 and arm64. `compose.yaml` pulls them; building from a checkout is `compose.build.yaml`. Desktop apps are named `DataSynx-Client-…`; the developer stack is `compose.dev.yaml`.
  - Done when a published release's bundle installs from its images alone (no clone, no build) and passes the deployed-stack E2E.
  - *Status 2026-12-02:* built; 0.9.7 published with the bundle, and `server-images` pushed `api`, `workers` and `web` 0.9.7 for amd64 and arm64, public (anonymous pulls work). Done: `DSX_E2E_RELEASE=<version>` installs a published release from its bundle and images, and the E2E passed against 0.9.8.
- [ ] **F-9.2 CD pipeline (staging → prod, migrations, rollback)** 👤 · deps: F-9.1
  - Jon chooses where staging and production run (action A2).
- [ ] **F-9.3 Dashboards, alerts, SLOs, synthetic canary** · deps: F-9.2
  - Vendor-neutral: OTLP → reference Prometheus/Grafana/Loki/Tempo bundle in the Helm chart. Any OTLP backend works.
- [ ] **F-9.4 Security hardening** 👤 · deps: M2
  - "Server is blind" canary test passes. SAST and dependency scans clean. Threat model re-reviewed. External crypto review and pen-test (action A4) with findings fixed.
- [ ] **F-9.5 Load, soak & chaos testing** · deps: F-9.2
  - Many agents, a 1M-file account, heavy sharing fan-out, instance kills, DB failover, store outage.
- [x] **F-9.6 Backup & DR drill** · deps: F-4.10, F-9.1 · ✅ 2026-11-30 · b629730 · local CI (Jon: no GitHub run)
  - *Criteria (Session 51):* backup and restore tools for the compose install (database, secrets, bundled store, in an order that keeps them consistent) and guidance for Kubernetes.
  - **Drill 1, database restored from backup**, on a real install with real agents: changes made after the backup (new, edited and deleted files) are never lost or overwritten on the devices (G2.1), the devices bring the server back up to date, and a new device then gets every file intact. RTO and RPO measured and written down.
  - **Drill 2, database and backups lost:** a fresh database, the accounts restored from their encrypted exports (F-4.10), devices sign in again, and a new device gets every file intact.
  - Both drills run by script on demand (CI's deployment job and locally); the runbook says how often to run them by hand.
  - *Status (Session 52):* built (D-74). `backup.sh`/`restore.sh` for compose; `deploy/test/compose-dr.sh` runs both drills, green: drill 1 RTO 13 s, nothing lost; drill 2 recovers both accounts in 8 s. The drills found two data-safety bugs, both fixed: a restored database made devices revert or delete their newer work (fingerprinted cursors, `rewound`, the agent forgets an unconfirmed merge base), and accounts restored from exports couldn't sign in (exports now carry the server's secrets, format 2). `restore-namespace --all`. Runbook rewritten. Mutation-checked: 10 of 10.
- [ ] **F-9.7 User help, admin & install guide, ops runbook, privacy notice** · deps: M3
  - The privacy notice states the metadata the server can see, and how sharing and links work.
- [ ] **F-9.8 Beta → v1.0 release** 👤 · deps: Phases 0–8 and F-9.1–F-9.7
  - **→ M4**

## Phase 10 — On-demand files (post-v1.0)

- [ ] **F-10.1 macOS File Provider (replicated) extension** · deps: M4
- [ ] **F-10.2 Windows Cloud Files placeholders & hydration** · deps: M4
- [ ] **F-10.3 Pin/unpin & eviction policy** · deps: F-10.1, F-10.2

---

## Backlog (not in v1 unless promoted)
Cross-cloud replication with automatic read failover (removed from v1 by Q4) · full web client (browse/upload your own files in a browser) · iOS/Android · Linux client · LAN sync · team/organisation workspaces · billing & payments (metering is in v1) · OPAQUE login · key-transparency log · encrypted device names · HTTP/3 transfers · upload-only "file request" links · re-encrypting a folder's existing content after a revocation (D-58).
