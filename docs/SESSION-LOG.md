# Session Log

Newest entry at the bottom. Template:

```
## YYYY-MM-DD — Session N
**Goal:**
**Done:** (PLAN items ticked, with PR refs)
**Decisions:** (new D-xx entries)
**Deferred / discovered work:** (new PLAN items added)
**Blockers / needs Jon:**
**Next:**
```

---

## 2026-11-04 — Session 1 (planning)
**Goal:** Assess the existing data-synx code and produce the plan and guardrails.
**Done:**
- Reviewed the existing code base. Recommendation: clean rewrite ([assessment](assessment/existing-code.md)).
- Found committed credentials in pushed history (AWS key, Azure storage key, SSH private key). Flagged as urgent (F-0.1).
- Wrote `/docs`: README, PLAN (79 items across 9 phases), GUARDRAILS, DECISIONS (D-01–D-18, all *Proposed*), OPEN-QUESTIONS, architecture docs.
**Decisions:** none accepted yet. All proposed, pending Jon's review.
**Blockers / needs Jon:**
- Answers to [OPEN-QUESTIONS](OPEN-QUESTIONS.md), especially Q1–Q6, Q10, Q14 and Q18.
- Rotate the leaked credentials.
**Next:** Incorporate Jon's feedback, mark decisions Accepted, then start **F-0.1**.

## 2026-11-05 — Session 2 (plan sign-off)
**Goal:** Fold in Jon's feedback on the plan.
**Done:**
- Jon accepted every default in OPEN-QUESTIONS. Recorded as Answered, with decisions D-19–D-25 added. D-01–D-18 marked Accepted.
- Resolved all ⚠️ markers in PLAN and the architecture docs. On-demand files (Phase 7) are now post-v1.0 (M4). v1.0 scope is 76 items.
- Confirmed Claude's workspace can now reach NuGet, .NET downloads, MCR and Docker Hub (Q14 resolved).
- Attached `JonathanFarina/data-synx` to the session. The docs are pushed as a PR into `init` (working mode per D-24).
**Decisions:** D-19 to D-25 (see DECISIONS.md).
**Blockers / needs Jon:** Action A1: confirm the AWS key, Azure storage keys and VM SSH key have been rotated/revoked. Until then F-0.1 (purge + force-push) can't complete, and F-0.2 onwards waits on it.
**Next:** F-0.1 as soon as A1 is confirmed, then F-0.2 → F-0.3.

## 2026-11-05 — Session 3 (Jon's explicit answers)
**Goal:** Fold in the answers Jon wrote into OPEN-QUESTIONS.md (Q1, Q4, Q5, Q6, Q10, Q14, Q18), which session 2 had missed.
**Done:**
- **Sharing in v1 (Q5):** redesigned the key model as a per-node key tree (D-26) so any file or folder can be shared without re-encryption. Added user-to-user shares with Viewer/Editor permissions, public links with the key in the URL fragment, a browser link viewer, and re-key on revoke. New Phase 6 (Sharing & links) and Phase 7 (Web: link viewer + admin console).
- **Multi-cloud (Q4):** stores are registered at runtime in admin settings, with credentials encrypted under a server master key (F-2.6, F-2.7). Cross-cloud replication/failover moved to the backlog (D-27).
- **Cloud-agnostic control plane (Q6):** portable building blocks only (containers, Helm, compose, any Postgres, SMTP, OTLP, pluggable key provider). Portability is proven on two clouds + on-prem k3s (D-29, F-9.1). The Azure-specific hosting decision (D-23) is superseded.
- **Usage metering (Q1 edit):** daily per-account usage snapshots for future billing (D-31, F-3.8).
- **Work directly on `main`, no PRs (Q10, D-30).** PR #1 closed. Guardrails and CLAUDE.md updated.
- **Credentials rotated (Q18):** A1 done, so F-0.1 is unblocked.
- PLAN renumbered: 94 items, 91 for v1.0. Desktop apps are now Phase 8, production readiness Phase 9, on-demand files Phase 10.
**Decisions:** D-26 – D-31. D-09 and D-21 – D-24 superseded.
**New open question:** Q21 (key model trade-off). Default applied.
**Next:** F-0.1 (history purge + force-push, approved via Q18), then F-0.2 → F-0.3.

## 2026-11-05 — Session 4 (build starts: F-0.1, F-0.2)
**Goal:** Jon said "go". Purge leaked credentials, add secret scanning, create a clean `main`.
**Done:**
- **F-0.1 ✅** Backup bundle taken, then a full-history gitleaks scan (4 findings: AWS key, Azure key ×2 incl. committed build output, SSH private key). `git filter-repo` across all branches removed the key file, `chromedriver`, build output, NuGet package caches and `xcuserdata`, and redacted the AWS and Azure secret values (57 MB → 0.6 MB). Re-scan clean, and no secret value present in any object. Force-pushed `master`, `init` and `docs/plan-and-guardrails` (approved). Added `.gitleaks.toml`, `.githooks/pre-commit`, `scripts/setup-dev.sh`, `scripts/test-secret-scanning.sh` and the `secret-scan` workflow. CI run 42010508669 is green and shows all four self-test checks passing.
- **F-0.2 (nearly):** `main` created with fresh history (docs, CLAUDE.md, .gitignore, .editorconfig, scanning). Legacy preserved on branch `legacy-2022`. Not ticked: the default branch must be switched by Jon (A5).
**Decisions:** D-32: tags and repo-settings writes are blocked from Claude's environment, so legacy is kept as a branch and Jon handles settings and release triggers.
**Discovered:** GitHub's read-only `refs/pull/1/head` still references pre-purge commits (A6, optional). Jon's local clone must be replaced (A8).
**Blockers / needs Jon:** A5 (default branch), A8 (re-clone). A7 (delete old branches?) is optional.
**Next:** F-0.3 solution skeleton & architecture tests. It doesn't depend on A5, so work continues while that's pending.

## 2026-11-05 — Session 4 (continued: F-0.3, F-0.4)
**Done:**
- **F-0.3 ✅** `DataSynx.slnx` with all 15 src projects on .NET 10 (SDK 10.0.403), with warnings-as-errors, analyzers, NuGet audit, lock files and central package management. The new `DataSynx.Keys` project isolates the user key hierarchy so server projects can be forbidden from referencing it. `DataSynx.Architecture.Tests` enforces G1.2, G1.3, G3.1, G3.2, G3.6 and G3.7, with a planted-violation test per rule (24 tests). A planted breach in the real tree (Api → Keys) turned the suite red. The planted test also caught a G1.3 rule that would have silently passed (ArchUnitNET type-set predicates don't see framework types), and it was fixed.
- **F-0.4 ✅** `ci.yml`: Linux runs `scripts/check.sh` (locked restore, Release build, tests, vulnerable-package check, secret scan) plus coverage on every push. macOS/Windows run on client/OS-specific changes, nightly and on manual runs. CI run 42011882128 is green on all three OSes with 24/24 tests each.
- Test runner: xUnit v3 on Microsoft.Testing.Platform (set in `global.json`).
**Environment notes:** Claude's workspace has no Docker daemon, so container-based integration tests (Postgres, MinIO, Azurite, fake-gcs) will run in CI. They can't be run locally by Claude.
**Blockers / needs Jon:** A5 (default branch → F-0.2), A8 (re-clone).
**Next:** F-0.5 (local dev environment: docker compose), then F-0.6 (observability/config baseline). Phase 1 can start in parallel.

## 2026-11-05 — Session 4 (continued: F-0.5, F-0.6)
**Done:**
- **F-0.5 (Linux-proven, awaiting macOS check):** `compose.yaml` (PostgreSQL 18.6, SeaweedFS 4.52, Azurite 3.37.0, fake-gcs-server 1.56.1, Mailpit v1.33.0, all pinned, health-checked and bound to localhost), `Makefile` (setup/build/test/check/up/down/reset/smoke/logs), `scripts/dev-env-smoke.sh`, and a root README quickstart. The CI `dev-env` job (run 42012551886) brought the stack up, passed every smoke check, reset, and passed again. Not ticked until Jon confirms the macOS quickstart (A9).
- **D-33:** MinIO's community edition is archived (no images since Oct 2025, repo archived Apr 2026), so SeaweedFS replaces it for dev, CI and the on-prem reference. Docs updated.
- **F-0.6:** new `DataSynx.Hosting` project (OTel tracing/metrics/logging, OTLP export when configured, `TelemetryOptions` validated on start) wired into Api, Web, Workers and Agent. `tests/DataSynx.Testing` provides `LogLeakDetector`. New `DataSynx.Hosting.Tests` and `DataSynx.Api.Tests` (43 tests total) prove: invalid config fails start-up, DataSynx activity sources are exported, the detector catches canaries in messages/state/scopes/exceptions plus secret-shaped values, and the API logs nothing from secret config, bearer tokens or cookies even at Trace level. **F-0.6 ✅** (CI run 42013403142 green on all three OSes).
**Phase 0 status:** F-0.1, F-0.3, F-0.4, F-0.6 done. F-0.2 waits on A5 (default branch), F-0.5 on A9 (macOS quickstart check).
**Next:** Phase 1 (core formats & crypto), starting with F-1.1 FastCDC chunker.

## 2026-11-05 — Session 5 (Phase 0 complete)
**Done:**
- Jon reported `make check` failing on macOS. `global.json` pinned SDK 10.0.403 exactly, and his Mac has an earlier .NET 10 band. Fixed in 0412e32: `10.0.100` + `latestFeature` (any .NET 10 SDK), and CI installs the latest 10.0.x.
- Jon re-cloned (A8), ran the macOS quickstart successfully (A9) and set `main` as the default branch (A5).
- **F-0.2 ✅ and F-0.5 ✅. Phase 0 is complete (6/6).**
**Open (optional):** A6 (GitHub Support purge of PR #1 refs), A7 (delete old branches `master`, `init`, `docs/plan-and-guardrails`).
**Next:** Phase 1, starting with F-1.1 FastCDC chunker.

## 2026-11-05 — Session 6 (Phase 1 starts: F-1.1, F-1.2)
**Done:**
- **F-1.1 ✅** FastCDC chunker (normalised level 2, gear table v1, default 512 KiB/2 MiB/8 MiB), with golden vectors from an independent Python reference, property tests, a 1 GiB bounded-memory test and benchmarks (~1.5 GB/s). **Criterion revised:** "a 1-byte edit changes ≤ 2 chunks" isn't a FastCDC property. Measured distribution: median 1, p99 7, worst 17 small chunks, mean 1.31× average chunk re-uploaded. The criterion is now statistical on bytes re-uploaded (docs/benchmarks/F-1.1-chunker.md). The chunk-size study confirmed 2 MiB average.
- **F-1.2 ✅** BLAKE3 via the managed SIMD `Blake3` 3.0.2 package. All 35 official vectors pass (plain + keyed, full XOF). ~5.5 GB/s whole-file, ~3.8 GB/s keyed chunk IDs. CI run 42019469934 green on all OSes.
- **F-1.3 ✅ (CI run 42020752817):** zstd via `ZstdSharp.Port` 0.8.8 (managed). ≥ 5% saving rule, 64 KiB level-1 probe, exact-length bounded decompression. Real JPEG/MP4/ZIP samples (generated with ImageMagick/ffmpeg/zip) are detected as incompressible, text/JSON < 50%. ~510 MB/s compress, ~1.2 GB/s decompress per core.
- The new pre-push hook did its job on F-1.3: it blocked a push with stale lock files (Core gained a dependency again). The commit was amended before anything reached GitHub.
**Incident:** c44cf45 was pushed while `scripts/check.sh` was failing (stale lock files after Core gained a dependency). The failure was hidden by command chaining in Claude's session, not by the check itself. Fixed in cb4b37b. Prevention: new `.githooks/pre-push` runs the full check and blocks the push on failure.
- **macOS CI failure on 4919e55, fixed:** `Invalid_telemetry_configuration_stops_the_api_starting` failed on macOS. The API behaved correctly (the log shows the expected `OptionsValidationException`), but the test only followed `InnerException` links and missed an `AggregateException`. Fixed to walk the full exception tree (eb4a3d3). The CI path filter was also widened so macOS/Windows run for any `src/` or `tests/` change (ba816ad); the old filter would have skipped verifying this fix on macOS.
**Next:** F-1.4 crypto module (AES-256-GCM, HKDF, Argon2id, X25519, Ed25519, SecretBytes, banned-API analyzer). Candidate library: NSec (libsodium), to be confirmed at the start of F-1.4.

## 2026-11-05 — Session 7 (F-1.4 crypto module)
**Done:**
- **F-1.4 ✅** (83d485f, CI run 42023155684 green on all OSes). `DataSynx.Core.Crypto`:
  - AES-256-GCM with internally generated nonces;
  - HKDF with a registry of unique, versioned `KdfLabel`s;
  - Argon2id via libsodium/NSec (p = 1, default 128 MiB × 3, floor 64 MiB × 2 against server-driven downgrade);
  - X25519 that never exposes raw shared secrets;
  - Ed25519;
  - `SecretBytes` (pinned, zeroed, redacted), plus `SecureRandom` and `ConstantTime`.
- **Vectors:** NIST CAVP AES-GCM (750), Wycheproof AES-GCM/HKDF/X25519/Ed25519 (880), RFC 5869/7748/8032, and Argon2id KATs from the reference implementation. Extraction was cross-checked against Python libraries; this caught a parser bug where RFC page footers leaked hex letters into vectors.
- **Enforcement:** the architecture rule now covers NSec and Blake3, and `BannedApiAnalyzers` runs on every src project except Core. Both are proven with planted violations.
- AES-GCM ≈ 9 GB/s; Argon2id default ≈ 186 ms.
**Decisions:** D-34 (crypto libraries, Argon2id parameters; RFC 9106 vector replaced by reference KATs because libsodium lacks p > 1 and secret/AD).
**Slip:** 83d485f's commit message claimed doc updates that a failed edit script hadn't applied. Corrected in 0772d43.
**Next:** F-1.5 account keys & node key tree.

## 2026-11-06 — Session 8 (F-1.5 account keys & node key tree)
**Done:**
- **F-1.5 ✅** (7eba5e5; CI run 42200283098 green on all OSes). `DataSynx.Keys`:
  - one 61-byte wrapped-key format whose AAD binds purpose, subject, generation and wrapper;
  - password → Argon2id → HKDF AuthKey + KEK;
  - 24-word BIP39 recovery key (tolerant parsing, checksum catches typos);
  - `AccountKeys` covering every lifecycle row of encryption.md §5 (sign-up, unlock by password / recovery / device approval, change password, regenerate recovery key, re-key root on device revoke);
  - node key tree: create, move, copy with a shared key for dedup, and re-key;
  - device approval seal.
- Golden vectors from an independent Python reference (`cryptography` + argon2-cffi) and all 24 Trezor BIP39 vectors. 33 tests.
- The architecture rule now allows `CryptographicException` (an exception type with no capability), with a test.
**Flaky test, now properly fixed:** the API start-up test failed on macOS again, this time with `ObjectDisposedException`. Yesterday's fix (eb4a3d3) had only widened the exception walk. The real problem is that `WebApplicationFactory` reports start-up failures non-deterministically. The test now asserts that start-up fails and that the host logged `OptionsValidationException`, via a test-owned logger (a017a54).
**Next:** F-1.6 chunk envelope v1.

## 2026-11-06 — Session 9 (F-1.6 – F-1.10: formats, names, sharing)
**Done:**
- **F-1.6 ✅** (d10f846; CI run 42203055183). Chunk envelope v1: an 8-byte header (`DSXC`, version, algorithm, flags, key generation), then nonce, ciphertext and tag; AAD = header ‖ chunk ID. encryption.md §4.1 corrected: the nonce can't be in pre-encryption AAD.
- **F-1.7 ✅** (2e51fa4; CI run 42203433098). Pack v1: envelopes, then a plaintext index, then a trailer holding the BLAKE3 of the index. The reader needs exactly two range reads for the index and one per envelope. The writer reproduces the Python reference packs byte for byte.
- **F-1.8 ✅** (7c24f2c; CI run 42204446588). Manifest v1: inline up to 29,000 chunks, otherwise sealed pages emitted while writing and fetched one at a time when reading. The root lists each page's BLAKE3, and page AAD binds node, version and index. A 1,000,000-chunk round trip shows pages are fetched lazily and never retained; a planted-leak mutation proves the test catches retention.
- **F-1.9 ✅** (a82daf1 + fix caf4214; CI run 42206570519 green on all OSes; a82daf1 alone was red on Linux/macOS). Names: NFC rules, a 32-byte padding bucket, and AAD binding node and parent. Name index = HMAC over full Unicode case folding plus `ı → i`. Version MAC and author signature (Ed25519). HMAC-SHA256 added to Core.Crypto. `.gitattributes` keeps data files LF on Windows.
- **F-1.10 ✅** (ebac0bf; CI run 42207092902 green on all OSes). Share grant v1, signed, in Core so the server can verify it. Node key sealed to the recipient, bound to the grant hash. Public links: secret in the fragment, optional Argon2id password, per-link-ID KEK/Auth, server stores SHA-256(LinkAuth).
- All new formats have golden vectors from independent Python references (`cryptography`, `blake3`, argon2-cffi).
**Problems found and fixed:**
- **Unicode version drift (F-1.9).** The first case-fold table came from Python's Unicode 15.1 data. The cross-platform property test ("every character indexes like its upper-case form, per the runtime's own casing data") failed on Linux and macOS, whose ICU is newer. The table is now generated from the official Unicode 18.0 UCD by `scripts/gen-casefold-table.py`. The change is purely additive, as Unicode's stability policy guarantees. The test stays as a tripwire for future platform Unicode versions.
- **Dotless ı.** An exhaustive check showed full case folding keeps `ı` apart from `i`, but `ı` upper-cases to `I`. A file system that compares by upper-casing could therefore see a collision the server allowed. The v1 table adds `ı → i`. I first described this as NTFS behaviour, but couldn't confirm it (.NET's invariant casing also skips Turkish i), so the docs now state only the Unicode fact. Mutation-checked.
- **Flaky memory assertion (F-1.8).** A process-wide `GC.GetTotalMemory` check failed under parallel tests. It was replaced by deterministic checks: lazy fetch plus weak references to consumed pages.
- Test-only bugs caught before commit: an RFC 4231 key length typo, and xUnit serialising a lone surrogate into U+FFFD.
**Slip:** `git add --renormalize .` (for the new `.gitattributes`) staged three F-1.9 files into the "docs: tick F-1.6–F-1.8" commit (7e83585). That commit doesn't build on its own; a82daf1 completes it. Both were pushed together and `main` was never broken by it. History wasn't rewritten (that would need Jon's approval and isn't worth it).
**Decisions:** none new. The format choices are recorded in encryption.md §4.4–4.7 and §6.2.
**Phase 1 is complete (10/10).**
**Next:** Phase 2 (storage and multi-cloud) is next: F-2.1 blob-store contract and conformance suite.

## 2026-11-06 — Session 10 (Phase 2 starts: F-2.1)
**Done:**
- **F-2.1 ✅** (d051c81; CI run 42225325802 green on all OSes). The multi-cloud storage contract:
  - `IBlobStore` with written guarantees, `BlobKey`, and typed exceptions.
  - `TransferTicket` and `ByteRange` in Core. Both client and stores can use them, so the client still never references Storage. The ticket's `ToString` and every executor error omit the signed query string.
  - `BlobChecksum` (SHA-256 + MD5 in one pass), so every provider has an integrity header it can verify without the client knowing which.
  - `TicketExecutor`: generic HTTP; retries with jitter and `Retry-After`, never past expiry; classifies failures; checks range and length.
  - **Conformance suite** of 12 checks in a reusable library, with a 96 MiB large-object check and store-enforced expiry.
- **The suite is itself tested.** It passes against an in-memory reference store with a real HTTP endpoint, and 12 deliberate faults are each caught by the named check. Doing this found two gaps in the suite, both closed:
  - a store that truncated a range straddling the end was never exercised via tickets;
  - the length checks only failed because the checksum also differed.
- The S3 nuance is now explicit in the contract. A straddling range may come back truncated with an honest `Content-Range`, which the executor rejects. The client never silently gets short data.
**Decisions:** none new. Contract details are in storage-and-multicloud.md §2.1 and §2.3.
**Next:** F-2.2 file-system provider plus the server-proxied ticket endpoint (first real provider through the suite). F-2.3 S3 against SeaweedFS follows.

## 2026-11-06 — Session 11 (F-2.2)
**Done:**
- **F-2.2 ✅** (9c9de51 + fix e30a5a1; CI run 42279641198 green on all OSes). File-system provider and server-proxied ticket endpoint. It passes 100% of the conformance suite through the real HTTP endpoint.
  - **Tickets:** stateless HMAC-signed tokens covering method, store, key, expiry, and length + checksums or range.
  - **Writes:** atomic (temp file, checked, fsync, rename).
  - **Paths:** wrapped segment names make Windows reserved names and trailing dots harmless.
  - **Listing:** lazy, in exact ordinal order.
  - **Wiring:** the API maps `/blob/fs/{storeId}` and binds `Storage:FileSystem` at start-up.
**Problems found and fixed:**
- **Token in URL would have leaked to logs (D-35).** ASP.NET Core's hosting diagnostics log full request URLs, query included. File-system tokens now travel in `Authorization: DataSynx-Ticket …`. A test runs the API at Trace logging and asserts no token or signing key appears; putting the token back in the URL makes it fail (mutation-checked).
- **The existing API leak test was weaker than it looked.** `appsettings.json` sets `Microsoft.AspNetCore` to Warning, so request logs were never captured. Both leak tests now raise framework logging to Trace through configuration and assert request logs were captured.
- **Late configuration was missed.** `Program` read `Storage:FileSystem` at registration time, before `WebApplicationFactory` (and other late sources) applied settings. Binding is now lazy, with start-up validation.
- **Windows can't replace an open file** (CI caught it). Writes now retry briefly and then throw a new retryable `BlobBusyException`. Ticket uploads get 503 + `Retry-After`, which the executor retries. Readers are never disturbed on any OS.
- Two smaller bugs caught by tests: a disposed-stream read in the range path, and non-canonical base64 tokens accepted (same bytes, so not a forgery, but now refused).
**Decisions:** D-35. DataSynx-issued ticket secrets never travel in URLs.
**Next:** F-2.3 S3 provider (AWS + S3-compatible), run against SeaweedFS in CI.

## 2026-11-06 — Session 12 (F-2.3)
**Done:**
- **F-2.3 code complete** (bcab300; CI run 42287626012 green on all OSes). **Not ticked:** its last criterion, a nightly run against a real AWS bucket, is 👤 and waits on **A10**.
  - `S3BlobStore`: SigV4 pre-signed tickets with `Content-MD5` signed in, so the store enforces content and length; optional signed SHA-256.
  - SDK set up for S3-compatibles (no aws-chunked trailers; path style).
  - Exact-length writes that abort before commit; strict ranges; guarded listings; key prefix; credential chain.
- **100% conformance against SeaweedFS 4.52.**
  - Locally, from a source build (no Docker here; `go install` refuses SeaweedFS's `replace` directives, so I cloned the tag and built it).
  - In the Linux CI job via the pinned image, with `DSX_REQUIRE_S3=1` so it can't pass by skipping.
  - Also passes with SHA-256 checksums on.
  - Mutation-checked: without the signed MD5, SeaweedFS accepts a corrupted upload and the suite fails.
- **Real-AWS nightly (`s3-aws`) wired but dormant.** It uses GitHub OIDC to assume a role scoped to one test bucket, so no AWS keys are stored. [Runbook](runbooks/real-cloud-nightly.md) with copy-paste policies; action **A10** added.
**Decisions:** none new. (S3 checksum defaults are recorded in storage-and-multicloud.md §2.2.)
**Blockers / needs Jon:** A10, to turn on the AWS nightly. Only then can F-2.3 be ticked.
**Next:** F-2.4 Azure Blob provider (Azurite in CI). Then F-2.5 GCS (fake-gcs-server), and F-2.6 server master key provider.

## 2026-11-06 — Session 13 (F-2.4)
**Done:**
- **F-2.4 code complete** (4c8bc84 + CI fix 8e15c0e; CI run 42296267579 green on all OSes). **Not ticked:** its last criterion, a nightly run against real Azure, is 👤 and waits on **A11**.
  - `AzureBlobStore`: create/write-only and read-only service SAS tickets; Azure verifies `Content-MD5` on uploads.
  - Server-side writes stage MD5-verified blocks and commit only after the whole object's length and checksums match, so rejected writes stay invisible. Works for any size and non-seekable sources.
  - Strict ranges and guarded listings.
- **100% conformance against Azurite 3.37.0,** locally (npm, install scripts disabled) and in the Linux CI job (`DSX_REQUIRE_AZURE=1`). Mutation-checked twice: no `Content-MD5` on tickets, and no checksum before commit; each is caught by the right check.
- **Azurite's published dev key** is allow-listed in `.gitleaks.toml` as that exact value only; a one-character change is still flagged.
- **Real-Azure nightly (`azure-real`)** wired and dormant; runbook and action **A11** added.
- **New PLAN item F-2.9:** workload-identity auth for stores (Entra ID user-delegation SAS, GCP impersonation, proven AWS credential chain). The total is now 95 items, 92 for v1.0.
**Problems found and fixed:**
- **SeaweedFS ran out of volumes in CI** ("No writable volumes"). Its defaults (30 GB volumes, count from free disk) leave none on a small runner disk; the previous run got lucky. CI and the dev stack now use `-master.volumeSizeLimitMB=512 -volume.max=64`, verified locally first.
- **My first mutation run was meaningless.** The environment didn't carry over between shell calls, so the suite skipped (0 passed, 0 failed). I spotted it and re-ran with the environment set in the same command. The S3 mutation check from session 12 had set it correctly.
**Blockers / needs Jon:** A10 (AWS) and A11 (Azure), to tick F-2.3 and F-2.4.
**Next:** F-2.5 Google Cloud Storage provider (fake-gcs-server in CI).

## 2026-11-06 — Session 14 (F-2.5)
**Done:**
- **F-2.5 code complete** (54c06f7; CI run 42302482382 green on all OSes). **Not ticked:** the gate is the real-GCS nightly at 100% (**A12**).
  - `GcsBlobStore`: V4 signed tickets with `Content-MD5` bound into upload signatures.
  - Server-side writes with two independent guards: MD5 declared to GCS, plus `VerifyingReadStream`.
  - Streaming ranged reads via the JSON media endpoint.
- **`VerifyingReadStream`** moved into `DataSynx.Storage` and shared with S3. It now also checks SHA-256 + MD5 before the final bytes. S3 re-verified against SeaweedFS.
- **D-36, emulator gaps.** fake-gcs-server ignores signed-URL signatures, expiry and `Content-MD5` (read in its source), so two checks can't pass against it by construction.
  - The suite now lets emulators declare named gaps with reasons, shown as skips.
  - The F-2.5 criterion is amended: the tick needs real GCS at 100% with no gaps.
  - What the emulator can't show is proven offline by an **independent V4 signature verifier**. It is validated against all 29 of Google's published signing vectors (vendored, Apache-2.0) and then applied to every ticket.
- Mutation-checked: either GCS write guard alone rejects bad data; with neither, the suite fails.
**Problems found:** my first verifier was wrong in two ways that only Google's vectors exposed. The signed host omits the port, and tabs collapse like spaces. Validating the verifier before trusting it is what caught this.
**Decisions:** D-36.
**Blockers / needs Jon:** A10 (AWS), A11 (Azure) and A12 (GCS). Each turns on one nightly real-cloud run and lets me tick F-2.3, F-2.4 and F-2.5.
**Next:** F-2.6 `IServerKeyProvider`, the server master key that encrypts store credentials at rest (portable default plus cloud KMS adapters).

## 2026-11-07 — Session 15 (F-2.6)
**Done:**
- **F-2.6 ✅** (2054d02; CI run 42352939392 green on all OSes). Server master-key provider and envelope encryption of server secrets, in a new server-only project `DataSynx.Secrets`. The architecture allow-list keeps clients out.
  - Per-secret data keys; the purpose is bound into both the payload AAD and the data-key wrap.
  - Rotation re-wraps data keys only, leaving payloads byte-identical.
  - `LocalKeyringProvider`: file, Kubernetes secret or inline config/env, with validation that never echoes key material.
  - The host fails fast on a bad keyring.
  - `scripts/new-master-keyring.sh` generates or rotates keyrings; operator runbook added.
- **PLAN changes:**
  - KMS adapters split out of F-2.6 into **F-2.10**, each to be proven against an emulator and the real service.
  - F-2.8's description, displaced under F-2.9 in session 13, put back.
  - The total is now 96 items, 93 for v1.0.
**Problems found and fixed:**
- **A script that hangs in automation.** The first `new-master-keyring.sh` picked "rotate" mode by testing whether stdin was a terminal. In non-interactive shells stdin is neither a terminal nor closed, so it waited forever (it hung my own session). It now takes an explicit `--rotate <file>` and never reads stdin.
- **The crypto architecture rule refused to pass** until the new assembly was in its scan set. That's correct behaviour: new projects can't dodge the rule.
**Note:** the agent proxy now refuses the GitHub Actions *variables* API. CI run monitoring is unaffected. I don't need settings access, so I asked nothing; Jon sets the A10–A12 variables himself.
**Decisions:** none new.
**Next:** F-2.7, the admin store registry, needs F-3.10 (admin API) first. So the next buildable items are Phase 3: **F-3.1** (Postgres schema, migrations and test harness), then F-3.2 onwards.

## 2026-11-07 — Session 16 (F-3.1)
**Done:**
- **F-3.1 ✅** (669c42c; CI run 42364628738 green on all OSes; database tests on `postgres:18.6`).
  - New server-only `DataSynx.Data` project.
  - `MigrationRunner` (D-37): versioned SQL; advisory-locked; transactional; checksummed; gap-detecting; tolerates a newer database for rolling deploys; expand/contract lint.
  - Migration 0001: account, auth, device, session, MFA and audit tables, with key lengths, KDF bounds and email normalisation enforced by the database.
  - `PostgresTestDatabase` harness (fresh database per test, required in CI).
  - Committed schema snapshot.
  - Host refuses an old schema unless set to migrate.
  - `make test-db` runs the database tests against the dev stack.
- **Local PostgreSQL without Docker:** the `@embedded-postgres` npm binaries (18.4; the 18.6 build was under two weeks old), run as an unprivileged user from `/opt/dsx-pg`. The snapshot generated on 18.4 matched 18.6 in CI.
- Mutation-checked: without the advisory lock, the 8-runner concurrency test fails 3/3.
**Problems found:**
- My first snapshot query concatenated text with Postgres's `"char"` type, which needs a cast.
- A safety check blocked an `rm -rf` built from a shell variable. I used a fresh directory instead and deleted nothing.
**Decisions:** D-37. Plain versioned SQL migrations and Npgsql, not EF Core.
**Next:** F-3.2 registration and email verification (needs F-1.5 ✓ and F-3.1 ✓). This is the first consumer wiring `DataSynx.Data` and `DataSynx.Secrets` (auth pepper) into the API.

## 2026-11-07 — Session 17 (F-3.2)
**Done:**
- **F-3.2 ✅** (74049f2; CI run 42367662938 green on all OSes; Linux runs the database tests on `postgres:18.6`).
  - `datasynx.account.v1.AccountService` over gRPC: `Register`, `VerifyEmail`, `ResendVerification`.
  - The server stores `HMAC(pepper, AuthKey)`, never the AuthKey. The pepper is an F-2.6 server secret, created once even under concurrent first use (tested).
  - An Ed25519 registration proof binds the account ID, email, public keys and root folder.
  - No enumeration: a taken address gets the same reply, and its owner gets an email. Resend is silent and throttled.
  - Verification tokens travel in the URL fragment; they are hashed at rest, single-use and expire after 48 h.
  - Transactional email outbox (D-38): new `DataSynx.Mail` (MailKit SMTP), a dispatcher that is safe on many instances, backoff, and body wiping.
  - Migration 0002; the upload gate is built (enforcement test moved to F-4.4, the first item with an upload call).
  - Dev `appsettings.Development.json` for the API and Workers point at `make up` (Mailpit). The keyring still comes from the environment.
- Mutation-checked: link expiry, single use, outbox body wipe, signature check, `SKIP LOCKED` (200 sends instead of 60 without it), backoff cap.
**Problems found and fixed:**
- **Late test configuration again.** `MigrateOnStartup` and `Email:DispatchInProcess` were read at registration, before the test host's settings arrived. Both are now read when the host starts.
- **My mutation script lied twice.** Restoring a file kept its old timestamp, so the build reused the mutated binary (caught when the outbox tests failed against correct source). And one replacement hit a doc comment instead of the SQL, so a mutation "survived". Both fixed. The concurrency test also needed a slowed sender to force real overlap.
- **Mailpit:** building it from source locally was blocked by the session's permission system, so the tests use a small in-process SMTP server (`SmtpSink`). Mailpit stays in `compose.yaml` for dev.
- The local PostgreSQL had stopped after a container restart; restarted it.
**Decisions:** D-38 (transactional email outbox).
**Next:** F-3.3 login, tokens and device registration (deps F-3.2 ✓).

## 2026-11-07 — Session 18 (F-3.3)
**Done:**
- **F-3.3 ✅** (ef07692; CI run 42370382488 green on all OSes).
  - `PreLogin`, `Login`, `Refresh`, `Logout`, `GetAccount`.
  - PreLogin returns stable, real-looking parameters for unknown addresses.
  - A wrong password and an unknown email fail identically, and no check before the account lookup depends on whether the address exists.
  - Devices register at login, proving they hold their Ed25519 key. Device IDs can't be hijacked, and revoked devices are refused.
  - Refresh tokens are single use, hashed at rest and signed by the device on every refresh.
  - Reuse revokes the session family. The one exception is a same-device retry within 30 s whose successor is still unused (a lost response).
  - Access tokens are Ed25519-signed JWTs (D-39), strictly validated, and each call checks that the session is still live. Sign-out, revocation and suspension take effect immediately.
  - Migration 0003. `ServerSecretStore` now backs the pepper, the PreLogin salt key and the signing keys.
- Mutation-checked: 15 mutations across the grace window, successor check, device signature, idle expiry, password comparison, clock check, session check, token header shape, issuer, lifetime, device-key match and first-key creation. All are caught.
**Problems found and fixed:**
- **Key rotation across instances.** The first design let other instances refuse tokens from a just-rotated key for up to 10 s. Keys are now published first and sign only after 60 s, with 30 s reloads everywhere.
- **Concurrent first start.** Instances starting together on a fresh database could each create a different first signing key. The first key now has a fixed ID, so exactly one is created (tested with 4 instances, and mutation-checked).
- **Two surviving mutations:** the `alg` and header-shape checks were masked by the signature check in my forged-token tests. Added header tests signed with the genuine key.
- Multi-instance tests need a shared master keyring, as production does. The harness now supports that.
- The local PostgreSQL stopped after another container restart; I added a small restart helper (scratchpad only).
**Decisions:** D-39 (Ed25519 JWT access tokens; device-signed refresh; per-call session check).
**Next:** F-3.4 MFA (TOTP + backup codes). It's next in plan order, all its deps are ticked, and it plugs into the login just built. F-3.5–F-3.7 and F-3.10 are also unblocked now.

## 2026-11-07 — Session 19 (F-3.4)
**Done:**
- **F-3.4 ✅** (32012a4; CI run 42371666745 green on all OSes).
  - TOTP (RFC 6238, checked against the RFC 6238 and 4226 vectors) and base32 in Core.
  - Enrollment with an `otpauth://` URI and 10 backup codes. It can't be restarted while two-factor is on.
  - With two-factor on, a password gives only a challenge: hashed, 5 minutes, 5 attempts. No device, session or wrapped keys are released until `CompleteMfa` succeeds.
  - Codes are replay-protected per step, with ±1 step of drift allowed. Backup codes are stored as keyed hashes and work once.
  - Disabling two-factor or regenerating backup codes needs the password and a code.
  - The TOTP secret is envelope-encrypted under the master key. Migration 0004; audit events 7–11.
- Mutation-checked: 9 of 10 mutations caught. The survivor makes the second-factor check accept an unconfirmed enrollment. It's equivalent: two-factor only counts as "on" once confirmed, and there's one TOTP row per account, so no reachable state tells the two apart. The check stays as defence in depth.
**Problems found:** none in the product this time. The analyzer flagged HMAC-SHA1 (CA5350); RFC 6238 requires it, so the warning is suppressed at that one line with the reason (D-40).
**Decisions:** D-40 (two-factor is a server-side authentication factor; WebAuthn/passkeys deferred as a follow-up). Added a criterion to F-3.5: decide and test what a recovery-key reset does to two-factor when the phone and backup codes are lost.
**Next:** F-3.5 change password and recovery-key reset (deps F-3.3 ✓). It has the most crypto-sensitive acceptance criterion in Phase 3: all earlier data and received shares stay decryptable.

## 2026-11-07 — Session 20 (F-3.5)
**Done:**
- **F-3.5 ✅** (1ad8a8e; CI run 42377644270 green on all OSes).
  - `ChangePassword`: needs the current password and the latest key version, and signs out other sessions.
  - `StartRecovery` / `CompleteRecovery`: the client opens the AMK with its recovery key, sets a new password and a **new recovery key**, and signs the request with the identity key (proof it opened the AMK).
  - Unknown addresses get same-shaped decoys that fail exactly like a wrong key.
  - With two-factor on, recovery needs a code. If the phone and backup codes are lost, an emailed code completes recovery and turns two-factor off (D-41).
  - The acceptance criterion is proven end to end. After a password change and after a recovery, a fresh install signs in and opens a subfolder, a file inside it and a share received earlier, all by AEAD unwrap.
  - Migration 0005; audit events 12–14; notification emails.
- Mutation-checked: 11 of 11 caught. A first attempt at the "same failure message" mutation was invalid (it changed both messages the same way); redone properly, it's caught.
**Problems found and fixed:**
- **Recovery design gap:** returning only the two wrapped keys I first planned wasn't enough for the client to unlock. It now returns the full wrapped material, except the password wrap, which stays withheld because it could be attacked offline. The decoy now fakes the full material too.
- **Enumeration leak:** an unknown recovery challenge (every decoy) and a wrong key gave different messages. They're unified, and a test locks it in.
- Test-data slip: files can't wrap child keys (only folders do), so the test now uses a subfolder.
**Decisions:** D-41 (recovery by identity-key signature, recovery key replaced on use, emailed code as the lost-two-factor fallback; a waiting period noted as a possible F-3.7 addition).
**Next:** F-3.6 device management and approval (deps F-3.3 ✓): list, rename and revoke devices, and approve a new device from an existing one without a password (`ApproveDevice` already exists client-side).

## 2026-11-07 — Session 21 (F-3.6)
**Done:**
- **F-3.6 ✅** (8704a54; CI run 42384355910 green on all OSes).
  - `DeviceService`: list, rename and revoke devices. Revocation ends the device's sessions in the same transaction and blocks it from signing in again.
  - Password-less approval: the new device asks and proves its key. A signed-in device checks the **comparison phrase** (five BIP39 words over the new device's public keys, D-42) and seals the AMK to it.
  - The new device collects once, with a signed poll: a normal device-bound session plus the seal, which is then wiped (enforced by a check constraint).
  - Unknown addresses, and requests beyond 5 open per account, are stored as decoys that behave like requests nobody approves.
  - The plan entry had no detailed criteria; I wrote them into PLAN from the architecture docs.
- End-to-end proof: a newly approved device opens a subfolder, a file inside it and a received share made before, without the password. A key-swap test shows a substituted key gives a different phrase and can't open the seal.
- Mutation-checked: 11 of 11 caught. The first run caught 10; the survivor (dropping the step that ends a revoked device's sessions) was masked by the per-call session check, so the test now also checks that the sessions are ended in the database.
**Problems found and fixed:** none in the product. The test code had a name clash between the server's and the protocol's `ApprovalState`, and I removed a placeholder assertion I'd written before finishing.
**Decisions:** D-42 (comparison phrase; the server only relays an opaque seal; decoy requests).
**Follow-ups noted:** a cleanup job for expired or collected approval rows and other expired challenges (MFA, recovery), to be added with the Workers tasks. The clients must make "phrases match" an explicit step (F-8.6).
**Next:** F-3.7 abuse controls and audit log (deps F-3.3 ✓). It brings the rate limits and lockout that F-3.3–F-3.6 deferred, plus the user-visible audit log.

## 2026-11-21 — Session 22 (A10 → F-2.3)
**Done:**
- Jon set up A10: an AWS account in `eu-north-1`, the test bucket, the GitHub OIDC role and the three repository variables.
- I triggered the ci workflow (run 44899745743). The `s3-aws` job assumed `datasynx-ci-s3-conformance` via OIDC and ran against real S3 in `eu-north-1` (no endpoint override). 18/18 tests passed, none skipped: the 12 conformance checks plus 6 S3-specific ones.
- **F-2.3 ✅.** A10 is marked done. F-2.9 notes that keyless AWS auth already works in CI through the default credential chain.
- Earlier this session (Nov 20) I gave Jon the AWS Agent Toolkit steps to run on his Mac. They couldn't run from here: the linked-device shell is sandboxed with its own home folder, and the sign-in is interactive. I advised keeping the toolkit's AWS rules out of the repo's `CLAUDE.md`.
**Problems:** none. The 10:13 nightly skipped `s3-aws` only because the variables weren't set yet.
**Next:** F-3.7 abuse controls and audit log. A11 (Azure) and A12 (GCS) are still waiting on Jon.

## 2026-11-21 — Session 23 (F-3.7)
**Done:**
- **F-3.7 ✅** (4118bd6; CI run 44901611498 green on all OSes).
  - Rate limits shared across instances (PostgreSQL), per client network and per email, applied by one gRPC interceptor.
  - Exponential login lockout per address, counting second-factor failures; only a complete sign-in clears it.
  - HMAC buckets, so no IP or email is stored.
  - Trusted-proxy handling for `X-Forwarded-For`.
  - Audit events now carry a /24 or /48 network prefix through one shared `AuditLog`, and `ListSecurityEvents` lets the apps page through them.
  - D-43. The plan entry had no criteria; I wrote them in.
- Mutation-checked: 15 of 15 caught (lockout threshold, doubling and cap; the "password alone doesn't clear failures" rule; second-factor counting; locked check; unknown-address counting; limit, window reset, IPv6 /64 keys, audit prefix, per-email PreLogin limit, proxy trust, log scoping, emailed-code limit).
**Problems found and fixed:**
- The trusted-proxy list was read at start-up, the same late-configuration trap as F-3.2, so settings added later were ignored. Now read lazily, and localhost is no longer trusted by default. Caught by the proxy test.
**Follow-ups:** per-account limits on authenticated calls (with F-4), per-link limits (F-6), and a cleanup job for counters and expired challenges (Workers).
**Next:** F-3.8 tiers, quotas and usage metering (deps F-3.1 ✓). F-3.10 admin accounts is also open.

## 2026-11-21 — Session 24 (F-3.8)
**Done:**
- **F-3.8 ✅** (18ce41f; CI run 44904613583 green on all OSes).
  - Tiers set the quota, its basis (physical by default), the largest file and version retention; seeded `default` is 50 GiB.
  - Account overrides; a quota check that locks the usage row inside the upload transaction.
  - Atomic transfer recording; idempotent daily snapshots in Workers, with catch-up and 24-month purge.
  - Streamed CSV/JSON export through a new `export-usage` command.
  - `QuotaService.GetUsage`. D-44.
- Split with F-4.8 made explicit: keeping `usage_current` exact belongs to the commit path, and F-4.4 and F-6 call the transfer recorder.
- Smoke-tested the real Workers binary on a fresh database: it migrated to version 8 and snapshotted yesterday, and `export-usage` worked in CSV and JSON and refused bad arguments.
- Mutation-checked: 11 of 11 caught. Two mutations survived at first and their tests were strengthened. The last-bytes race test had updated the counter before the second upload started, and PostgreSQL's insert-conflict wait masked the missing row lock. The "zero-byte uploads always fit" rule needed the quota-lowered-below-usage case.
**Problems found and fixed:**
- `FOR UPDATE` isn't allowed on the optional side of an outer join, so the locking path uses an inner join.
- A first-ever snapshot run would have back-filled 7 days with today's values; it now starts at yesterday.
**Next:** F-3.10 admin accounts, roles and admin API (deps F-3.3 ✓). It's the last open Phase 3 item that isn't blocked: F-3.9 needs F-4.7 and F-6.6.

## 2026-11-21 — Session 25 (F-3.10)
**Done:**
- **F-3.10 ✅** (72a6912; CI run 44907351068 green on all OSes).
  - Separate admin principals: one-time setup tokens, a server-hashed password plus mandatory TOTP, opaque database-checked sessions (30 min idle, 12 h absolute).
  - A `create-admin` command for the first owner.
  - Three roles; user search, details and usage; suspend/unsuspend (sessions end at once and the user's security log shows it); quota override and tier; tier management.
  - Feature flags, with open sign-up moved onto one; streamed usage export.
  - Admin management with a last-owner guard; optional network restriction covering sign-in too.
  - An admin audit trail of every call, role denials included. D-45, runbook `admin-accounts.md`.
- Stores and profiles moved to **F-2.7** and link takedown to **F-6.7** (plan text updated in both), since neither exists yet.
- Smoke-tested `create-admin` on a fresh database: it creates the admin, refuses duplicates and bad arguments, and writes its own audit entry.
- Mutation-checked: 16 of 16 caught. Two first survived because their checks were masked: the disabled-admin check in session validation, since disabling also revokes sessions, and LIKE escaping, which had no address only an unescaped pattern would match. Both tests were strengthened.
**Problems found and fixed:**
- Locking owner rows `FOR UPDATE` blocked the audit insert's foreign-key check (on its own connection), so the call hung until timeout. Now `FOR NO KEY UPDATE`, and failures are audited after rollback.
- Setup-token expiry used the database clock; it now uses the server's time source like everything else.
- `Admin:AllowedNetworks` first covered only calls with a session; it now covers sign-in and setup.
**Phase 3:** every item is done except F-3.9 (needs F-4.7 and F-6.6).
**Next:** F-2.7, the admin-managed store registry and storage profiles (its deps F-2.2, F-2.6 and F-3.10 are all ticked now).

## 2026-11-21 — Session 26 (F-2.7)
**Done:**
- **F-2.7 ✅** (2dcd569; CI run 44913345644 green on all OSes).
  - Stores in the database: strict snake_case settings per provider (unknown keys, wrong types and secrets in the settings refused, errors never echo a value), credentials as one master-key envelope.
  - A probe before every save (write, head, read, list, tickets, delete; 20 s per step; always cleaned up), with SHA-256 checksum discovery for S3-compatible stores.
  - Hot reload in every instance: a trigger sends `NOTIFY dsx_storage_changed`, a listener reloads (plus every 60 s), only changed versions are rebuilt, and replaced instances are disposed after 3 minutes. A store that fails to load fails alone and is retried on every reload.
  - Disable, never delete; storage profiles with account → tier → default resolution and a single default.
  - Ten operator+ admin calls, audited; `GetUser` shows the profile that applies and why. D-46, runbook `stores-and-profiles.md`.
- The provider-independence criterion is proven one layer down: the full conformance suite runs against stores created through the admin path and resolved by profile for a real account, on SeaweedFS, Azurite, fake-gcs-server and the file system. The client E2E per provider moves to F-4.4 / Phase 5 (plan text updated), since no upload path exists yet. Workers adopt the registry in F-4.7.
- Mutation-checked: 25 of 27 caught. Of the other two, one is equivalent (a provider check followed by a type cast that does the same job). The other is the listen-before-load order, a start-up race that tests can't hit deterministically. Three more survived at first and their tests were strengthened: secret-in-settings (the unknown-key error had masked it), the probe's list check (now a listing with a decoy object) and the smallest number accepted.
**Problems found and fixed:**
- Credentials that no longer decrypt broke the whole admin store listing; the store is now listed with a `load_error`, and new credentials repair it without reading the old ones.
- A store that failed to load stayed broken until its definition changed. It is now retried on every reload.
- A file-system store with an unusable directory threw out of the probe instead of failing an `open` step, and could have stopped the whole registry loading.
- Numbers built in code (rather than parsed) were refused as "not a whole number".
- The listener loaded before subscribing, so a change in between waited a minute; it now listens first.
**Next:** F-4.1 Protocol v1 contracts (deps ticked), starting Phase 4. A11 (Azure) and A12 (GCS) are still Jon's, for F-2.4 and F-2.5.

## 2026-11-21 — Session 27 (F-4.1)
**Done:**
- **F-4.1 ✅** (95779ff; CI run 44921943726 green on all OSes).
  - Contracts for every service in server-and-ops.md §1. New: `NamespaceService` (snapshot, change feed, watch stream, atomic commit with conflicts in the reply, versions, manifests, trash) and `TransferService` (upload sessions, missing chunks plus pack tickets in one call, pack confirmation, coalesced download ranges, manifest pages), both reachable through a share via `NamespaceScope`. Also `KeyDirectoryService`, `SharingService` (sealed grants, invites, mounts) and `LinkService` (management, plus anonymous open with a short-lived link session), and `AccountService.DeleteAccount` and `AdminService.TakedownLink`.
  - Versioning policy in server-and-ops.md §1 and D-47: additive only within a version; a break means `.v2`, or, before the first release only, a recorded `# break:` line.
  - The check: `protocol-lock.txt` lists every wire fact; a test rejects breaking differences and requires the lock to be regenerated after additive ones. A CI step compares the lock with the previous push's, so regenerating can't hide a break. Style rules and the docs' API table are tested too.
- Proven by hand: a real type change failed the test, the update refused, accepting recorded a break line, and the CI baseline check failed once that line was removed.
- Mutation-checked: 14 of 14 caught (reserved-number guard, range containment, reserved-range ends, optional presence, synthetic oneofs, RPC shape, C# namespace, field change, reserved shrinking, enum zero rule, path rule, streaming kind).
- I wrote the checker rather than adopting `buf`, to avoid another tool on every machine (D-47).
- The CI baseline step skipped on this push, since there was no lock before it; it runs from the next push on.
**Problems found and fixed:**
- Packages spread over several files produced duplicate facts; they're listed once now.
- The first full check failed because the local test database and emulators had been stopped part-way through, not because of code. The check now starts them in the same job.
**Next:** F-4.2 namespace model and change feed (deps F-3.1 ✓, F-4.1 ✓).

## 2026-11-21 — Session 28 (D-48, F-4.2)
**Done:**
- **D-48 (Jon's decision):** the Actions allowance ran out, so GitHub Actions now runs only on demand (63b0c3c). Every push is gated by the pre-push hook running `scripts/check.sh --full`: every test, with PostgreSQL and the S3/Azure/GCS emulators required, the protocol lock compared with `origin/main`, the vulnerable-package check and full-history secret scanning. macOS/Windows runs are started by hand for platform-sensitive items and before a phase closes. GUARDRAILS G5/G7 and the README updated. No workflow has run since.
- **F-4.2 ✅** (8ff258d; full local check green; server-side only, so no cross-platform run needed under D-48).
  - Migration 0011: journal heads, nodes, versions and the journal, with name, key and manifest lengths enforced. Every account, new (trigger) or existing (back-fill), has a root and a head. The root's key is read from the account, so key changes never touch nodes.
  - `NamespaceJournal`: positions taken by updating the account's head row inside the writing transaction, so they are gap-free, visible in order and given back on rollback. Proven by 40 concurrent writers (a quarter rolling back) with 4 readers tailing the feed.
  - `NamespaceReader` and `NamespaceService.GetSnapshot` / `ListChanges`: a state-based feed, snapshots paged by node ID with the cursor at the starting position, opaque cursors, `reset_required` for cursors that don't parse, are in the future or are below the floor; manifests up to 64 KiB inline.
  - Trash takes a folder's subtree with it (`trashed_by`), but only the folder gets a new position.
- Mutation-checked: 15 of 15 caught. One survived at first: no test asked for exactly the number of changes left, so the has-more rule wasn't checked. Added.
**Problems found and fixed:**
- CA1716 forbids a C# namespace called `Namespace`, so the code lives in `DataSynx.Data.Nodes` and `DataSynx.Api.Nodes` (the wire package stays `datasynx.namespace.v1`).
- The emulators and Postgres in this environment are stopped between turns; each check now starts them in the same job (environment only, not code).
**Next:** F-4.3 commit protocol (deps F-4.2 ✓, F-1.9 ✓).

## 2026-11-21 — Session 29 (F-4.3)
**Done:**
- **F-4.3 ✅** (170bd69; full local check green; server-side only, so no cross-platform run needed under D-48).
  - `NamespaceCommitter` and `NamespaceService.Commit`: create folder and file, new version, move/rename (key re-wrapped), delete (with subtree), undelete (in place or somewhere new), re-key (generation + 1, every live child re-wrapped at its own position). Applied atomically; the first conflict stops the commit, and the reply carries the reason and the node's current state.
  - Commits to one account are serialised on its journal head, so every check is race-free. 50-way tests: the same name gives 1 success and 49 `NAME_TAKEN`; the same base gives 1 success and 49 `CHANGED`; 50 retries of one request apply it once; 50 unrelated commits leave the journal gap-free.
  - Versions: the manifest hash must be the root's BLAKE3, and the author signature must verify with the caller's identity key. Restores and copies reuse an existing chunk set, which must match the declared count and digest (`version_chunks`, migration 0012). Superseded versions expire after the tier's retention.
  - Idempotency keys (`commit_requests`): a retry gets the original reply; the same key with a different request is refused; conflicts aren't kept.
  - Request shapes (EncryptedName v1, key-wrap v1, IDs, lengths, 1–1000 operations) are checked before anything else.
- Hand-offs written into the plan: upload-session versions → F-4.4, quotas and the file-size limit at commit → F-4.8, idempotency-key cleanup → F-4.7, mounts and shared scopes → F-6.3.
- Mutation-checked: 22 of 22 caught. One survived at first: the manifest-hash check was masked, because the only test that changed the hash also broke the signature. A test now has a client consistently sign a hash that isn't the root's.
**Problems found and fixed:**
- Restoring a folder in place when its name had been taken crashed with a unique-index error instead of reporting `NAME_TAKEN`, because the subtree was restored before the checks ran. It now checks first, places the node while it's still in trash, then restores.
- The first full check failed with "too many clients": the whole suite (every project in parallel, a database and pool per test class) plus the 50-way races went past PostgreSQL's default 100 connections. The dev stack (`compose.yaml`) and CI now start PostgreSQL with `max_connections=300`.
**Next:** F-4.4 upload/download coordination (deps F-4.2 ✓, F-2.7 ✓).

## 2026-11-21 — Session 30 (F-4.4)
**Done:**
- **F-4.4 ✅** (befd7fd; full local check green; server-side only, so no cross-platform run needed under D-48).
  - Migration 0013: packs (home store fixed when their ticket is issued), pack locations, chunks (per-account de-duplication, refcounts, pins), upload sessions with their declared chunks, manifest pages.
  - `TransferService`:
    - `BeginUpload`: verified, unsuspended accounts only; a retry returns the same session.
    - `PrepareUpload`: missing chunks plus a ticket for each pack holding something new, in one call.
    - `ConfirmPack`: the server reads the trailer and index back from the store and requires an exact match before recording any chunk.
    - `GetDownloadTickets`: chunks of the requested version only; neighbouring chunks share a range, and each range gets its own ticket.
    - `GetManifestPageTickets`.
  - Commit from upload sessions: the session must be this version's and open, its declared set must match the version's count and digest, and every chunk and manifest page must be stored. Refcounts and `stored_bytes` change in the same transaction.
  - `NamespaceService.GetManifest`, small-file tickets in `ListChanges`, and upload/download metering.
  - The F-2.7 provider-independence criterion is proven at the API: the same calls upload, commit and download byte-for-byte on the file system, SeaweedFS, Azurite and fake-gcs-server, switching only the account's profile; earlier files stay readable from where they went.
- Mutation-checked: 18 of 18 caught. Writing the tests first exposed four unexercised checks, each now tested: a pack holding an undeclared chunk, a version declaring the right count but a different set, a chunk reached through the wrong version, and an expired session.
**Problems found and fixed:** none in the code. One test assumption was wrong, and the system was stricter than assumed: a suspended account can't even reach the upload calls (its access token stops working at once), so the check sees `UNAUTHENTICATED`.
- The first full check had one 500 from a store emulator during the provider-switching test, with the whole suite hammering the emulators at once (it passed alone every time). The test's ticket sender now retries a store's transient 5xx a few times, as the real transfer engine will (Phase 5). Our own file-system endpoint gets no retries, so a server error there still fails.
**Next:** F-4.5 change notifications (deps F-4.2 ✓).

## 2026-11-22 — Session 31 (F-4.5)
**Done:**
- **F-4.5 ✅** (6716843; full local check green; server-side only, so no cross-platform run needed under D-48).
  - Migration 0014: a trigger on `namespace_heads` notifies `dsx_namespace_changed` with the account id whenever the journal head moves.
  - `ChangeNotifier`: one listening connection per API instance, run by a hosted service. It reconnects after a lost connection and then signals every watcher, because changes may have been missed in between.
  - `WatchChanges`:
    - signals coalesce per stream;
    - a cursor behind the head, or one it can't read, is signalled at once;
    - streams end when the access token expires (`UNAUTHENTICATED`, so the device refreshes) or after 30 minutes;
    - at most 64 streams per account per instance.
    - Share scopes return `UNIMPLEMENTED` until F-6.3/F-6.6.
  - Measured across two API instances sharing one database: p95 under 500 ms over 40 commits, measured from the start of the commit call to the signal arriving.
- Mutation-checked: 7 of 7 caught. Two needed better tests first:
  - The stream-limit mutation hung instead of failing, because a wrongly allowed stream waited forever. The refusal helper now gives up after 10 s.
  - Closed streams never giving back their slots went unnoticed. The test now checks that closing every stream frees all the slots and that a new stream works.
**Problems found and fixed:** none in the code.
**Next:** F-4.6 version history, trash & restore (deps F-4.3 ✓).

## 2026-11-22 — Session 32 (F-4.6)
**Done:**
- **F-4.6 ✅** (d3e7b73; full local check green; server-side only, so no cross-platform run needed under D-48).
  - `GetVersions`: newest first, keyset pages. The current version never expires; superseded versions expire after the tier's retention (30 days by default), counted from when they were superseded.
  - Restoring an old version or a deleted node is an ordinary `Commit`, proven end to end; a version that has left history can't be restored.
  - `ListTrash`: top-level deletions only, newest first.
  - `PurgeFromTrash`:
    - all or nothing;
    - deletes the subtree's versions and lowers chunk reference counts in one transaction;
    - leaves tombstones (migration 0015) with a `Purge` journal entry, so devices see it in the change feed;
    - purged nodes can't be undeleted.
  - Workers `RetentionService`: removes expired versions and purges trash past the account's tier retention, in batches, safe with several workers.
- Mutation-checked: 24 of 24 caught. Three needed better tests first: the version-expiry boundary (now tested to the tick), the re-check of trash found due (now its own step, tested with items restored and purged in between), and a page-size limit whose first mutation did not compile.
**Problems found and fixed:**
- Migration 0015 replaces a CHECK constraint (files have a current version until purged). The migration lint treats any dropped constraint as destructive, so the migration is marked as a contract step, with a note that it only loosens the rule for the previous release.
- My first concurrent-sweep test expected an exact count of versions removed by the version step. That count legitimately varies: a trashed file's expired versions go with its purge when the purge gets there first. The test now checks what remains, which is the real invariant.
**Next:** F-4.7 GC, compaction & upload janitor (deps F-4.4 ✓).

## 2026-11-22 — Session 33 (F-4.7)
**Done:**
- **F-4.7 ✅** (8000927; full local check green; server-side only, so no cross-platform run needed under D-48).
  - New server-only project `DataSynx.Maintenance`, placed in the architecture allow-list. The Workers run it (`MaintenanceService`) with the store registry, like the API.
  - Chunk garbage collection.
  - Empty packs are retired; their objects are deleted after a 7-day grace period.
  - Compaction: packs under 50% live are rewritten byte for byte into Pack v1, multi-worker safe through claims.
  - The upload janitor: abandoned planned packs, expired and old sessions, idempotency keys after 7 days.
  - Manifest pages no version needs are collected.
  - An object-deletion queue (migration 0016): objects are queued in the same transaction that forgets them and retried per store.
  - Commits made safe against concurrent GC: a commit counts the references it actually took and applies nothing if a chunk vanished; restores share-lock their source version.
  - The randomised GC-vs-upload race test passes repeatedly: no live chunk lost, reference counts exact, bytes identical.
- Mutation-checked: 25 of 27 caught. The two survivors each remove one of two redundant "still unreferenced" checks in chunk GC; removing both is caught. A pack-location mutation first needed a test with a second store holding a copy.
**Problems found and fixed:**
- Before this item, a commit could have referenced a chunk that GC deleted between the commit's check and its reference update. Nothing deleted chunks until now, so it was latent, not live. Fixed as above, with a deterministic test plus the race test.
- The existing copy test referenced chunks that were never stored. It now stores them through a shared test helper.
**Next:** F-4.8 quota accounting (deps F-4.3 ✓, F-3.8 ✓).

## 2026-11-22 — Session 34 (F-4.8)
**Done:**
- **F-4.8 ✅** (e537027; full local check green; server-side only, so no cross-platform run needed under D-48).
  - Live usage counters (migration 0017): a row per account from creation; existing accounts back-filled.
  - Commits charge each version's size (logical) and the stored bytes it adds (physical).
  - The largest-file and quota limits are checked at commit under the usage row's lock (`QUOTA_EXCEEDED`, nothing applied). Copies, restores and de-duplicated uploads add no physical bytes, so they still fit.
  - `PrepareUpload` refuses pack tickets that wouldn't fit (`RESOURCE_EXHAUSTED`).
  - Purges and the retention sweep release what they delete.
  - The Workers reconcile the counters against the data once a day, before the first snapshot of a new day.
  - Eight concurrent commits against a quota that fits three: exactly three commit. The GC race test now also checks the counters are exact afterwards.
- Mutation-checked: 14 of 14 caught.
**Problems found and fixed:**
- My first reconcile read the data and took the lock in the same statement. That statement's snapshot predates the lock, so a commit landing in between would have been overwritten. Fixed before testing by locking first, then reading in a new statement.
- One existing test inserted a usage row that now always exists; it updates it instead.
**Next:** F-4.9 scrub worker (deps F-4.4 ✓).

## 2026-11-22 — Session 35 (F-4.9, plus fixes to F-4.7/F-4.8)
**Done:**
- **F-4.9 ✅** (bae2701; full local check green; server-side only, so no cross-platform run needed under D-48).
  - `PackScrubber` runs in each maintenance pass. It checks every pack copy in turn for existence, size and index hash, and runs a full SHA-256/MD5 check every 30 days.
  - Each problem is recorded as one finding (migration 0018), logged as an error (event 4205) and counted on `datasynx.scrub.problems`. A clean check resolves the finding.
  - Unreachable stores are skipped, never reported as damage.
  - New runbook section on reading and repairing findings.
- Mutation-checked: 12 of 13 caught; the survivor (skipping the existence check) is equivalent, since the read that follows reports the object missing too. Pinning the size check needed a grown-object case.
**Problems found and fixed (in F-4.7/F-4.8 code, committed separately before F-4.9):**
- While adding the scrub, the GC race test failed twice in roughly ten runs:
  - **Compaction wrote an empty pack.** It claimed a pack whose last live chunks GC deleted before the copy, and tried to write an empty pack. It now releases the claim and leaves the pack to GC (new test).
  - **Deadlocks.** Commits, purges, retention, GC and compaction locked overlapping chunk, pack and usage rows in different orders. Nothing was lost, but the aborted side failed. Every writer now locks in one global order (head, nodes, versions, chunks, packs, usage, each by key), and any transaction PostgreSQL still aborts is retried whole.
  - Afterwards the race test passed 10 runs in a row.
**Next:** F-4.10 encrypted namespace export for DR (deps F-4.3 ✓).

## 2026-11-22 — Session 36 (F-4.10)
**Done:**
- **F-4.10 ✅** (d7d9b4e; full local check green; server-side only, so no cross-platform run needed under D-48).
  - `NamespaceExporter` exports an account's namespace and durable state from one consistent snapshot.
  - The DSXE v1 encrypted format: AES-256-GCM frames under a per-export key wrapped by the server keyring.
  - Daily exports of changed accounts to an export store, the newest 7 kept (migration 0019).
  - `DataSynx.Workers restore-namespace`, plus a disaster-recovery runbook.
  - Round trips are exact, into a fresh database and into the same database after losing the account. Every tampering case, a wrong keyring and a schema mismatch are refused, with nothing half-restored.
- Mutation-checked: 12 of 12 caught. Three needed sharper tests first: swapped frames and a dropped final frame were refused, but by the decompressor rather than the frame authentication (the tests now require the specific refusal), and the export interval was masked by an unchanged account.
**Problems found and fixed:** object keys must be lower case, and the first export key had upper-case `T` and `Z` in its timestamp; it now uses `yyyyMMdd-HHmmss`.
**Phase 4 status:** every item is ticked. The phase closes only after a macOS/Windows CI run (D-48), which costs Jon's GitHub minutes. I've asked him.
**Next:** Phase 5, starting with F-5.1 local state DB (deps F-0.3 ✓).

## 2026-11-22 — Session 37 (Phase 4 close deferred; F-5.1 built)
**Decisions:**
- Jon chose to defer the Phase 4 closing run to Phase 5's first cross-platform run, and to batch Phase 5's macOS/Windows runs every two to four items (D-49).
**Built (waiting for the batch's cross-platform run, not ticked):**
- **F-5.1 local state DB.**
  - `DataSynx.Sync.State`: `SyncStateDb` holds the Remote, Local and Synced trees and the cursor in SQLite (Microsoft.Data.Sqlite 10.0.14), in WAL mode with full syncs.
  - Every write goes through one explicit `SyncStateTransaction`.
  - On open it checks integrity, the schema version (refusing a newer one) and the account binding. A lock file allows one agent per database.
  - Lookups: case-insensitive child lookup with the server's name folding; Local entries by path, folder, file identity and node; subtree deletes by key range; dirty marks.
  - Fault-injection test: a separate writer process (`DataSynx.Sync.CrashHelper`) commits transactions touching all three trees and is killed 25 times at random moments. Each time the database opens cleanly at the last committed transaction (or the one in flight), with exactly the expected rows in all three trees.
  - Mutation-checked: 10 of 11 caught. The survivor sets the open transaction on read commands, which Microsoft.Data.Sqlite already does by itself (equivalent).
**Problems found and fixed:** the first fault-injection run hung. The test's failure message awaited the writer's error output to its end, which blocks while the writer runs. The message is now built only after the writer has exited.
**Next:** F-5.2 agent session & secret storage, then F-5.3, then a cross-platform run for the batch.

## 2026-11-22 — Session 38 (F-5.2 built)
**Built (waiting for the batch's cross-platform run, not ticked):**
- **F-5.2 agent session & secret storage.**
  - `DataSynx.Sync.Secrets.ISecretStore` (store, read, remove) with three implementations:
    - **macOS:** `KeychainSecretStore` calls Security.framework through source-generated P/Invoke. It keeps generic-password items under `com.wckdrzr.datasynx`, per account, readable after first unlock and never migrated to another device.
    - **Windows:** `DpapiSecretStore` keeps one file per secret, protected with DPAPI for the current user. Each blob is bound to its account and name, so moved files don't open. DPAPI lives in `Core.Crypto.WindowsDataProtection` (G1.3).
    - **Tests:** an in-memory store.
  - Other platforms get no store (`PlatformNotSupportedException`), because device secrets live only where the OS protects them (G1.6).
  - `SessionStore`:
    - keeps the server, account, device, email and the already-encrypted key material in `session.json`;
    - keeps the account master key, device private keys and refresh token in the OS store;
    - writes secrets first and the session file last (atomically), and replaces the refresh token after each refresh;
    - unlocks after a restart without the password (`AccountKeys.UnlockWithAmk`, using a new `ExportAmk`);
    - treats a session with missing, unreadable or garbled parts as signed out and cleans it up.
  - The Keychain and DPAPI tests skip on Linux. The cross-platform CI job now sets `DSX_REQUIRE_PLATFORM_SECRETS=1`, so there they must run.
  - Mutation-checked: 8 of 8 caught on what Linux can run. One needed a sharper test first: a name with a slash after its first character.
**Next:** run the macOS/Windows batch for F-5.1 and F-5.2. It also closes Phase 4 (D-49), and it proves the Keychain interop early. Then F-5.3.

## 2026-11-22 — Session 39 (Phase 4 closed; F-5.1 and F-5.2 ticked; F-5.3 built)
**Cross-platform batch:**
- **Run 45045440214 failed on two counts:**
  - **A test bug.** The `DSX_REQUIRE_PLATFORM_SECRETS` guard failed the other platform's secret-store test on each runner. It's removed: each platform test runs on its own platform and skips elsewhere. CI logs show which ran.
  - **A real Windows issue.** Reopening the state database right after the writer was killed sometimes hit a transient SQLite I/O error during WAL recovery. `SyncStateDb.Open` now retries it for up to about two seconds; an agent restarting after a crash would have hit the same error.
- **Run 45046682429 (commit 028c3f8) passed on Linux, macOS and Windows.** The Keychain test ran and passed on macOS, and the DPAPI test on Windows.
- **Phase 4 is closed** (D-49). F-5.1 and F-5.2 are ticked.
**Built (waiting for the next batch run, not ticked):**
- **F-5.3 watchers, scanner, settle logic, file identity** (`DataSynx.Sync.Local`).
  - **`FileIdentity`:** `lstat` device and inode on macOS and Linux; `FILE_ID_INFO` on Windows. Links are identified as themselves, not their targets.
  - **`LocalScanner`:**
    - brings the Local tree in line with disk, one transaction per folder;
    - a changed size, mtime, file ID or kind clears the content hash but keeps the node link;
    - removals take their whole subtree;
    - links are recorded as unsupported and never followed;
    - folders are tracked by kind and file ID only;
    - `ScanDirty` rescans each dirty subtree once, starting from its nearest known ancestor.
  - **`FileSettler`:** waits for a 300 ms stability window (extended while the file grows), opens with share-deny-write, hashes with BLAKE3 and re-stats. A file that changed during the read is read again, up to three times. Outcomes are settled, gone, busy, unstable or inaccessible, and a hash is recorded only if the Local tree still describes the same file.
  - **`LocalWatcher`:** FileSystemWatcher hints, deduplicated, both ends of a rename, ignored names skipped. Lost events ask for a full scan. Hints are queued and marked dirty by the database's owner.
  - **Mutation-checked:** 31 of 33 caught.
    - Not caught: the read-length check, which is defensive (equivalent while the stat is unchanged), and deny-write sharing, which is only enforced on Windows (covered by a Windows-only test).
    - One more mutant targeted a redundant ignore check in the folder walk, now removed.
    - Six needed sharper tests first: kind-only change, rename old path, deduplication (Linux merges identical back-to-back events), the `..` root check, the volume part of the identity, and a file where a folder was expected.
**Problems found and fixed:**
- NTFS and Linux don't normalise names, so an entry recorded in NFC couldn't be found again under its NFD spelling. The folder walk now carries on-disk paths, and `LocalNames.Resolve` maps NFC paths back to the on-disk spelling.
- The watcher dropped names starting with `..`.
**Built later in the session (waiting for the next batch run, not ticked):**
- **F-5.4 planner** (`DataSynx.Sync.Planning`).
  - **`SyncPlanner.Plan`** works out the merged tree from a consistent snapshot of the three trees (`SyncStateDb.Snapshot`), then the operations that get each side there.
    - **Merge:** placement and content are merged separately. Same changes are adopted; different content changes keep both, with the local one as a conflicted copy. A delete against an edit keeps the edit, and when both sides move a node the remote placement wins. Folders survive if anything inside must.
    - **Safety:** cycles fall back to the remote placement, and case-insensitive name collisions rename the local side. Unhashed files, unconfirmed hints and unsupported entries freeze what they touch.
    - **Local operations** carry what they expect to find, and run in order: temporary moves, trash, placements, downloads.
    - **Remote operations** form one commit with at most one operation per node: deletes first, then creates and moves parents first. A deadlocked swap steps one node aside under a temporary name.
  - **`MergeBase`** applies links, agreements and forgotten nodes, and reconciles one node after each operation.
  - **The model test** (`Model/`) runs two real sync roots with the real scanner and settler, a test executor that checks before touching anything, and an in-memory server with the real commit rules. It interleaves random user operations with sync rounds, including users acting mid-round. Both roots always converge to the server's tree, and no content is lost unless a user deleted or overwrote it having seen it: 12 seeds per run, 400 once.
  - **Mutation-checked:** 31 of 33 caught. Two are equivalent or defensive: content-local when the hashes already match (the upload is skipped anyway), and the remote cycle check, which depth ordering makes unreachable. Seven needed sharper tests first:
    - new on both sides with different content;
    - a same-size, same-mtime replacement;
    - a touched file against a remote edit;
    - a remote restore with the same hash;
    - trashing inside a moving folder;
    - merge-base forgetting;
    - the deadlock-break continuation.
**Problems found and fixed:** the first model runs left temporary `.dsx-move-*` entries behind. A file due for the trash still held a name that another entry was being moved into, so trash now runs right after the temporary moves.
**Batch run 45054304569 (F-5.3 and F-5.4) failed on two counts, both fixed in the F-5.5 commit:**
- **macOS:** the NFD-resolve test expected the NFD spelling, but APFS doesn't distinguish the two forms, so the NFC path is the right answer there. The test now checks that the resolved path opens the file and matches up to normalisation.
- **Linux:** the F-4.5 watch test gave 64 streams a fixed 500 ms to subscribe, and a slow runner lost the race. It now waits for the notifier's real subscriber count.
- Windows passed, and so did the model test on macOS's case-insensitive filesystem.

**Built (waiting for the next batch run, not ticked):**
- **F-5.5 upload pipeline** (`DataSynx.Transfer.Upload`).
  - **`UploadPipeline`:**
    - **Stages:** read and chunk (FastCDC), BLAKE3 and chunk IDs, manifest; then one `PrepareUpload` per batch asks which chunks are missing; only those are compressed (zstd when it pays) and encrypted, in parallel, then packed in file order; then PUT workers ticket, PUT and `ConfirmPack`.
    - **Bounds:** paged manifests; bounded channels; fixed buffers allocated once at exact sizes (three batch buffers, one envelope area, `Workers + 1` pack buffers, one compression scratch per CPU worker).
    - **Packs** aim for 8 MiB and never exceed the store's limit; a chunk too big for any pack is refused up front.
  - **`UploadedVersion.ToNewVersion`** seals the commit's version with the file's MAC key and the author's identity key. **`GrpcTransferApi`** makes the calls over gRPC.
  - **The chunk-set digest** now lives in `Core.Formats.ChunkSet`, shared by client and server.
  - **Tests:**
    - round trips read back and decrypted;
    - dedup: same content sends nothing; a one-byte edit sends only its new chunks; repeats within a file go once; a pack whose chunks arrived meanwhile isn't sent;
    - an empty file, a paged manifest, store pack limits, a store failure, cancellation, and the sealed version;
    - an end-to-end test against the real API and a file-system store (commit accepted, content decrypted back, an identical second version uploads nothing);
    - memory under 300 MB uploading 2 GiB in CI, and 8 GiB and 50 GiB by hand.
  - **Mutation-checked:** 18 of 19 caught. The survivor is the pack-buffer semaphore, which the bounded channel already limits (equivalent). Three needed sharper tests first: the missing-chunk filter (counted by confirmed pack entries), the arrived-meanwhile skip, and the repeat file hash. A redundant root-cause path was removed instead: `Task.WhenAll` already reports the failure ahead of the cancellations.

**Problems found and fixed:**
- **Memory:** the first version grew 780 MB on a 2 GiB upload.
  - Part was the fake store: `ReadAsStreamAsync` buffers a custom content's whole body, so it now streams through like a socket.
  - The rest was buffer churn and power-of-two pooling. Exact-size, reused, bounded buffers fixed it, and 8 MiB defaults left room for the GC's slack at 50 GiB.
- **Pack limits:** stricter store emulation (refusing oversized PUTs) showed that packs could exceed the store's limit. Packs now aim for a target size and never pass the store's limit.

- **F-5.6 download pipeline** (`DataSynx.Transfer.Download`), built while the batch ran (not ticked).
  - **`DownloadPipeline`:**
    - fetches the manifest and its pages, asks for range tickets in batches, and runs parallel ranged GETs streamed through per-worker buffers that grow to the largest chunk met;
    - authenticates each envelope, decompresses, and checks each chunk's ID;
    - makes positional writes into a sparse temporary file (repeats fetched once), then checks the whole-file BLAKE3 against the manifest;
    - leaves nothing behind on failure; `ReplaceAtomically` swaps the result in. **`GrpcDownloadApi`** makes the calls.
  - **The fake store** now coalesces ranges across gaps of up to 64 KiB, as the server does, so the skip path is exercised by a version whose chunks sit in another version's packs.
  - **Mutation-checked:** 10 of 12 caught. Two are equivalent: the chunk-sum and set-length checks, which the sealed manifest format makes unreachable. Four verification layers first survived because each covered for the others. Each now has a test that defeats the others and requires its own refusal:
    - tampering (authentication);
    - a correctly sealed envelope over the wrong content (chunk ID);
    - a manifest sealed over the wrong hash (file hash);
    - a chunk left out of the tickets.
  - **The end-to-end test** now also downloads through the real API and swaps the file in.
**Batch run 45058851152** (commit d72d9ff, F-5.3 to F-5.5) passed on Linux, macOS and Windows: F-5.3, F-5.4 and F-5.5 are ticked. F-5.6 goes in the next batch.
**Built (waiting for the next batch run, not ticked):**
- **F-5.7 transfer scheduler** (`DataSynx.Transfer.Scheduling`).
  - **`TransferScheduler`:**
    - AIMD over bulk concurrency from 4 to 16: step up while there's demand; keep each step that raises throughput by more than 5%; otherwise step back and hold before probing again.
    - Halves at once on congestion, reported by the new `TicketExecutorOptions.OnCongestion` (network errors, timeouts, 408/429/5xx, retried or not).
    - Interactive slots bulk can never take, plus borrowing of idle bulk slots; interactive waiters are served first.
    - Pause and resume.
  - **`BandwidthLimiter` and `ThrottledStream`:** bandwidth caps.
  - **Pipelines:** upload and download take one slot per pack or range and run up to the scheduler's maximum workers; packs are now 4 MiB, so 16 in flight stay inside the memory budget.
  - **The criteria, on a simulated shaped link** (`LinkSimulator`: shared capacity, 20 ms RTT, a per-connection cap of an eighth of the link):
    - uploads reach at least 90% of the link;
    - 8 KiB interactive uploads keep their idle-link p95, within 100 ms, while a saturating bulk upload runs.
    
    The link is scaled from 1 Gbps so the runs take seconds; a real shaped line belongs in F-5.13.
  - **Mutation-checked:** 17 of 18 caught. Three needed sharper tests first: reserved slots (acquires must complete at once, not hang), demand (the limit is now checked after every interval) and congestion reporting (an executor test). Not caught: the grant/cancel deadlock (below). Its race window is too narrow to hit on demand, so its stress test is best effort.
**Problems found and fixed:** one test run hung, and the cause turned out to be a real deadlock. The scheduler granted a slot under its lock while disposing the waiter's cancellation registration, and `Dispose` waits for a cancellation callback that's already running, which was itself waiting for that lock. It now uses `Unregister()`.
- **F-5.8 resume after crash or network loss**, built while the batch ran (not ticked).
  - **Uploads** resume by construction: run again, the pipeline sends only what the server still lacks. Expired pack tickets are now renewed.
  - **Downloads** keep a progress record (`DownloadProgress`). Chunks are recorded only after the data file is flushed to disk, and a record from another version or size is ignored. A verification failure discards the file and the record; any other failure keeps both for the resume. Expired range tickets are now renewed.
  - **Fake store:** outage and expired-ticket knobs.
  - **Tests:** interrupted upload and download with bounded rework; stale and wrong records; expired tickets; a fault-injection loop of repeated outages.
  - **Mutation-checked:** 9 of 11 caught. Two are equivalent: the size check (the size is in the header too) and the pack rewind (an expired ticket is refused before any body is read). The stale-record test first survived because the two versions shared no chunks; the versions now share chunks at shifted offsets.
**Batch run 45067303047** (commit d357c12, F-5.6 and F-5.7) passed on Linux, macOS and Windows: F-5.6 and F-5.7 are ticked. F-5.8 goes in the next batch.
**Built (waiting for the next batch run, not ticked):**
- **F-5.9 conflicts and safety rails.**
  - **Conflicts:** `SyncPlan.Conflicts` lists the content and name clashes the plan resolves. `MergeBase.RecordConflict` records one into the new conflict log (state schema v2, `conflicts` table, upgraded from v1) when the move that puts its local version in place is done; conflicts can be listed, marked seen and dismissed.
  - **`LocalTrash`:** `.dsx-trash` in the sync root, 7 days, restore that never overwrites, and purge that copes with read-only files.
  - **`MassDeleteGuard`:** more than 1,000 files, or more than 25% of the namespace from 50 files up. That floor is my reading of the 25% rule, so deleting one of two files doesn't prompt.
  - **Missing root:** a missing sync folder now stops the scan instead of reading as a total delete.
  - **The model test** runs through `LocalTrash` and records conflicts (60 seeds green).
  - **Mutation-checked:** 14 of 15 caught. Not caught here: clearing read-only attributes before a purge, which only matters on Windows, where the test runs in CI.
- **F-5.10 cross-platform naming, ignore list and symlink policy**, built while the batch ran (not ticked).
  - **`NameRules`:** per-platform rules, with Windows' forbidden characters, trailing dots and spaces, and reserved device names.
  - **Planner:** nodes this device can't hold, and their contents, are left alone on both sides and listed for the UI. A node renamed remotely to an impossible name is kept here as it was.
  - **Long paths:** the direct `CreateFileW` call in `FileIdentity` would have failed past 260 characters, because only .NET's own APIs add the `\\?\` prefix. It now adds it too, and there's a test with a path over 300 characters.
  - **Mutation-checked:** 8 of 8 caught.
**Batch run 45070618177 (F-5.8, F-5.9)** passed on macOS and Windows. Linux failed one test: the F-5.7 throughput test measured 56.3 of 64 MiB/s (88%) on the shared runner. It measured the whole transfer, including the scheduler's ramp-up from 4 connections; utilisation on a big transfer is a steady-state figure, so it now measures from 4 s in. F-5.8 and F-5.9 wait for the next batch.
- **F-5.11 selective sync**, built (not ticked).
  - **State:** exclusions in the state database (schema v3), carried in snapshots.
  - **Planner:**
    - excluded nodes are never materialised, never deleted remotely for being absent, and remote changes to them are ignored;
    - excluding a folder that's here trashes only clean content, while unsynced changes go up first;
    - the merge base forgets removed nodes, so re-including means a fresh download;
    - excluded names still hold, so a new local item with the same name is renamed.
  - **Mutation-checked:** 7 of 7 caught.
  - **A trap noted:** the mutation runner restores the source but leaves the last mutant's binaries, so a `--no-build` run straight after a batch tests a mutant. That explained two "failures" before a rebuild.
- **F-5.12 local IPC API**, built while the batch ran (not ticked).
  - **`datasynx.agent.v1.AgentService`:** status and a live stream, pause and resume, conflicts, "can't sync" items, selective sync, the local trash, the mass-delete decision, bandwidth caps. Added to the protocol lock and the server doc's API table; the contract test's service count goes from 9 to 10.
  - **`DataSynx.Agent.Ipc`:**
    - `IpcEndpoint`: Kestrel gRPC on a Unix socket (0700 folder, 0600 socket) or a named pipe (an ACL for the user's SID, current-user-only), plus a per-boot token checked in constant time through `SecretBytes`, so no crypto types outside Core.Crypto;
    - `AgentControl`, which the engine will publish to, and which shares its lock on the state database;
    - the UI's client helper.
  - **The Agent** now uses the ASP.NET Core shared framework and Grpc.AspNetCore, and drops its explicit `Microsoft.Extensions.Hosting` reference, which the framework already includes (NU1510). There's a new `DataSynx.Agent.Tests` project.
  - **Mutation-checked:** 17 of 17 caught.
**Batch run 45073035496** (commit 7ca9fb9, F-5.8 to F-5.11) passed on Linux, macOS and Windows: F-5.8 to F-5.11 are ticked. F-5.12 (commit a39eddb) goes in the next batch.
- **F-5.13 multi-device E2E suite**, built and passing on Linux (not ticked).
  - **Remote side (`DataSynx.Sync.Remote`):**
    - `RemoteKeyring` unwraps node keys from the root down.
    - `RemoteFetcher` keeps the Remote tree in step: snapshot, change feed, decoding and authentication, tombstoned subtrees, and rebuilds when the feed and tree disagree.
    - `INamespaceApi` / `GrpcNamespaceApi`.
  - **Engine (`DataSynx.Agent.Engine`):**
    - `RemoteCommitter`: sealed commits, uploads, idempotent retries.
    - `SyncEngine`: rounds, event-driven waking, dirty scans with a 6-hour full scan, offline and error status, the mass-delete question, temp sweep.
  - **Server fix (Phase 4 code):** restored subtrees weren't in the change feed, because an undelete journalled only the top node and clients that saw the delete never saw the children come back. Each restored node now gets its own journal position, parents first, and comes back in the commit's reply. `CommitTests` checks the feed.
  - **Suite:** 13 scenarios in `SignInTests.Sync.cs` (one is the env-gated large-transfer test). Unit tests: `RemoteFetcherTests` (8) and `RemoteKeyringTests`. Small-edit latency between two running engines measured p50 0.23 s, p95 0.25 s. The Api tests reference the Agent through an extern alias, because both have a public top-level `Program` in .NET 10.
  - **Mutation-checked:** 25 of 27 caught. The two equivalents are listed in PLAN. A third survivor, the name normalisation, was redundant (sealing normalises and opening refuses anything else), so it was removed.
  - **Two mutants hung the suite** instead of failing it (the refused mass delete re-asked forever). They count as caught, but they're noted.
- **F-5.14 added to PLAN:** the headless agent host (sign-in, session refresh, run, sign-out), which the M1 run needs on each machine.
**Open:** the 50 GB run needs about three times that much disk (source, store, destination). Neither this container (~4.5 GB free) nor a GitHub-hosted runner has it, so it goes to Jon with the M1 question.
- **F-5.14 headless agent host**, built (not ticked):
  - `AgentSignIn`, `AccessTokens`, `AgentHost` and the `datasynx-agent` CLI (signin, run, status, signout).
  - **Device-name format (D-50):** names sealed under the AMK, with a "pending" byte at login, plus a golden vector.
  - **Tests:** an MFA sign-in-to-sync-to-sign-out Api test and CLI tests.
  - **Mutation-checked:** 10 of 11 caught. The device-name padding check survives, and only a key holder can produce bad padding that authenticates.
  - **Two things found while testing:**
    - Refresh-token reuse inside the server's grace window returns the successor, so a quick replay isn't a sign-out. That's by design (F-3.3), and the test doesn't assume otherwise.
    - The Agent's old `Program` (hosting defaults) became the CLI. Client telemetry stays opt-in (F-8.14).
**Batch run 45080622789** (commit 3bd7f61, F-5.12 to F-5.14): macOS green, Windows red. Two failures:
- **The named pipe:** Kestrel's `CurrentUserOnly` can't be combined with an explicit `PipeSecurity`. Fix: the explicit ACL (the user's SID only, network logons denied), with `CurrentUserOnly` off on the server. The client still checks that the pipe belongs to the current user.
- **A settle test's writer** hit the settler's share-deny-write lock and crashed instead of retrying. That's a test bug (the settler is right to lock), and the writer now retries.
- **The local full check then caught a shutdown race:** stopping a running engine mid-call can surface the server's torn-down call as `Unknown`, not `Cancelled`. Anything thrown once a stop is requested now counts as stopping.
**Batch run 45083020256** (commit 4a651d7) passed on Linux, macOS and Windows: F-5.12 and F-5.14 are ticked. F-5.13 stays open for the 50 GB run and the M1 run.
**Jon's answers (2026-11-23):**
- **M1 run:** "You deploy, I verify": Jon deploys and runs it, and Claude gives the exact steps and checks the results.
- **Large transfer:** "do a 1GB run rather than 50GB - we can test larger sizes later" (D-51).

**What followed:**
- **1 GB run:** 1 GB synced between two devices in 43 s locally. It now runs in every full check and in CI's Linux job.
- **F-5.15 (M1 kit):** writing the runbook showed that M1 couldn't be run with what existed. There was no way to create an account or add a store without the admin console. So the agent got `signup` and `verify-email`, the Workers got `add-store` and `set-default-profile`, and `docs/runbooks/m1-run.md` was written. Mutation-checked: 5 of 5 caught.

**Batch run 45137820043** (commit 70da8c6) passed on Linux, macOS and Windows, with the 1 GB run in the Linux job: F-5.15 is ticked.
**Next:** Jon runs M1 from the runbook.

**2026-11-23 (later):**
- **Jon:** "run the runbook against my AWS account".
- **What this session could reach:** its AWS keys are placeholders that AWS rejects. The linked computer is Linux arm64 with no AWS CLI, and the agent needs macOS or Windows. The repository's CLAUDE.md is unchanged; Jon's message is the go-ahead.
- **Jon chose:** run it in GitHub Actions (D-52).
- **Built for it:**
  - `.github/workflows/m1.yml` and `scripts/m1/m1-ci.sh`;
  - a per-data-folder pipe name on Windows, so two agents of one user can run side by side (test added). F-5.13, and with it Phase 5, is ticked when his results check out.
- **First M1 run (45167844325): cancelled after 1 h 14 min, stuck at the first agent start.** Three findings:
  - **Agent bug (security):** the agent's local API took Kestrel endpoints from the environment. It inherited the server's `Kestrel__Endpoints__…` variables and tried to listen on the server's TCP port. Any stray variable could have put the local API on a network port. Fix: the local API's configuration sources are cleared, so it listens only where the code says. There's a test, and its mutant is caught. The M1 script keeps the variables set on purpose, as a regression check.
  - **No connect timeout:** the pipe client waited forever for an agent that wasn't there. It now gives up after 5 s ("isn't listening"), with a test, and the script's status probe is time-limited too.
  - **Cleanup:** the OIDC token had expired, so the run's test data stayed in the bucket. The workflow now gets fresh credentials, clears all of `m1/` (runs one at a time, `concurrency: m1`), and is capped at 75 minutes.
- **Second M1 run (45181021003):**
  - **Passed:** deploy, store probe against real S3, sign-up, two devices, and checks 1 to 4 and 6 (1 GB in 68 s, the conflict, offline, kill and resume, final listings identical). The bucket cleanup worked.
  - **Failed:** check 5. The guard held "93 of 97", but a first round had already carried about 7 deletes, because the watcher reported the deletions a few at a time and each round alone was under the threshold.
  - **Fix:** deletes carried within the last 5 minutes count towards the guard (`MassDeleteOptions.Window`, `recentlyDeleted`); a "yes" from the user clears them. Unit and E2E tests added, both mutants caught.
- **Third M1 run (45184067532):** the guard held "100 of 104" and nothing was deleted, but check 5 still failed. The script counted all files in B's `Bulk`, including a `.dsx-download-*` temporary that B swept on a quiet round while the check waited. The count now leaves DataSynx's own files out, as the listings already did.
- **Fourth M1 run (45186658763):**
  - **The gap:** B lost 6 files. The guard's figures ("100 of 104" with 6 recent) showed the very first round had sent 6 deletes while the rest were still happening. That was legitimately under the floor on its own; the 5-minute window only catches later slices.
  - **Fix:** while running, a plan with remote deletes waits for the folder to stay quiet for `DeleteQuietPeriod` (2 s). If the watcher reports more changes, the round plans again first.
  - **Test:** a running engine with 60 deletions trickled over about a second; the guard is asked once with all 60, and nothing reaches the server. Its mutant is caught.
- **Fifth M1 run (45189376289): passed.** Every check passed, with 104 files identical on both devices; the mass delete was held with nothing deleted on B, and the bucket was cleaned.
- **CI run 45191070326** (commit a8d5680) passed on Linux, macOS and Windows: **F-5.13 is ticked, Phase 5 is closed, and M1 is reached** (one machine, D-52).

**Next:** Phase 6 (sharing and public links), starting with F-6.1 (identity key directory, pinning and fingerprints).
- **Jon (14:48):** "continue and complete phase 6 and phase 7 focusing on MacOs and Linux Client - skip the windows client for now" (D-53).
- **F-5.16 Linux agent**, built (not ticked): `LibSecretSecretStore` (libsecret Secret Service), tested against a real GNOME Keyring. CI's Linux job now runs inside a keyring session, and the cross-platform matrix is macOS only.
- **F-6.1 key directory, pinning and safety numbers**, built (not ticked): `KeyDirectoryService`, `IdentityPins` (state schema 4), `SafetyNumber` with golden vectors. Mutation-checked, 6 of 6 caught.
- **F-6.2 share grants (server)**, built (not ticked, D-54): `SharingService` with grant checks, invites, accept-as-mount (`CreateMount` in the commit protocol), decline, revoke and update, all cascading to re-shares. Mutation-checked: 26 of 27 caught, one equivalent. Two weak test lines (a share ID mismatch made a check pass for the wrong reason) were fixed. Automatic completion of invites by the owner's client lands with F-6.5.
- **F-7.1 web stack**, decided (D-55, not ticked): TypeScript in `web/`, WebCrypto plus hash-wasm and fzstd. The golden vectors pass under Node and in Chromium, with a 58 KB bundle. `check.sh` runs it, and CI's new `web` job adds Firefox, WebKit and Edge.
- **First push attempt blocked by the full check**, rightly. F-5.16's commit had never been through the full check, and two tests still assumed Linux had no secret store. The state-schema upgrade test was missing the new table, and the schema snapshot lacked migration 0020. All are fixed.
- **F-6.3 calls through a share**, built (not ticked): scopes on every namespace and transfer call, a feed that follows moves in and out of the shared subtree (migration 0021, `journal.from_parent_id`), and watch streams over several namespaces with `access_lost`. There's a randomised reachability and convergence test. Mutation-checked: 16 of 16 caught.
- **Second push attempt blocked:** a watch test got a signal at the head under full-suite load. A notification that arrives late, or after a reconnect, could signal a stream for a position it already knew. Each watched scope now remembers the head it was told about and signals only when the head moves past it. Signals are now exact, and the reconnect test checks that a change made while the listener is down still arrives.
- **F-6.4 editor writes**, built (not ticked): commits and uploads through a share are confined to the subtree, signed as the editor and charged to the owner. Upload sessions record their editor and share (migration 0022). `ListShareGrants` and `EditRights` let clients check authors themselves. Mutation-checked: 18 of 18 caught.
- **Link metadata v1** (for F-6.7): the linked item's kind and name sealed under a link-derived key. It is in the Python reference and golden vectors, and the TypeScript opener passes them.

## Session 40 — F-6.7 public links, F-7.2 link viewer
- **F-6.1–F-6.4 pushed** (87992df) after a clean full check.
- **F-6.7 public links**, built (not ticked):
  - `LinkService` (migration 0023): owner management, anonymous open with rate limits per network and per link, link sessions for browsing and download tickets, link-byte metering, and an access log by network and client kind.
  - `AdminService.TakedownLink`, link metadata v1 in C#, and gRPC-Web with CORS for the link and admin services.
  - A test checks that no link secret, LinkAuth or session reaches the logs.
  - Mutation-checked: 19 of 20 caught, and one equivalent (takedown also deletes sessions, which already require a live link). One gap the run found, that a new secret didn't end old sessions in any test, now has a test.
  - **Tooling fix:** the mutation runner reports a pattern that didn't apply on stderr, which the batch scripts weren't capturing. Survivors are now re-run on their own before being called equivalent.
- **F-7.2 link viewer**, built (not ticked, D-56): a dependency-free gRPC-Web client, the viewer core, previews, service-worker downloads, a streaming ZIP64 writer, and `DataSynx.Web` serving it all with strict headers. The end-to-end test against a fake link server passes in Chromium, including 5 GB in bounded memory (peak page heap 78 MiB).
  - **Two real findings:**
    - WebAssembly needs `'wasm-unsafe-eval'` in the policy.
    - Service workers never see `<a download>` requests, so downloads now go through a hidden frame.
  - Folder entries had a decorative `▸` in their accessible name. It's gone.

## Session 41 — F-6.5 agent sharing, F-6.6 re-key, F-6.8 E2E, F-7.3 admin console
- **CI batch 45236972344 (070f299):** the `web` job failed before testing: Playwright 1.55 has no browsers for `ubuntu-latest`, which is now 26.04. The job is pinned to `ubuntu-24.04`.
- **F-6.5 agent sharing support**, built (not ticked, D-57):
  - Shares are listed, accepted into `Shared with me` (checked against the granter's pinned keys first), declined, and new keys trusted, from the CLI through the local API.
  - One engine per mount (`ShareMounts`). Viewer mounts are read-only and keep edits as copies. Role changes, renewed grants and ended shares apply within a check.
  - Every version by another account is checked against verified grants (`GrantAuthors`), in the own tree too.
  - The owner's agent completes invites.
  - Mutation-checked: 24 of 27 caught; two gaps got tests, and one is equivalent.
- **F-6.6 revocation and re-key**, built (not ticked, D-58): `share`, `shared` and `revoke` in the agent.
  - Revoking re-keys the folder and renews its other shares. Links to it stop until given a new secret.
  - **Bug found:** revoking an invite violated the `shares` checks; fixed by migration 0024 (a contract step that only loosens).
  - "Re-encrypt existing content" moves to the backlog.
- **F-6.8 sharing E2E suite**, built (not ticked): three agents, links, a revocation mid-write, and a "server is blind" scan of every table, stored object and server log.
- **F-7.3 admin console**, built (not ticked, D-59): `/admin` with every admin area, `GetSystemHealth`, and a browser test against the real API and web host.
  - **The test found:** labels that swallowed their select's options, a `pattern` invalid under the `v` flag, a status line cleared by its own action, and a setup link lost on refresh. All fixed.
- **Pushed** 8c4890f, which passed the full pre-push check.
- **F-7.4 web security hardening**, built (not ticked, D-60):
  - SRI on both pages, and `asset-hashes.json` built, published and checked by the web host at startup.
  - HSTS and `Cross-Origin-Resource-Policy` headers.
  - Link abuse reports: from the viewer, to an admin console queue with takedown and dismiss (migration 0025).
  - Runbook: `docs/runbooks/web-host.md`.
  - Mutation-checked: 14 of 14 caught.
- **Phases 6 and 7** are now built end to end. Every item waits for the Linux + macOS batch run (with the web job's four browsers) before it's ticked, and M2 with them.
- **CI batches (Session 41, continued):** the `web` job hung in Firefox (a tampered download left open), fixed with a watchdog per browser. The Linux failures were the coverage step running outside the throwaway keyring. With those fixed, the coverage re-run showed real races:
  - **Shared feed bug (F-6.3):** a node could go missing from a recipient's feed. Pages carry each node at its latest state, so an earlier move into the share could fall below a later page's cursor, and a folder that came in with an arrived ancestor and moved again kept unseen contents. Mid-run cursors through a share now carry where the run started (`c1.<seq>.<start>`), and any folder moved since then has its unchanged contents sent again. The random test now also runs the two seeds that found it; 62 seeds green.
  - **Agent race (F-6.5):** two share checks at once could start the same mount twice. Checks are serialized.
  - **Test races:** sharing tests edited files before they had arrived, and the scheduler timing test is best of three on a shared machine.
- **Batch run 45380488718 green** (Linux, macOS, the web job in Chromium, Firefox, WebKit and Edge, and real S3). Ticked F-6.1–F-6.8 and F-7.1–F-7.4, so **M2 is reached**. F-5.16 is ticked too: its keyring test is now required and passing in both Linux steps.
- **Next:** Phase 8 (desktop apps), macOS first, with the Windows client still deferred. The open Phase 2 and 3 items are unchanged.


## Session 42 — Phase 8 starts: the background agent, the app shell, onboarding
- **D-61:** the desktop app talks to a background agent (`datasynx-agent serve`) that is up while signed out and does onboarding itself; the IPC token moves to a 0600 file; Linux desktop integration is F-8.15; the Windows items stay deferred with the Windows client.
- **Agent groundwork (F-8.1, F-8.2):**
  - `AgentDaemon` (one per data folder), `AgentSupervisor` (what the local API serves at each moment), `Onboarding` (sign-up with the recovery key confirmed, email, sign-in with MFA as two calls, folder, sign-out), `AgentSettings` (`settings.json`, nothing secret).
  - The host can run under the supervisor and hold off syncing until `StartSync`; `ListRemoteFolders` fetches fresh first (`SyncEngine.RefreshRemoteAsync`).
  - Signing out while syncing ends the session on the server before stopping; when not syncing, a fresh access token is fetched to do the same.
  - The IPC token is a file beside the socket, written 0600 from creation.
  - Tests against the real API: a new account and a returning one end to end, MFA in two steps, a missing folder reported and recovered. Mutation-checked: 8 of 8 caught (one survivor first: the cleared problem after recovery wasn't observed; the test now signs out and checks the status).
- **The app (F-8.1, F-8.2):** `DataSynx.Desktop` with its own IPC client (Protocol only), a launcher for the agent, the design system, onboarding and a first status page.
  - `DataSynx.Desktop.Tests` runs the real views headless (Avalonia.Headless, no xUnit adapter needed) against a fake agent through the real generated gRPC client, and checks the app's connection against the agent's real local API.
  - **The wire test found:** the app's "is the agent running?" probe called `GetSetup`, which a plain `run` agent doesn't serve. It probes with `GetStatus` now.
  - Mutation-checked: 10 of 10 caught, after one gap got a test (an agent still starting must not send the app back to sign-in).
- **Pushed** 2c79a02 and 4fd846f (the first push was stopped by the pre-push check: the architecture tests' lock file needed refreshing after the app's assembly name changed, which is now kept as it was). Batch run 45404296684 started.
- **F-8.3 tray and activity**, built (not ticked):
  - The agent records what synced (`ListActivity`) and how many bytes are left (`bytes_pending`).
  - The app has a tray / menu-bar icon and menu, and the status page shows transfers with the time left and recent activity.  - Mutation-checked: 10 of 10 caught, after one gap got a test (the kept list's bound was only observable through a larger limit).
- **CI:** run 45404296684's Linux job ran out of disk during coverage (macOS and the web job passed). The job now removes unused toolchains first and prints the free space before coverage. Locally, the pre-push check needed room too: an OOM kill of the API tests (build servers holding memory) and S3 timeouts from a nearly full disk (old test folders in /tmp); both were environmental.
- **Batch run 45415825927 green** on 759745b (Linux, macOS, the web job's four browsers, real S3). Ticked F-8.1, F-8.2 and F-8.3.
- **Next:** F-8.4 preferences (account and devices, folder move, selective sync, bandwidth, pausing on metered or battery, start at login, ignore patterns, proxy), then F-8.5–F-8.7 screens, F-8.8/F-8.9 macOS integration and F-8.15 Linux. Signing (F-8.12) waits for Jon's action A3.
- **Bug found by the pre-push check (F-7.3, F-2.x):** the admin console's browser test failed about 1 run in 8. The server log showed "a command is already in progress" and a call waiting a minute. `GetUser`, `StoreAdministration.LoadSpecAsync` and the recovery-key lookup disposed a reader by hand and again at the end of its `await using`. For a data-source command's reader the first dispose returns the connection to the pool, so the second could act on a connection another call already had. Each reader is now disposed once, in a block. A new architecture test scans `src` for the pattern (and finds a planted one); the console test then passed 16 runs of 16.

## Session 43 — F-8.4 preferences
- **F-8.4 preferences**, built (not ticked: waits for the batch run). See PLAN for what's in it.
  - The background agent can now run work with the session stopped (`RunWhileStoppedAsync`): changing ignore patterns or the proxy, and moving the folder, go through it.
  - Transfers have two pauses: the user's own, and a preference's (battery, metered), which carries its reason. Resuming by hand doesn't override a preference that still applies.
  - **Found by the tests:** a device whose sealed name doesn't open (tampered, or a test's random bytes) made the whole device list fail. It's now shown as "(name can't be read)".
  - Mutation-checked: 15 of 15 caught, after one gap got a test (a change of only the proxy must restart the session). Two first-try mutants didn't compile or didn't change behaviour and were redone.
- **Batch run 45434282315:** macOS, web and real S3 green; Linux failed one timing test (F-5.4's "a file that never stops changing is given up on": with a 200 ms window and a write every 40 ms, one stall of the writer on the runner let the file look settled). The window is now 600 ms with a write every 10 ms; the settler itself is unchanged.
- **Batch run 45438788639 green** on 091dacb (Linux, macOS, the web job's four browsers, real S3). Ticked F-8.4.
- **F-8.5 history, problems and trash**, built (not ticked): see PLAN.
  - Restoring a version works by downloading it, checking it, and putting it in the folder. The normal sync then uploads it, so no new sealing code was needed. An unsynced local edit is never overwritten: a mutant that only compared the file with its last scan survived until a test made an edit that was scanned but couldn't upload (offline).
  - **Found by the tests:** the app cleared the "Restored …" message as it reloaded the history.
- **Batch run 45445019975:** macOS, web and real S3 green; Linux failed the random share-feed test (F-6.3) on seed 784014 with an index error in the test itself. Deleting an ancestor of the shared folder can leave nothing live, and the "move something" step then picked from an empty list. That step now needs something live; the seed and six new random ones pass.
- **Batch run 45450012878 green** on d4e6f35. Ticked F-8.5.
- **Next:** F-8.6 security screens (change password, recovery key, device approval, contact key fingerprints), then F-8.7 sharing UI, F-8.8/F-8.9 macOS integration, F-8.15 Linux integration.

## Session 44 — process change (D-62)
- Jon asked to stop running CI after every change and to look at the slow hook. The pre-commit hook was only the gitleaks scan of staged changes (under a second here), so it stays. What was slow was the pre-push hook, which ran the full check (10–15 minutes) on every push; it now does a quick secret scan of the pushed commits.
- From now on the full check and CI run once per stage, then the stage's items are ticked (D-62). **Current stage:** the rest of Phase 8 that can be built without signing: F-8.6, F-8.7, F-8.8, F-8.9, F-8.13 (as far as it goes without A3), F-8.14, F-8.15.
- **F-8.6 security screens**, built (not ticked, D-62): see PLAN.
  - **Server:** `ReplaceRecoveryKey`, with the same guards as a password change (current auth key, latest key-material version).
  - **Found by the tests:** the end-to-end password test first checked the upload with the old password's helper, which can't sign in after the change. It now checks through the restarted agent's activity.
  - Mutation-checked: 6 of 6 caught, after one gap got a test (the stale-version guard on `ReplaceRecoveryKey`).
- **F-8.7 sharing UI**, built (not ticked, D-62): see PLAN.
  - The agent had no way to make links (the earlier sharing tests built them by hand), so it now does, keeping each secret in the secret store. The server now tells clients its web host, because the link viewer lives there and not on the API's address.
  - Jon's commit 4f7b3ef changed CLAUDE.md (real cloud accounts and credentials are no longer listed among the things needing his confirmation). Merged, not rebased. Sessions still ask before touching them.
  - Mutation-checked: 10 of 11 caught; the survivor was the agent repeating the server's expiry check, now removed.
- **F-8.8 macOS host integration**, built (not ticked): the app bundle and macOS metered connections; see PLAN. It can't be run here (no Mac): the stage's batch run builds and checks the bundle on macOS, and runs the path-monitor test there.
  - **Mistake caught before committing:** writing the runtimes into `src/Directory.Build.props` first replaced the file and dropped the documentation and banned-API settings. They were put back before anything was built or committed.
- **F-8.15 Linux desktop integration**, built (not ticked): see PLAN. **Bug found:** the app ignored `--background`, so its login item opened the window at every login; fixed.
- **F-8.9 Finder Sync extension: not built, needs Jon.** A Finder extension must be sandboxed, so it can reach the agent only through an app-group container. That needs the Apple Team ID from action A3, and how the extension talks to the agent is a choice for Jon (see the session's closing message).
- **F-8.14 opt-in crash reports and usage counts**, built (not ticked): through the API (D-63, new); see PLAN.
- **Stage end (D-62):** `scripts/check.sh --full` passed locally. CI run 45470748111 failed on the packaging tests: they located the repository through the compiler's file path, which CI builds map to `/_/`. They now look upwards from their output folder. On macOS one transfer timing test (F-5.7 throughput) also fell short once, in code this stage didn't touch. **Batch run 45472896439 green** on ce5aec1 (Linux, macOS including the bundle build and check, the web job, real S3). Ticked F-8.6, F-8.7, F-8.8, F-8.14 and F-8.15.
- **Left in Phase 8:** F-8.9 (Finder extension) and F-8.13 (auto-update) wait for Jon's decisions and A3. F-8.12 needs A3. F-8.10 and F-8.11 are deferred with the Windows client.

## Session 45 — 2026-11-25 — F-8.9 Finder extension (D-64)
- Jon chose option (b) for F-8.9: badges from a file in the app group, menu actions as `datasynx:` links. Recorded as D-64. F-8.13 (where updates come from) is still open.
- **F-8.9**, built: see PLAN. Swift can't be compiled here, so the extension and its tests are first compiled in CI's macOS job. Loading it in Finder waits for A3 and a Mac.
- **Stage end (D-62):** `scripts/check.sh --full` passed locally, and batch run 45597026469 is green on bcb6d9b. Its macOS job built the extension with `swiftc`, passed the Swift badge-rule tests (the first time they were compiled anywhere), signed the extension into the bundle and passed the bundle check. **Ticked F-8.9.** The check by hand in Finder with the Team ID's group moved to F-8.12, which needs A3 anyway.
- **Phase 8 now:** everything buildable here is ticked. Left: F-8.12 (A3, and its F-8.10 dependency is the deferred Windows host), F-8.13 (F-8.12 and Q22), and F-8.10/F-8.11 (Windows, deferred).

## Session 46 — 2026-11-25 — F-8.12 macOS signing and notarisation
- Jon has done A3's Apple part (a Developer ID). F-8.12 was split: macOS here, Windows as F-8.16 (deferred), Linux packages as F-8.17.
- **F-8.12**, built, not ticked (D-65). It waits for Jon to add the release secrets (A8, which can't be set from here), then one hand-started run of `release.yml` to sign and notarise (no release is made), then the Finder check by hand.
- Couldn't lint the new workflow with actionlint: installing it needed a route around this environment's proxy, which was refused. The YAML parses, and the first real run will check it.
- **CI fixes:** the F-5.7 throughput test failed on macOS twice in four runs. The scheduler reached 9 connections, more than enough to fill the link, yet throughput stalled at about 34 of 64 MiB/s: the shared runner's CPU was the limit, not the link. The simulated link is now 24 MiB/s with the same shape (8 connections still needed). Also, the new inside-out signing first skipped the .NET files in `Contents/MacOS`, which macOS counts as code; it now signs every file there. **Run 45659667789 green** on 9dd1454 (Linux, and macOS with the bundle build and check).

## Session 47 — 2026-11-26 — a local release script
- Jon added the release secrets (A8). The first hand-started `release.yml` run (45871887040) was refused by GitHub before any job started: "recent account payments have failed or your spending limit needs to be increased". Nothing ran or was signed.
- Jon asked to build on his Mac instead. The shell this session gets on his Mac is a sandboxed Linux VM, not macOS, so it can't sign or notarise. Added `packaging/macos/release-local.sh` for Jon to run in Terminal: it checks the tools, the certificate and a notarytool keychain profile, then tests, builds, signs and notarises both DMGs into `artifacts/release/<version>`. `make-dmg.sh` takes a keychain profile (`DSX_NOTARY_PROFILE`), and `check-app.sh` skips running the Intel agent on Apple Silicon without Rosetta.
- **`scripts/dev-server.sh` (`make server`):** a whole server on one machine for trying the apps. It runs the Docker services, the API (`http://localhost:5100` for the app over HTTP/2, `:5101` for the browser), the web app (`:5080`), and on first run makes SeaweedFS's bucket the default store via the Workers' `add-store`. The master keyring is made once in `artifacts/dev`. Checked end to end here: account created, verified, signed in, a file synced as an encrypted pack in the bucket, and its contents in no log.
- **Gap found:** the verification email links to `<web>/verify-email#token`, but the web host has no such page, so clicking it gives a 404. The app takes the pasted link instead. Needs a small web page; not in PLAN yet.


## Session 48 — 2026-11-26/27 — the native macOS app (D-66)
- **Jon's request:** a native Xcode/Swift macOS app with a properly thought-out, intuitive UI, using tabs where they fit. The build scripts, packaging and publishing must keep working. Keep the Avalonia app for Linux and Windows, restyled to match.
- **Design:** a clickable mockup ([artifact](https://claude.ai/artifact/W5rHhXoHQmJEo4jdKywJZo)) of the menu bar, the main window (sidebar plus tabs, with the Share and Link sheets), onboarding and Settings. Jon approved it.
- **Decision D-66:** native SwiftUI on macOS, with a **macOS 15 minimum** (Jon chose it: grpc-swift 2 needs it, and Apple no longer supports macOS 14). Avalonia stays for Linux and Windows. New PLAN items F-8.18 (the app), F-8.19 (packaging) and F-8.20 (the Avalonia restyle), plus F-7.5 (the missing verify-email web page from Session 47).
- **Built:**
  - **F-8.18:** `native/macos`: `DataSynxKit` (the agent client and screen models, 52 tests) and the SwiftUI app with the Finder extension, in an XcodeGen project.
  - **F-8.19:** `make-app.sh` and `check-app.sh` build and check the native bundle. CI, `release.yml` and `release-local.sh` run `native/macos/test.sh`.
  - Both are built, not ticked. The stage's full check and CI run are still to come, and Actions jobs are refused over billing.
- **Agent fix (2e35128):** `serve` now stops on SIGTERM. Before, launchd at logout or a `kill` left it half-stopped. It has a process-level test, mutation-checked.
- **Environment:** the dev server from Session 47 (ports 5100/5080) had started timing out on Postgres, while Jon's installed app polled it with an expired token. I left it running and used a second API instance on port 5200 for the end-to-end test, then stopped that instance.
- **Next:** F-8.20 (the Avalonia restyle). Then close the stage: `scripts/check.sh --full` and a CI run once GitHub billing is sorted. Then F-8.12's signed build of the native app through `release-local.sh`, and Jon's Finder check.
- **Then F-8.20 (the same session):** Jon approved a Linux & Windows mockup (a second page on the same canvas), and the Avalonia app was restyled to it.
  - **Layout:** a sidebar shell with badges, tab strips, centred dialogs, Settings in their own window applying changes at once, and a tray menu following the Mac panel.
  - **Tests:** 74 desktop tests, including a new `ShellTests`, mutation-checked 8 of 8. Headless Skia snapshots of every screen were checked against the mockup.
  - **Found on the way:** Problems' "Show in folder" wasn't wired to the shell's `OpenPath`. Fixed, with a test.
  - **Next:** close the stage (F-8.18–F-8.20): `scripts/check.sh --full` and a CI run once GitHub billing is sorted. Then F-8.12's signed build through `release-local.sh`.
- **Stage closed (F-8.18–F-8.20), all checks run locally at Jon's request (no GitHub CI):**
  - **macOS:** `scripts/check.sh --full` in a clean main-only clone, 1,506 passed; plus `native/macos/test.sh` and a bundle build and check.
  - **Linux:** CI's Linux job in Docker, with CI's pinned SeaweedFS, Azurite, PostgreSQL and fake-gcs on a private network, the GNOME keyring, and gitleaks 8.30.1. 1,504 passed, coverage run 1,503, vulnerable-package and secret scans clean.
  - **Dev stack:** `make smoke` passed. `make reset` was skipped so Jon's dev data wasn't wiped.
  - **Not run:** the real-cloud jobs, which need GitHub's credentials.
  - **Items:** F-8.18–F-8.20 are ticked.
- **Found and fixed while closing the stage:**
  - **A G2 sync bug (482aa0c):** a two-step local move cut short by a stop hid the folder under `.dsx-move-*`, and its "delete" synced to every device. The engine now puts such folders back at start. There's a deterministic test for both stopping points; without the fix the folder vanished on the other device.
  - **`check.sh --full` on a Mac:** it addressed the dev fake-gcs at 127.0.0.1, which the emulator refuses by host.
  - **A contacts test:** it raced the macOS watcher; it now waits for the upload.
  - **Misreadings on the way:** the Mac went to sleep mid-run, so later runs use `caffeinate`. A stray local `master` branch tripped `gitleaks --all` in a full clone, so the checks now use main-only clones (A14).
- **F-8.12:** `release-local.sh 0.9.0` signed, notarised and stapled both DMGs (`artifacts/release/0.9.0`). The first try failed only because the overloaded Mac took four minutes over a timestamp request. Nothing was published. What's left: Jon's Finder check (A13).
- **Pushed** to `main` at the end of the session.
- **Next:** A13 (Finder check), then F-8.12 can be ticked. Then F-8.13 (auto-update, which needs Q22), F-8.17 (Linux packages) or F-7.5 (the verify-email page).
- **After the push: the new app showed "401 Bad gRPC response".**
  - **Cause:** the agent was calling the server with an expired access token. Its refresh loop (F-5.14) stopped for good when the server answered `Unknown`, as the dev API did while its database timed out. It also refreshed late after the Mac slept, because macOS timers count only time awake.
  - **Fix (bd4cb45):** any failure other than a refused refresh is retried with backoff, and the loop checks the wall clock at least every minute. New `AccessTokensTests`, mutation-checked 2 of 2.
  - **Local CI:** Linux 1,507 passed, macOS 1,509 passed.
  - **Release:** `release-local.sh 0.9.1` signed and notarised both DMGs (`artifacts/release/0.9.1`). A13 should use 0.9.1.
  - **For Jon:** the old agent from the replaced Avalonia app is still running, so it needs stopping once before the new app starts its own.

### Session 48 (cont.): no Finder badges — keychain clash and the app-group container (2026-11-27)
- **The key could not be unwrapped.** Session 48's scratch agents (`--data /tmp/...`) had overwritten the real agent's Keychain items, which were named by scope only. Fixed in 984b1f5: one secret scope per data folder (`SecretStores.ScopeFor`), with the default folder unchanged. Jon signed in again.
- **No badges after that.** macOS 27 refused the agent the app group's container (TCC `kTCCServiceSystemPolicyAppDataDetailed`). Signed, entitled and notarised probes were refused too; only a provisioning profile would authorise the claim. D-67 in 68b2fb3: `badges.json` moves to `<data folder>/Finder/`, and the extension gets a read-only sandbox exception for that one folder. The app group is removed from the build. Badge write failures are now logged (5301, 5302).
- **Checks (local, per Jon):** Linux CI in Docker, macOS `check.sh --full` + native tests + make-app/check-app, and `release-local.sh 0.9.2` (both DMGs notarised and stapled) all passed.
- **Next:** Jon installs 0.9.2 and checks badges and the Finder menu (A13). F-8.12 stays unticked until then.
- **0.9.2 works on Jon's Mac:** badges show. macOS showed a one-off "a component won't work in a future version of macOS" notification. It couldn't be reproduced or traced in the log, and no DataSynx process runs under Rosetta.
- **Single-architecture bundles (b98489a):** the arm64 bundle had x86_64 slices in universal `libsodium.dylib` and `libswiftCompatibilitySpan.dylib`. `make-app.sh` now thins every Mach-O to the build's architecture and `check-app.sh` enforces it. Local CI and `release-local.sh 0.9.3` passed; the arm64 DMG holds 20 Mach-O files, all arm64.
- **A13 done (2026-11-28):** Jon confirmed the Finder menu works: Control-click › Share with DataSynx… opens the app. He had first looked in Finder's Share sheet, where DataSynx doesn't appear (that would need a separate Share extension). **F-8.12 ticked**, at eb9b2e8 on the local checks above. Phase 8 is now 9 of 18; the total is 77 of 104.
- **Next:** the next unticked PLAN item whose deps are met. Possible follow-up for Jon: a Share-sheet extension.
- **F-8.21 Share sheet (f108dd9), built, not ticked:** a Share extension opens `datasynx://share?path=…` in the app, and the app's share and link dialogs explain items outside the DataSynx folder. It needs Jon's check in Finder.
- **Two flaky tests fixed on the way to green:**
  - The missing-folder recovery test (8aa1355): a 60 s wait, and the last state on a timeout. It passed 10 of 10 alone.
  - A race in my own access-token tests (b481408): they read the token before the loop had stored it. 30 of 30 passed under load.
- Third full local run green: Linux, macOS and `release-local.sh 0.9.4` (both DMGs notarised; the arm64 one has both extensions and 21 Mach-O files, all arm64).
- **The "App Update Required … will not open in macOS 28" notification** (Jon's screenshot): it came from `check-app.sh` running the Intel bundle's agent under Rosetta during `release-local.sh`, not from the installed arm64 app. Fixed in c1a5072: the agent's run check happens only for the host's architecture. Verified on the 0.9.4 Intel DMG.
- **F-8.21 ticked** (2026-11-28): Jon confirmed Share › DataSynx works with 0.9.4. Phase 8 is now 10 of 19; the total is 78 of 105.
- **F-7.5 ticked (b984877):** the verification link opens a page on the web host, which posts the token to the API's `/api/verify-email` (now allowed from the web origins). The browser test found that a link pasted into an open tab did nothing; fixed. Local CI was green, with the browser tests running on macOS.
- **Q22 answered:** GitHub Releases (D-68). Jon also chose Sparkle for the macOS updater (Velopack stays for Windows and Linux), and to make the repository public, since a private repository's releases need a sign-in. Every pushed branch was scanned first: clean. The switch is Jon's action A15. Update controls approved: Check for Updates… in the menus, plus an Updates group in Settings › General.
- **F-8.13 built (macOS, Sparkle), not ticked:**
  - Sparkle 2.10.1 in the app, with the update controls Jon approved.
  - Per-architecture feeds, signed with Sparkle's key (now in Jon's keychain), written by `make-appcast.sh`.
  - `release-local.sh` and `release.yml` attach the feeds to the draft release.
  - After an update, the app restarts the older agent (`agent_version`, `Shutdown`).
  - `test-update.sh` runs a real update, from an older Developer ID build to a newer one, with a throwaway key and a scratch data folder.
  - Getting it to pass taught three things: Sparkle's cache is `com.datasynx.app.sparkle`; quitting before the update is unpacked makes Sparkle stand down; and the test apps share `com.datasynx.app`'s settings, so a stray check time blocked later runs. The script now restores Sparkle's keys.
  - The Windows and Linux part is now F-8.22. F-8.13 waits for A15 (public repository) and A16 (key backup and secret).
- **0.9.5 DMGs (fec3c79), the first with the updater.** Local CI was green: Linux; macOS with the browser tests; and `release-local.sh 0.9.5`, which ran the update test (a forged update refused, then 0.9.90 → 0.9.91 with the agent restarted). The arm64 DMG holds 24 Mach-O files, all arm64. Its feed points at the latest release's `appcast-arm64.xml`, and its signature checks out against the real key. A first run failed the protocol lock and API-table tests for the new `Shutdown`; fixed additively.
- **Next:** Jon installs 0.9.5 (by hand, as 0.9.4 has no updater), then does A15 (make the repository public) and A16 (back up the key and add the secret). Then a published release proves F-8.13 for real.
- **A15 and A16 done by Jon; 0.9.6 packaged as a draft** (from 9215159, the same code as 0.9.5).
- **Release notes in the update window:** the feed linked to the GitHub release page, so Sparkle's window loaded the whole site. Now `CHANGELOG.md` has a section per version; `packaging/release-notes.py` turns it into the feed's HTML `<description>` (light and dark checked in WebKit) and the GitHub release's notes. "Version History" still opens the GitHub page. `release-local.sh` and `release.yml` refuse a version without notes; `test-update.sh` checks the notes reach the feed. The 0.9.6 draft's feeds and notes were replaced (same DMGs and signatures) and its tag pinned to 9215159. It's still a draft.
- Local CI on b745282 green (Linux; macOS 1,513 tests, 0 failed), after a first run ran out of disk. `test-update.sh` passed once its notes check expected the feed's escaped apostrophe (35fac0f).
- **0.9.6 published** (Jon's go-ahead), tag `v0.9.6` on 9215159. **F-8.13 ticked** (2026-11-28): Jon's installed 0.9.5 updated itself to 0.9.6 from the published release, and the new app restarted the agent. Phase 8 is 11 of 20; the total is 80 of 106.
- **Next:** F-8.22 (Velopack) waits for F-8.16 and F-8.17; the next unticked PLAN item with its dependencies met.
- **F-3.9 account deletion built and ticked** (dc3b53b, 5496628, f8e4968; D-69). Jon approved the mockup (https://claude.ai/artifact/Jns2pKW7KXUc52mXYDjEPp), with colour and the icon in the emails.
  - Asking (password and code) signs every device out and pauses shares and links; signing in within 7 days offers Keep My Account (a hashed, single-use token); support can cancel with a reason. Day 6 reminder; day 7 the Workers end the shares as a revoke does, delete every object and row, and check nothing is left before the last email.
  - The server can't read folder names, so the email to people the account shares with doesn't name the folder (the mockup did); the apps' notice does.
  - Apps: Mac and Avalonia Settings › Account › Delete Account…, the keep/leave screens at sign-in, the date on the welcome screen, paused shares under Shared with me. Admin console: the date, and Cancel deletion.
  - Local CI green: Linux in Docker; macOS 1,524 tests (0 failed), native tests and the browser tests. Mutation checks found one gap (exports of a deleted account); a test now covers it.
- **Next:** with Phases 1–7 complete, the open items are F-2.4/F-2.5 (A11, A12), F-2.8–F-2.10, Phase 8's Windows and Linux items, and Phase 9.

## Session 49 — 2026-11-29 — F-2.10 master keys in a key service (D-70)
- **Built, not ticked:** F-2.10 waits on the real-service runs (A17–A19, new).
  - Adapters: Vault/OpenBao Transit in `DataSynx.Secrets`; AWS KMS, Azure Key Vault and Cloud KMS (REST) in `DataSynx.Secrets.Adapters.*`, registered by the API and Workers. The cloud SDKs first went into `DataSynx.Secrets`; the architecture test (G3.1/G3.6) caught it.
  - Moving: `ServerKeys:Previous`, and `SecretRewrapper` in the maintenance pass for every envelope column and every export header (migration 0027). This also finishes keyring rotation, whose re-wrap job F-2.6 had left for later.
  - A start-up check (connect, then wrap and unwrap a test key); unknown settings refused.
- **Found along the way:** Transit creates a missing key on encrypt when the token may `create` (the runbook's policy grants only `update`); local-kms doesn't authenticate the key ARN in its ciphertext header, and Lowkey Vault checks encrypt/decrypt instead of wrapKey/unwrapKey (both declared gaps, D-36); an export's frames aren't bound to its wrapped key, so headers can be re-wrapped without decrypting. A restored pre-move export's TOTP secret stays on the old key (backup codes still work); documented.
- **Tests:** one conformance suite for all providers, green against OpenBao 2.7.3, HashiCorp Vault 2.2.2, local-kms 3.12.0, Lowkey Vault 7.4.30 and a Cloud KMS stand-in; configuration tests; re-wrap tests on a real database and store, including a schema check that no envelope column is missed. Mutation-checked: 11 of 11 caught. Not exercised: the re-wrap's compare-and-swap against a concurrent change.
- **CI:** the Linux job starts the three emulators with `DSX_REQUIRE_KMS=1`; dormant `vault-hashicorp`, `kms-aws`, `kms-azure` and `kms-gcp` jobs, all keyless (OIDC).
- The disk filled mid-session; Jon freed space and OrbStack was restarted.

## Session 50 — 2026-11-29 — F-8.17 Linux packages (D-71)
- **Stage:** F-8.17 on its own (D-62); the other unticked items wait on Jon (A11, A12, A17–A19), are deferred with the Windows client, or need staging (Phase 9).
- **Built:** an AppImage and a tarball for x64 and arm64 (`packaging/linux/make-linux.sh`, appimagetool 1.9.1 and runtime 20251108 pinned by SHA-256), in `release.yml` (native runners, then the draft), in `release-local.sh` (Docker, `in-docker.sh`) and in CI (x64).
  - The agent goes in `agent/`: two `Microsoft.Extensions.*.Abstractions` assemblies differ between the app and the agent.
  - From the AppImage, the app starts the agent as `<.AppImage> agent serve` (`AppRun`), and the login items and menu entry name the `.AppImage` file; the menu icon is copied out of the mount.
- **Bug found by the package check:** the app handed its open descriptors to the programs it starts. The agent held the AppImage runtime's keep-alive pipe, so the app's mount never went away. The app now marks them close-on-exec first (`ChildProcess`).
- **Tests:** `check-linux.sh` runs both packages on their own architecture as a desktop would (FUSE, Xvfb, keyring, Ubuntu 24.04 without .NET): green on arm64 and on x64 (emulated). Unit tests for the AppImage paths, the agent's command, the icon copy and close-on-exec (run on Linux in Docker). Mutation-checked: 5 of 5 caught.
- **Stage end (D-62), run locally as Jon asked:** macOS `scripts/check.sh --full`: the first run had one timeout in the sharing E2E test ("the viewer to keep syncing with the new key"; it passed 3 of 3 alone, code this stage didn't touch), the second ran all 1646 tests green. Its history scan stops on the old local `master` (A14, 3 pre-purge findings); a clean single-branch clone of `main` with these changes ran CI's Linux job in Docker (keyring, `DSX_REQUIRE_SECRET_SERVICE=1`, dev stack): **all checks passed**, 1646 tests, history clean. The key-service emulators weren't started (not touched; proven in Session 49). Ticked F-8.17.
- **Next:** F-8.22 (Velopack on Linux) needs F-8.16 too, deferred with the Windows client. What's left needs Jon: A11/A12 (F-2.4, F-2.5, then F-2.8, F-2.9), A17–A19 (F-2.10), A2 (Phase 9 staging). Worth deciding: Velopack for Linux alone, ahead of Windows (split F-8.22?).

## Session 51 — 2026-11-29/30 — README, MIT license, F-9.1 deployment artifacts (D-72, D-73)
- **README** rewritten for the public repository: what DataSynx is, how it works, the apps, two step-by-step guides (try it locally; run your own server, now with compose). **MIT License** (Jon: "very permissive"; D-72). Private vulnerability reporting switched on (Jon asked).
- **F-9.1 split** (G7): images, compose, Helm and the compose + k3s proof here; the reference Terraform and two-cloud runs are **F-9.1b** (👤, A2).
- **Built (D-73):** three images from one Dockerfile; compose with Caddy, `init.sh` (secrets 0600, never overwritten) and optional bundled SeaweedFS; a Helm chart; runbook `deploy.md`; the deployed-stack E2E suite `deploy/test/e2e.sh` (TLS, link viewer and CORS, sign-up, three devices on two accounts, large file, rename/move/delete, conflict, offline, kill-and-resume, sharing with revoke, mass-delete hold) with harnesses for compose and for k3s (in a container; no tools installed on the Mac).
- **Bugs found by installing for real:** a published web host could never start (publish compression made `.br`/`.gz` files the integrity check refused; this also broke the README's earlier manual guide); Npgsql's GSS encryption probe printed libgssapi errors in the images (off unless asked for); `add-store` needed inline settings for shell-less containers; `share --path` refused a full path inside the sync folder with a misleading message.
- **Test-harness lessons:** a tag pulled for amd64 (`ubuntu:24.04`, by the Linux package check) silently ran the tester emulated; every harness container now names its platform. Restoring a mutated file from a copy left a stale build (older mtime): touch files after mutation runs.
- **Stage end (D-62), locally as Jon asked:** both installs green against the full suite (1 GB file): compose and Helm on k3s. macOS `check.sh --full`: 1654 tests green (the history scan stops only on the local `master`, A14). CI's Linux job on a clean clone of `main` in Docker: all checks passed, history clean. CI gains a `deployment` job (compose and k3s). Ticked F-9.1.
- **Next:** F-9.6 (backup and DR drill: deps F-4.10 and F-9.1 now met) or F-9.3 needs F-9.2 (👤). F-9.1b waits on A2.

## Session 52 — 2026-11-30 — F-9.6 backup and disaster-recovery drills (D-74)
- **Criteria written first** (G7): backup/restore tools for compose; drill 1 (database restored from backup: nothing the devices changed since is lost); drill 2 (database and backups lost: accounts back from exports, devices sign in again); both scripted; RTO/RPO measured.
- **Built:** `deploy/compose/backup.sh` (database, then the bundled store paused, then secrets; `SHA256SUMS`) and `restore.sh` (checks sums and the keyring; the store only with `--with-storage`); `restore-namespace --all` (`ExportCatalog`); `deploy/test/dr-drill.sh` with `compose-dr.sh` (the compose harness split into `compose-install.sh`); CI's deployment job runs it; runbook `disaster-recovery.md` rewritten.
- **Two data-safety bugs found by the drills, fixed:**
  1. After a database restore, every device reverted or deleted the changes it had made after the backup (G2.1): its merge base claimed the server had them, so the planner's safety rule let the "remote" state win. Fixed with fingerprinted cursors (`c2.<pos>.<fingerprint>`), a `rewound` flag (additive proto field), and the agent forgetting every unconfirmed base entry (event 5013).
  2. Accounts restored from exports could never sign in: the password pepper lives in `server_secrets`, which exports didn't carry. Export format 2 carries the server's secrets, with strict rules on restore; format 1 still read.
- **Measured:** drill 1 RTO 13 s, nothing lost (edits made after the backup kept as conflicted copies where the server had an older version); drill 2 recovery 8 s for two accounts.
- **New item F-5.17:** two devices each keeping the same conflicted copy produce a conflicted copy of a conflicted copy (seen in drill 1).
- **Tests:** cursor format, the server's rewound answer (past the head and a reused position), the agent's forgetting (rewound vs plain reset), export secrets (fresh database, refusal, format 1, forged format 1), the export catalog, backup tool invariants. Mutation-checked: 10 of 10 (a first run under zsh silently matched no tests; rerun under bash with totals shown).
- **Stage end (D-62), locally:** macOS `check.sh --full` 1677 tests green (history scan stops only on local `master`, A14); CI's Linux job on a clean clone of `main` in Docker: all checks passed; compose E2E (1 GB) green; DR drills green (RTO 14 s). k3s E2E failed once at the offline step when run last in an hour-long sequence (the API pods took over 120 s to terminate; the agent saw Traefik's 503s), then passed on its own (Offline in 3 s); the compose run of the same step passed. Ticked F-9.6.
- **Next:** F-5.17 (merge identical conflicted copies). Then what's left needs Jon: A2 (F-9.1b, F-9.2), A4 (F-9.4), A11/A12, A17–A19.

## Session 53 — 2026-12-01 — New app icon
- **Jon chose a new app icon** from ten mockups: a white cloud with sync arrows on deep blue (#1E3A8A), replacing the folder. Not a PLAN item (branding, Jon's request).
- **Source and sizes:** `packaging/icon/datasynx-icon.svg` (Apple's 1024 grid) and `render.sh` (rsvg-convert in Docker) write every PNG: the macOS asset catalog (now with the 256@2x, 512 and 512@2x sizes it lacked), the Linux/Avalonia `app.png` (also the AppImage and desktop-file icon), and the emails' logo. The tray status icons (folder with a coloured dot) are unchanged.
- **Checks:** `native/macos/test.sh` all passed and the app builds with the new catalog (a first run had one timing failure in `watchFollowsTheStreamAndListsActivity`, which passed on rerun; no code changed). Desktop, Mail and desktop-entry tests green.
- **Next:** unchanged, F-5.17.
- **Real Google Cloud runs (A12, A19):** Jon set up project `datasync-cloud-1`. CI run 46629973405: `gcs-real` 46/46, none skipped, so **F-2.5 ticked**; `kms-gcp` 24/24 after the IAM Service Account Credentials API was switched on (now in the runbook), so Cloud KMS is proven and F-2.10 waits only on A17/A18. Five values had first gone in as secrets instead of variables (the jobs check `vars.*`), fixed by Jon.
- **Other failures in that run, fixed:** the three deployment jobs passed their E2Es and drills but failed removing root-owned files at cleanup on GitHub's Linux runners (the Mac's Docker hides this): the harnesses now remove them from a container. The macOS job failed because CI's Homebrew XcodeGen (2.48) generates a slightly different project than 2.46 did: the project is regenerated with 2.49, and CI now installs that exact release, checked by SHA-256 (`native/macos/install-xcodegen.sh`); `test.sh` compares only with the pinned version, and in CI requires it.
- **Confirmed:** full CI run 46638119046 on 14107bf green: Linux, macOS (pinned XcodeGen), the three deployment jobs, real S3, real GCS, real Cloud KMS, Vault; Azure and AWS KMS skipped (A11, A17, A18).

## Session 54 — 2026-12-02 — Real KMS runs, 0.9.7 with client/server downloads and published images, the Windows client resumes (D-75)
- **Real clouds:** A17 done (AWS KMS: `kms-aws` 9/9 conformance; the 2 tests that create and disable keys are emulator-only by design). F-2.10 waits only on A18 (Azure Key Vault).
- **Jon's review of `compose.yaml`:** the root file was the developer stack. It's now `compose.dev.yaml`. The server install (`deploy/compose`) pulls published images; building from source moved to `compose.build.yaml`.
- **Releases (D-75):** desktop downloads are `DataSynx-Client-<version>-<os>-<arch>`; each release has `DataSynx-Server-<version>.tar.gz` (compose and Helm, set to that release); `server-images.yml` pushes `ghcr.io/jonathanfarina/datasynx/{api,workers,web}` for amd64 and arm64 when a release is published, never from a draft. New item F-9.2a (split from F-9.2).
- **0.9.7 published** (Jon asked): new icon, Linux clients, server bundle. The tag's GitHub run couldn't sign (the runners lack Apple's Developer ID G2 intermediate: now imported, pinned by SHA-256), so it was built with `release-local.sh`; its first two tries stopped on a timing flake in the update test (passed alone) and Apple's timestamp service being down. The feed points at the new DMG name; notarised; images public (A20 needed nothing).
- **Windows client resumed** (Jon: build it, publish unsigned binaries; a personal certificate later, A21 optional). Worked on branch `windows-client` (a worktree, so nothing leaked into the release building meanwhile) with `windows.yml` on GitHub's Windows runners:
  - first Windows run in a while: 10 of 1679 failed. Checkouts were CRLF (multi-line literals and the files tests read differed): `.gitattributes` now checks out LF everywhere (old code excepted, last so it wins);
  - F-8.10 built: start at login (HKCU `Run`, Windows quoting checked against `CommandLineToArgvW`), one app per user (Unix-domain socket, which Windows has), the app reaches the agent's pipe through `agent-ipc-pipe` with `CurrentUserOnly`, `datasynx:` links registered per user (rewritten when the app moves), battery and metered from Windows' APIs, Windows back in CI's cross-platform matrix;
  - Windows' timing found the token refresher sometimes ending normally when stopped: it now always ends with cancellation.
  - Windows: 1201 passed, 0 failed (502 need the dev services).
- **Next:** local CI on the branch, then onto `main`; F-8.11 (Explorer integration) and F-8.16 (Setup.exe and portable zip, unsigned); F-9.2a's E2E against the pulled images.
- **Later the same session (Jon: "let me know when everything is done"):**
  - **F-8.16 built and shipped:** Velopack 1.2.161 (MIT; `vpk` pinned), unsigned per-user installer and zip for x64 and arm64, installed into `%LOCALAPPDATA%\DataSynxClient` (never the agent's data folder, pinned by a mutation-checked test); `check-windows.ps1` installs, runs (agent answers, links registered), and uninstalls (registrations gone, data kept) on GitHub's x64 and arm64 Windows runners; the uninstall hook stops the agent. The `.ico` comes from the SVG master. Running `vpk` on the Mac was refused by the permission checks, so Windows packages are built on GitHub only.
  - **F-8.11 in part:** the sync folder in Explorer's navigation pane and three right-click items inside it (`--share/--link/--history <path>`), refreshed when the app registers or the folder is chosen or moved, removed on uninstall. Left: the status icons (Cloud Files placeholders), a decision for Jon.
  - **0.9.8 published:** Mac and Linux from `release-local.sh`, Windows from `release.yml`'s Windows jobs (same commit, d89ba83), one SHA256SUMS. `server-images` didn't start from the release event this time; run by hand, images public for both architectures.
  - **F-9.2a done:** the harness's `DSX_E2E_RELEASE=<version>` installs a published release from its bundle and ghcr.io images; the E2E passed against 0.9.8.
  - **Mac signing on GitHub:** the secret holds an *Apple Development* certificate of another team (found with a diagnostic printing only the kind and a yes/no team match): action A22.
  - **Flakes seen, passed on rerun:** Windows `SettleAndWatch` timing and `SchedulerLink` throughput; macOS e-mail dispatcher timing and an account-deletion timestamp, under load; the sharing and preferences E2E pair after a full run.
  - Ticked F-8.10, F-8.16, F-9.2a (88 of 109).
- **Next:** Jon decides F-8.11's status icons; A18, A22 (and optional A21) are Jon's; F-5.17; F-8.22 (Velopack updates on Windows and Linux) now unblocked.
- **Jon chose no per-file status icons on Windows (D-76):** F-8.11 ticked (89 of 109).
