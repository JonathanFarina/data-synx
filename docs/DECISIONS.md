# Decision Log

D-01–D-25 were accepted on 2026-11-05 (Jon: "assume the defaults"). The same day Jon explicitly answered Q1, Q4, Q5, Q6, Q10, Q14 and Q18, giving D-26–D-31, which supersede D-09 and D-21–D-24.

Status values: **Proposed** (awaiting Jon), **Accepted**, **Superseded by D-xx**.
To change a decision, add a new entry that supersedes it. Never edit history.

| ID | Decision | Status |
|---|---|---|
| D-01 | Clean rewrite; legacy code preserved via git tag only | Accepted |
| D-02 | C# / .NET 10 LTS for client core, agent and server | Accepted |
| D-03 | Avalonia for the shared desktop UI; small native extensions per OS | Accepted |
| D-04 | Client-side zero-knowledge E2EE of content *and* names | Accepted |
| D-05 | AES-256-GCM, derived per-chunk keys, random nonces; libsodium for Argon2id/X25519/Ed25519 | Accepted |
| D-06 | Data goes direct to cloud via transfer tickets; server is metadata-only | Accepted |
| D-07 | FastCDC content-defined chunking + keyed BLAKE3 IDs | Accepted |
| D-08 | Chunks stored in ~32 MiB immutable packs | Accepted |
| D-09 | De-duplication is per account only | Superseded by D-26 |
| D-10 | PostgreSQL replaces MongoDB | Accepted |
| D-11 | gRPC (HTTP/2) for the client↔server control plane | Accepted |
| D-12 | Three-tree sync model, optimistic concurrency, conflicted copies | Accepted |
| D-13 | Headless agent + separate UI process | Accepted |
| D-14 | Velopack for installers and auto-update | Accepted (macOS: Sparkle, D-68) |
| D-15 | Symlinks are not followed or synced in v1 | Accepted |
| D-16 | v1 = full-sync folder + selective sync; on-demand files in a later phase | Accepted (Q3) |
| D-17 | Namespaces `DataSynx.*` (no `Wckdrzr.` prefix) | Accepted |
| D-18 | Login via split-key derivation (AuthKey / KEK), not OPAQUE, for v1 | Accepted |
| D-19 | Commercial-grade multi-tenant service; no billing in v1 | Accepted (Q1), amended by D-31 |
| D-20 | No key escrow; lost password + lost recovery key = unrecoverable | Accepted (Q2) |
| D-21 | Multi-cloud = provider choice + per-account placement + optional replication/failover; S3, Azure, GCS in v1 | Superseded by D-27 |
| D-22 | No sharing, no web client in v1 | Superseded by D-28 |
| D-23 | Control plane on Azure UK South; email via Azure Communication Services | Superseded by D-29 |
| D-24 | Work via GitHub branches + PRs; Jon merges; history purge approved after rotation | Superseded by D-30 |
| D-25 | v1 targets & policies (scale, OS, retention, file size, CI, signing, branding) | Accepted (Q7–Q9, Q11–Q13, Q20) |
| D-26 | Per-node key tree; any file/folder shareable; dedup per file lineage | Accepted (Q5, Q21 default) |
| D-27 | Multi-cloud = control plane on any cloud + stores configured in admin settings; replication moved to backlog | Accepted (Q4, Jon's answer) |
| D-28 | Sharing in v1: user-to-user with permissions + public links + web link viewer; admin console on the web | Accepted (Q5, Jon's answer) |
| D-29 | Cloud-agnostic control plane, deployable to any cloud or on-prem | Accepted (Q6, Jon's answer) |
| D-30 | Work directly on `main` (no PRs) | Accepted (Q10, Jon's answer) |
| D-31 | Usage metering recorded from v1 for future billing | Accepted (Q1, Jon's edit) |
| D-32 | Work within Claude's GitHub access limits: legacy kept as a branch; Jon does tags, settings and releases | Accepted (constraint) |
| D-33 | SeaweedFS replaces MinIO as the S3-compatible dev/test store and on-prem reference | Accepted (MinIO archived) |
| D-34 | Crypto library choices and Argon2id parameters (libsodium/NSec, p = 1, 128 MiB × 3, floor 64 MiB × 2) | Accepted (F-1.4) |

---

### D-01 Clean rewrite
**Context:** The existing code has insecure and non-functional crypto, doesn't compile in places, targets dead frameworks (Xamarin.Mac, net5/6), and has no tests. See [assessment](assessment/existing-code.md).
**Decision:** New solution on a new `main` branch. Old code is reachable via branch `legacy-2022` (see D-32).
**Rejected:** Incremental refactor. Nearly every file would be replaced, and carrying it along drags in the custom TCP protocol and the insecure crypto API shape.

### D-02 .NET 10 LTS
**Why:** One language across client core, agent, server and tests, which matches Jon's existing stack and skills. LTS support to Nov 2028. Modern .NET performs well for this workload (`Span<T>`, SIMD, `System.IO.Pipelines`, hardware AES-GCM, `Channels`).
**Rejected:** *Rust core + native UIs*. Marginally faster with lower memory, and it's what Dropbox did at enormous scale. But it means two or three languages and an FFI boundary. It can be revisited if benchmarks miss targets, because the core is isolated behind `DataSynx.Core`. *Go server*: adds a language for no decisive gain.

### D-03 Avalonia UI
**Why:** One UI codebase for macOS and Windows with tray/menu-bar support, mature and actively maintained. The UI is a thin client of the agent, so it's low-risk.
**Rejected:** *Native SwiftUI + WinUI 3*: best native feel, roughly double the UI effort (could be revisited for v2). *.NET MAUI*: Mac Catalyst based, weak for menu-bar and tray desktop utilities. *Electron*: heavy footprint for a resident background app.

### D-04 Zero-knowledge E2EE
**Why:** Direct requirement: blobs must not be decryptable without the client account. Server compromise must not expose content or names. See [encryption.md](architecture/encryption.md).
**Consequence:** Losing both password and recovery key loses the data (Q2). No server-side search, thumbnails or virus scanning of content. No cross-account dedup.

### D-05 Crypto primitives
AES-256-GCM is built into .NET on all three OSes, hardware accelerated, with a 16-byte tag and 12-byte nonce supported everywhere (Apple CryptoKit restricts tags to 16 bytes). HKDF-SHA256 is built in. Argon2id, X25519 and Ed25519 aren't in the base library, so they come from libsodium via a maintained binding (candidate: NSec, confirmed in F-1.4). Nonces are **random**, never deterministic (see encryption.md §3 for why).

### D-06 Direct-to-cloud transfer
**Why:** It maximises bandwidth (no relay hop), scales without servers in the data path, and avoids paying ingress/egress twice. It also keeps the client code identical across providers, since the client only executes `{method, url, headers}`.
**Rejected:** The legacy *Block Server* relay (a bottleneck, and doubled traffic cost). The server-proxied path remains only for the local file-system provider.

### D-07 FastCDC + BLAKE3
**Why:** Content-defined boundaries survive inserts and deletes, so large files with small edits re-upload little. BLAKE3 is very fast (multi-GB/s, SIMD) and has a native keyed mode for chunk IDs.
**Rejected:** Fixed blocks (no dedup after an insert). rsync-style deltas against the server copy (needs plaintext on the server).

### D-08 Packs
**Why:** Per-object costs and per-request latency dominate for small files. Packs give few, large objects and ranged reads, and allow keyless compaction.

### D-09 Per-account dedup
Cross-account dedup would let the server or other users confirm file contents, which breaks D-04.

### D-10 PostgreSQL
**Why:** The commit path needs multi-row ACID transactions across journal, versions, chunk refcounts and quotas. It also needs per-account sequences and partial unique constraints (folder name uniqueness via `name_index`). Postgres is available as a managed service on AWS, Azure and GCP, and LISTEN/NOTIFY gives notification fan-out without another moving part.
**Rejected:** MongoDB (legacy). Multi-document transactions exist but are a weaker fit for this relational, constraint-heavy model.

### D-11 gRPC
Strongly typed, versioned Protobuf contracts. Efficient binary encoding. First-class server streaming for change notifications. Excellent .NET support on client and server. It replaces the legacy custom TCP protocol.

### D-12 Three-tree sync
A convergent, restart-safe design that never silently drops a concurrent edit. Details are in [sync-and-transfer.md](architecture/sync-and-transfer.md).

### D-13 Agent / UI split
Sync survives UI crashes. The agent is testable headless on Linux in CI. Finder and Explorer extensions talk to the same local API.

### D-14 Velopack
Cross-platform installer and delta auto-update for .NET apps (macOS + Windows), replacing the separate Sparkle and Squirrel/MSIX tool chains.

### D-15 Symlinks
Following symlinks risks syncing data outside the sync root and creating loops, and the semantics differ between macOS and Windows. In v1 symlinks are listed under "can't sync". Revisit later.

### D-16 Full-sync first
On-demand placeholders (File Provider / Cloud Files API) are a large, OS-specific feature. Delivering a robust full-sync engine first gives a working product sooner, and the engine is designed so placeholders slot in later. **Accepted 2026-11-05 (Q3): on-demand files are Phase 7, after v1.0.**

### D-17 Namespaces
The legacy code mixed `DataSynx.*` and `Wckdrzr.DataSynx.*`. Proposal: `DataSynx.*` for namespaces and assemblies, with company metadata (`WCKDRZR Ltd`) in assembly attributes, bundle IDs (`com.wckdrzr.datasynx`) and signing.

### D-18 Split-key login (not OPAQUE) for v1
Argon2id(password) is split by HKDF into an AuthKey (sent to the server) and a KEK (never sent). The server stores a peppered hash of the AuthKey. The server never receives anything that can unwrap the AMK.
**Trade-off:** If the DB *and* the pepper are stolen, an attacker can mount an offline dictionary attack, slowed by Argon2id. OPAQUE (an aPAKE) would remove that, but production-grade .NET implementations are scarce. This can be revisited post-v1 without changing the data format.

### D-19 Commercial-grade, multi-tenant
DataSynx is built as a service other people can sign up to (WCKDRZR Ltd). This means GDPR-ready privacy notice and data handling (F-9.7), per-account isolation everywhere, and abuse controls (F-3.7). Open sign-up sits behind a feature flag, so it can run invite-only. Billing and payments are backlog.

### D-20 No escrow
The recovery key is mandatory at sign-up, and the user must confirm they've saved it. There is no operator or organisation key that can unwrap an AMK. Lost password + lost recovery key + no logged-in device = data unrecoverable. The UI says so plainly at sign-up.

### D-21 Multi-cloud scope for v1
All three of: (a) any deployment can use any provider; (b) storage profiles place each account in a chosen cloud/region; (c) profiles can add replicas in other clouds, with automatic read failover (F-2.7). Providers in v1: AWS S3 + S3-compatible, Azure Blob, Google Cloud Storage, plus the local file system for dev/self-host. Replication is a per-profile switch because it roughly doubles storage cost.

### D-22 v1 is single-user, multi-device
No shared folders, public links or web client in v1. Device X25519/Ed25519 keys (D-04/D-05) are the foundation for E2EE sharing later.

### D-23 Azure UK South as the home cloud
Azure Container Apps (API + workers), Azure Database for PostgreSQL Flexible Server, Key Vault, Front Door / Application Gateway (HTTP/2 + TLS), Azure Communication Services for email (`IEmailSender`). Terraform modules stay portable so AWS or GCP hosting remains possible. Object storage can be in any cloud regardless (D-21).

### D-24 Way of working
Claude works in its own workspace on a clone of `github.com/JonathanFarina/data-synx`, pushes `feat/F-x.y-*` branches and opens PRs. GitHub Actions builds and tests on Linux, macOS and Windows. Jon reviews and merges. The history purge and force-push in F-0.1 are approved, but only once Jon confirms the leaked credentials have been rotated.

### D-25 v1 targets & policies
| Area | Target / policy |
|---|---|
| Scale (design + load test) | 10k accounts · 1M files per account · 100 TB total |
| macOS | 14 Sonoma+, Apple Silicon + Intel |
| Windows | 11 and 10 22H2, x64 + arm64 |
| Version history & trash | 30 days, configurable per tier |
| Large files | No design limit · 50 GB nightly test · 500 GB pre-release test |
| CI | Linux on every PR · macOS/Windows on client/OS-specific PRs + nightly |
| Signing | Apple Developer ID + notarisation · Azure Trusted Signing |
| Branding | Claude proposes a design system in F-8.1 for Jon's approval |

### D-26 Per-node key tree (supersedes D-09)
**Context:** Q5 puts sharing of individual files *and* folders in v1. With one account-wide content key (D-09), sharing any folder would hand over keys to everything, or require re-encrypting the folder first.
**Decision:** Every folder and file has its own random node key, wrapped by its parent's key (root wrapped by the AMK). Sharing a node hands over that one key, sealed to the recipient or wrapped by a link secret. Content keys and chunk IDs are derived from the file key, so **de-duplication is per file lineage** (versions + copies made inside DataSynx). See [encryption.md](architecture/encryption.md).
**Trade-off:** Identical content added separately in two places is stored twice. Accepted, because instant, leak-free sharing at any level is worth more.
**Rejected:** Shared-namespace keys (Dropbox/Tresorit style): better dedup, but the first share of a sub-folder forces re-encrypting it, and single-file sharing is awkward.

### D-27 Multi-cloud as admin-configured storage (supersedes D-21)
Jon (Q4): *"the deployment of the control plane can be to any cloud with storage configured via settings to any available cloud (that has been configured in the admin settings)."*
**Decision:** Stores (S3/S3-compatible, e.g. SeaweedFS or Ceph RGW (D-33), Azure Blob, GCS, file system) are registered and edited at runtime by admins, with credentials encrypted at rest under the server master key (F-2.6, F-2.7). Storage profiles assign stores to tiers or accounts. Cross-cloud replication and failover move to the **backlog**; the pack-location model keeps them possible later.

### D-28 Sharing, links and web in v1 (supersedes D-22)
Jon (Q5): *"links can be shared to files or folders. If public then openly available via the link or users of the service can share with each other with permissions."*
**Decision:** v1 includes (a) user-to-user sharing of files and folders with Viewer/Editor permissions, re-share control and expiry; (b) public links to files and folders with optional password, expiry and download-only; (c) a **browser link viewer** so people without the app can open public links; (d) a **web admin console** (needed for D-27). Editors' writes count against the owner's quota. A full web client for managing your own files remains backlog. Web tech is chosen in spike F-7.1.

### D-29 Cloud-agnostic control plane (supersedes D-23)
Jon (Q6): *"Create in a cloud agnostic way. The control plane can then be deployed to any cloud (or run on premise)."*
**Decision:** Only portable building blocks: OCI containers; any PostgreSQL 16+; Postgres LISTEN/NOTIFY for fan-out; SMTP for email; OTLP for telemetry; secrets and master keys through `IServerKeyProvider` (file/env/K8s secrets, optional Vault/KMS adapters); TLS terminated by any ingress or reverse proxy. Shipped as a Helm chart and docker compose. No cloud-specific managed service is required. Proven by running the E2E suite on two clouds and on-prem k3s (F-9.1).

### D-30 Commit directly to `main` (supersedes D-24)
Jon (Q10): *"Do option a - but don't do PRs just work directly on Main."*
**Decision:** Claude works in its own clone of `github.com/JonathanFarina/data-synx` and pushes directly to `main`, normally one commit (or a small series) per PLAN item, referenced when ticking. CI runs on every push. A red `main` is fixed before anything else. PR #1 is closed and its docs land on `main` in F-0.2. The history purge in F-0.1 is approved (Q18).

### D-31 Usage metering (amends D-19)
From Jon's edit to Q1: *"no billing in v1 but recording the amount of data stored for billing later."*
**Decision:** Daily per-account snapshots of logical and physical stored bytes, plus transfer and link-download bytes. Retained 24 months and exportable (F-3.8).

### D-32 Working within Claude's GitHub access limits
**Context (found during F-0.1/F-0.2):** from Claude's environment, `git push` of branches, including `.github/workflows/` files, works. **Pushing tags and deleting branches are blocked**, and the GitHub REST API refuses **repository-settings writes** (default branch, branch protection) and file writes via the contents API.
**Decision:**
- Legacy code is preserved as **branch** `legacy-2022` rather than a tag.
- Repository settings (default branch, branch protection, secrets for CI) and branch deletion are Jon's actions, listed in OPEN-QUESTIONS.
- **Releases (F-8.12):** the release workflow triggers on `workflow_dispatch` (manual run with a version input) as well as on tags. Claude prepares everything, and Jon starts the release by running the workflow or pushing a tag.

### D-33 SeaweedFS instead of MinIO
**Context:** MinIO's community edition stopped publishing images (Oct 2025), was declared unmaintained (Feb 2026) and was archived (Apr 2026). It no longer gets security fixes.
**Decision:** Use **SeaweedFS** (Apache-2.0, actively maintained since 2012) as the S3-compatible store for local dev, CI conformance tests and the on-prem reference deployment. DataSynx stays store-agnostic: any S3-compatible store (Ceph RGW, Garage, cloud S3 clones) can be registered by admins. A store's capabilities (e.g. checksum headers) are discovered by the admin probe (F-2.7) and covered by the conformance suite.
**Rejected:** Pinning the last MinIO image (unpatched). RustFS (promising but pre-1.0 at the time).

### D-34 Crypto libraries and Argon2id parameters
**Decision (implemented in F-1.4):**
- AES-256-GCM, HKDF-SHA256, SHA/HMAC and the CSPRNG come from .NET's built-in `System.Security.Cryptography`, which uses OpenSSL, CNG or CryptoKit underneath.
- Argon2id, X25519 and Ed25519 come from **libsodium 1.0.22 via NSec 26.4.0** (MIT/ISC). Native binaries ship for Windows, macOS and Linux on x64 and ARM64.
- BLAKE3 comes from the managed `Blake3` package (D-07).
- **Argon2id:** parallelism **1** (libsodium's implementation), default **128 MiB, 3 passes** (≈ 0.19 s on a 2 GHz Xeon). Clients **refuse parameters below 64 MiB / 2 passes**, so a malicious server can't downgrade the KDF at PreLogin, and **above 1 GiB / 10 passes** (DoS). Parameters are stored per account and can be raised over time.
- Argon2id verification uses known-answer vectors from the reference C implementation at parallelism 1. RFC 9106's §5.3 vector needs parallelism 4 plus secret/AD inputs that libsodium doesn't support.
- X25519 shared secrets are never exported, only HKDF output per registered label. Low-order peer keys are rejected.
**Rejected:** managed Argon2 (Konscious: slower, smaller user base); BouncyCastle for curves (large surface area); building our own wrappers over raw libsodium P/Invoke (NSec already provides safe handles).

### D-35 DataSynx-issued ticket secrets never travel in URLs
**Context:** Request URLs, query string included, are written to server logs by ASP.NET Core's hosting diagnostics. They also appear in reverse-proxy logs and browser history. Cloud pre-signed URLs carry their signature in the query, but those requests go straight to the cloud and never reach our servers.
**Decision (implemented in F-2.2):** Any ticket our own servers execute (the file-system provider's server-proxied endpoint, and any future proxied provider) carries its signed token in an `Authorization: DataSynx-Ticket <token>` ticket header, never in the URL. The generic executor already sends ticket headers verbatim, and `TransferTicket.ToString()` and executor errors never include headers or the query. A test runs the API with all framework logging at Trace and asserts no token or signing key reaches the logs.
**Rejected:** Query-string tokens (logged by default). Filtering the hosting-diagnostics log category (an operator can re-enable it in configuration, and proxies would still log the URL).

### D-36 Emulator gaps are declared, never faked; real-store runs gate the tick
**Context:** fake-gcs-server (the GCS emulator) ignores V4 signatures, their expiry, and `Content-MD5` on signed-URL uploads; it simply stores whatever arrives (confirmed in its source, v1.56.1). Two conformance checks, store-enforced ticket expiry and rejection of corrupted ticket uploads, can't pass against it by construction.
**Decision (implemented in F-2.5):**
- A store under test may declare **emulator gaps**: a named check plus the reason the emulator can't enforce it. Each shows as a skip with that reason, unknown check names are refused, and only emulator runs may declare gaps.
- What the emulator can't show is proven another way. An independent V4 signature verifier, validated against Google's published signing vectors, checks that every GCS ticket is correctly signed and binds `Content-MD5`, which is what real GCS enforces.
- **A provider is ticked only when a real-store run passes all checks with no gaps.** For GCS that is the nightly job (action A12). This replaces F-2.5's original criterion "100% conformance against fake-gcs-server", which no correct implementation can meet.
**Rejected:** Wrapping the emulator in a test proxy that enforces signatures and expiry (that would test the proxy, not GCS). Silently dropping the two checks for GCS.

### D-37 Plain versioned SQL migrations and Npgsql, not EF Core
**Context:** The architecture sketch said "EF Core migrations (schema) and Npgsql/Dapper on hot paths". The schema leans on Postgres features that are clearer in SQL: partial unique indexes (name uniqueness ignoring deleted nodes), per-account sequence allocation, advisory locks, check constraints on key lengths, and later partitioning. The hot paths were going to be hand-written SQL anyway.
**Decision (F-3.1):** The schema lives in numbered SQL files embedded in `DataSynx.Data`, applied by a small, strictly tested `MigrationRunner`: advisory-locked, transactional, checksummed, gap-detecting, tolerant of a newer database for rolling deploys, and with an expand/contract lint. Data access is Npgsql with explicit SQL. Every schema change is visible as a committed schema-snapshot diff.
**Consequences:** No ORM model or change tracking. Mapping is explicit (a micro-mapper such as Dapper can be added later if it pays for itself). Reviewers read real DDL.
**Rejected:** EF Core migrations. They generate C# model snapshots and migration code that obscure the DDL, and the features above would need raw SQL anyway.

### D-38 Transactional email outbox
**Decision (implemented in F-3.2):** the API never talks to SMTP during a request. Emails are inserted into `email_outbox` in the same database transaction as the change that causes them (e.g. a new account and its verification token), and a dispatcher sends them afterwards.
**Why:** an account is never created without its email, and an email is never sent for a rolled-back change. A slow or down SMTP relay can't slow or fail registration, and retries survive restarts. It also keeps the API's response the same whether an address is new or taken (no timing or error difference from sending).
**Consequences:** delivery is at-least-once (an email could be sent twice if a dispatcher dies between the relay's acceptance and the commit); verification links tolerate that. Sent and failed rows have their bodies wiped. Small installs run the dispatcher inside the API (`Email:DispatchInProcess`); larger ones run it in the Workers host, on as many instances as wanted.

### D-39 Access tokens are Ed25519-signed JWTs; refresh is bound to the device key
**Decision (implemented in F-3.3):** access tokens are JWTs signed with **Ed25519** (`EdDSA`, RFC 8037), replacing the ES256 in the original design. Refresh tokens are opaque, stored hashed, single use, and every refresh must carry a signature by the device's own Ed25519 key (`DeviceProof`). Each authenticated call also checks that its session is still live.
**Why:** Ed25519 (libsodium via NSec, D-34) is already the project's signature scheme, so there's no new crypto code and no ECDSA nonce risk. Nothing outside DataSynx verifies our tokens, so JOSE interop with ES256 brings nothing. Binding refresh to the device key means a leaked refresh token (logs, backups, a compromised proxy) is useless on its own. Checking the signature before reuse detection stops a thief from signing the user out. The per-call session check (one indexed query) makes sign-out, device revocation and suspension immediate rather than waiting out the 15-minute token.
**Rejected:** ES256 (interop we don't need). DPoP-style per-request proofs on every call (a signature per request on every device; revisit if access tokens ever need to work without the session check). Unbound bearer refresh tokens.
**Consequences:** clients keep the device's Ed25519 private key in the OS keychain (as already planned) and need a roughly correct clock (5 min skew). A lost refresh response is tolerated for 30 s; clients must not refresh concurrently.

### D-40 Two-factor sign-in is a server-side authentication factor (TOTP + backup codes)
**Decision (implemented in F-3.4):** two-factor sign-in uses TOTP (RFC 6238 with HMAC-SHA1, 6 digits, 30 s) and single-use backup codes. The server holds the TOTP secret, envelope-encrypted under the master key (F-2.6). With two-factor on, the account's wrapped keys are released only after the second factor.
**Why:** two-factor protects the *account* (sign-in, device registration, the wrapped-key download), not the data's encryption, which stays end to end and password-derived. TOTP needs a shared secret by design, so the server must hold it; envelope encryption means a database leak alone doesn't expose it. HMAC-SHA1 is what RFC 6238 and every authenticator app use, and HOTP's security rests on HMAC as a PRF, which SHA-1 still provides. CA5350 is suppressed at that one line only, with the reason.
**Rejected for v1:** WebAuthn/passkeys (a better phishing-resistant second factor, but it needs platform UI on both clients; a natural follow-up). SMS (SIM-swap risk, and a paid provider). Email codes (the email account is often the weakest link).
**Consequences:** someone who has both the server's master key and its database could compute TOTP codes, but they still need the password to unwrap any data. Losing both the phone and the backup codes is a recovery case: F-3.5 decides whether a recovery-key reset may also reset two-factor. Admins can't turn off a user's two-factor.

### D-41 Recovery proves possession of the AMK by signature, and replaces the recovery key
**Decision (implemented in F-3.5):** the server keeps no recovery-key verifier. StartRecovery hands out the recovery wrap and the other wrapped key material (never the password wrap), and CompleteRecovery must be signed by the account's identity key, which only the AMK unwraps, over the challenge and every new value. Recovery always sets a new recovery key. With two-factor on, a TOTP or backup code is also required; failing that, a code emailed for that challenge stands in for it and turns two-factor off.
**Why:** a signature by a key the AMK protects proves the client really opened the AMK, which a recovery verifier couldn't (it would only prove knowledge of the recovery key, and the client could still upload garbage wraps). Handing out the recovery wrap is safe because the recovery key is 256 bits; the password wrap is withheld because passwords are guessable offline. Replacing the recovery key on use limits a leaked key to one use. For lost two-factor, recovery key plus email control is the least-bad pairing short of support intervention, and admins can't see content anyway (D-20).
**Rejected:** a recovery verifier stored server-side (proves less, adds a stored secret). Letting the recovery key alone bypass two-factor (one stolen secret would then be enough). A waiting period before a two-factor reset (better against email takeover, but needs cancel links and a pending state; revisit with F-3.7's abuse controls).
**Consequences:** decoys for unknown addresses must match the real reply's shape, and are tested to. Someone holding both the recovery key and the user's email inbox can take the account over; the notification email and the audit log are what the user sees.

### D-42 Device approval is checked by a comparison phrase, and the server only relays an opaque seal
**Decision (implemented in F-3.6):** approving a new device sends it the AMK sealed to its X25519 key by the approving device. Both screens show a five-word phrase derived from the new device's public keys, and the user approves only if they match. Requests for unknown addresses are stored like real ones and simply expire.
**Why:** the server is untrusted for confidentiality (zero-knowledge). Without a check, a malicious server could relay its own key instead of the new device's and receive the AMK. The phrase binds the approval to the key the new device actually holds. Five words (55 bits) means a server would need about 2^55 key generations to forge a matching key within the 10-minute window, while staying easy to compare. Storing decoy requests makes "pending, then expired" identical for real and unknown addresses without any special-case code.
**Rejected:** a 6-digit code (a server can grind 10^6 keys in seconds). A QR scan (better UX on phones, but both v1 clients are desktops; a QR can carry the same phrase later). Trusting the server's relay (breaks zero-knowledge).
**Consequences:** the clients must show the phrase on both devices and make "they match" an explicit step (F-8.6). Expired and collected approval rows accumulate until a cleanup job removes them (a worker task, later).

### D-43 Abuse controls live in PostgreSQL and key on HMACs, never on addresses
**Decision (implemented in F-3.7):** rate limits and login lockouts are counters in PostgreSQL, keyed by `HMAC(server secret, scope ‖ IP or email)`. Limits are per client network (IPv4 address, IPv6 /64) and, for the calls that take an address, per email. Lockouts are per email: 5 failures, then doubling from 1 to 15 minutes, with second-factor failures included and only a complete sign-in clearing the count. The audit log stores network prefixes (/24, /48), never full addresses.
**Why:** limits must hold across API instances, and PostgreSQL is already required, so there's no new moving part like Redis; one upsert per unauthenticated call is cheap. HMAC keys mean the tables can't be mined for who tried to sign in from where. Keying lockouts on the address, not the account, keeps them from revealing whether an account exists. A short cap limits how far an attacker can lock someone out, while the per-IP limits stop bulk guessing. Counting second-factor failures closes the "password known, guess codes forever" gap.
**Rejected:** in-memory limiters (per instance, so N instances means N× the allowance). Redis (another service to run, for no gain at this scale; revisit if counters become hot). Permanent lockouts or CAPTCHAs (denial-of-service on real users; CAPTCHA needs a third party).
**Consequences:** fixed windows allow up to 2× a limit across a window boundary, which is acceptable for abuse control. Deployments behind a proxy must set `Network:TrustedProxies`, or every client looks like the proxy.

### D-44 Quotas count stored (physical) bytes by default, configurable per tier
**Decision (implemented in F-3.8):** each tier says whether its quota counts **physical** bytes (encrypted bytes actually stored, after per-lineage dedup, version history included) or **logical** bytes (file sizes). The seeded default tier counts physical bytes: 50 GiB, 30-day version retention. An account-level override beats the tier. Quota checks lock the account's usage row inside the upload transaction.
**Why:** physical bytes are what storage costs, and what billing will one day charge (D-31). Counting them means deduplicated versions are nearly free to the user, which rewards the design. Some operators will prefer a number users can add up themselves, hence the per-tier switch. Locking the counter row makes "last bytes" races impossible without a separate reservation system.
**Consequences:** the apps should explain that version history counts and dedup saves space (`GetUsage` returns both numbers). The 50 GiB default is a placeholder that admins change (F-3.10). F-4.8 must keep `usage_current` exact (incremental updates plus nightly reconciliation) for quotas and snapshots to mean anything.

### D-45 Admins are separate principals with server-side passwords, mandatory TOTP and opaque sessions
**Decision (implemented in F-3.10):** system admins live in their own table, not as flagged user accounts. They sign in with a server-hashed password (Argon2id) and a mandatory TOTP code, and get opaque, database-checked session tokens (30-minute idle, 12-hour absolute). There are three roles (owner, operator, support), and every admin call is audited, denials included. New admins get a one-time setup token; the first owner is created with a server-side command.
**Why:** admins need no keys (they never see content), so the end-user client-side KDF and key bundle would be pointless weight, and mixing the two populations risks a user token reaching admin calls. Opaque sessions make disabling or resetting an admin take effect instantly, and admin call volume is tiny, so the per-call database check costs nothing. Setup tokens mean no one but the admin ever knows their password, and the server command needs only shell access to the server, which already implies full trust.
**Rejected:** admin flags on user accounts (blurs the security boundary). JWT admin sessions (revocation lag). Shared admin credentials or an environment-variable root password (no attribution, and a standing secret). SSO/OIDC for admins (a good addition for organisations; it can be added beside passwords later).
**Consequences:** the admin console (F-7.3) signs in through this API. An organisation can confine admin access to a VPN with `Admin:AllowedNetworks`. Losing every owner's credentials needs another `create-admin` run on the server.


### D-46 Stores live in the database, are probed before saving, and hot-reload in every instance
**Decision (implemented in F-2.7):** store definitions are rows in `stores`: provider, plain settings (JSON with fixed snake_case keys per provider; unknown keys and secrets in the settings are refused), and credentials as one envelope under the master key (F-2.6, purpose `store-credentials:<id>`). Every new or changed definition runs a probe (write, head, read, list, tickets, delete, 20 s per step, under `datasynx-probe/`) and is saved only if it passes. For an S3-compatible store that doesn't say, the probe also discovers whether SHA-256 upload checksums work and records the answer. Each API and worker process keeps a registry built from the table: a trigger sends `NOTIFY dsx_storage_changed` on any change, a listener reloads on it (and every 60 s regardless), and only stores whose `version` changed are rebuilt. Replaced instances are disposed 3 minutes later, after calls in flight. A store that fails to load (bad credentials envelope, unusable directory) fails alone and is retried on every reload. **Storage profiles** name the store new data is written to; an account's own profile beats its tier's, which beats the single default profile. Stores are disabled, never deleted: a disabled store serves reads but no profile may write to it.
**Why:** Jon's answer to Q4 (D-27) is that stores are configured in admin settings, at runtime, on any cloud. A database table is the one thing every instance already shares, and LISTEN/NOTIFY needs no extra infrastructure. Probing first means a typo'd bucket or a missing permission is caught by the admin who made it, not by the first user upload. Strict keys mean a misspelt setting can't silently leave a store half-configured. Version-based rebuilds keep connection pools warm across unrelated changes.
**Rejected:** stores in deployment configuration (needs a redeploy per change and puts secrets in config, the legacy problem). Polling only (a minute of drift between instances). Deleting stores (data may still live there; deletion waits for migration tooling and a `pack_locations` check in F-4.4).
**Consequences:** `Storage:FileSystem` startup configuration remains for development and tests only. Workers adopt the registry when they first touch stores (F-4.7). Moving an account to another profile affects only new data until store-to-store migration exists. The admin API reports a store whose definition can't be read (`load_error`), and new credentials repair it without reading the old ones.

### D-47 Protocol contracts change additively within a version, enforced by a lock file the tests check
**Decision (implemented in F-4.1):** every package is versioned (`datasynx.<area>.v1`) and, within a version, changes only by adding. A test turns the compiled descriptors into a sorted list of facts (packages, services, RPC shapes, messages, fields with number, name, type, cardinality and oneof, enum values, reserved numbers), compares it with the committed `protocol-lock.txt`, rejects breaking differences, and requires the lock to be regenerated after additive ones. A second check compares the lock with the previous push's (since D-48, `scripts/check.sh` against `origin/main`), so regenerating the lock can't smuggle a break in. Before the first release, and only then, a break can be accepted on purpose; it is recorded as an append-only `# break:` line plus a decision. Style rules (package and folder names, C# namespaces, casing, `<ENUM>_UNSPECIFIED = 0`) and the API table in server-and-ops.md §1 are tested too. All of the client-server API's contracts exist now, so later items implement them rather than invent them; services not built yet answer `UNIMPLEMENTED`.
**Why:** clients and servers will be deployed independently (desktop apps update on their own schedule), so an accidental renumbering or retype corrupts data silently rather than failing loudly. The check runs inside the normal test suite on every OS, with no extra tool to install on developers' machines. It uses the same snapshot-and-diff pattern as the database schema (F-3.1). Writing every contract up front surfaces cross-cutting design (scopes for shared subtrees, upload sessions, link sessions) before the implementations need it.
**Rejected:** `buf breaking` (a good tool, but another binary on every developer machine and CI runner, for rules we can express in about 300 lines tested against hand-made cases); no check at all until release (the most dangerous time to discover a break); freezing v1 before any of it is implemented (implementation will find mistakes, hence the deliberate, recorded pre-release exception).
**Consequences:** each contract change shows up as a reviewable diff of the lock. Expected outcomes are in replies (commit conflicts, probe failures), and errors use status codes. The agent's local IPC API (Phase 5) gets its own package under the same rules.

### D-48 GitHub Actions runs on demand; the full local check is the gate for every push
**Decision (Jon, 2026-11-21):** CI and secret scanning no longer run on push or on a nightly schedule; they run when started by hand (`gh workflow run ci --ref main`, optionally `-f cross_platform=false`). Every push is gated by the pre-push hook running `scripts/check.sh --full`: locked restore, Release build with warnings as errors, every test with real PostgreSQL and the S3, Azure and GCS emulators **required** (a missing service fails rather than skips), the protocol lock compared with `origin/main` (D-47), the vulnerable-package check and full-history secret scanning. A macOS/Windows run is still required before ticking platform-sensitive items (file system, paths, native code, keychains, the agent and the apps) and before a phase is closed.
**Why:** the account ran out of free Actions minutes. Each push re-ran checks already run locally, macOS minutes count ten times and Windows twice, and two nightly schedules ran whether or not anything had changed. The server-side items so far run on Linux in production, which the local check covers exactly.
**Rejected:** Linux CI on every push (still a duplicate of the local check, still spends minutes); dropping macOS/Windows entirely (the agent and apps in Phases 5, 7 and 8 must be proven there).
**Consequences:** the nightly real-cloud runs (A10–A12) now happen when started by hand. Platform differences in server-side code could go unnoticed until the next cross-platform run, so phases close only after one. Revisit when minutes are available again or the repository becomes public (public repositories get Actions minutes free).

### D-49 Cross-platform runs are batched in Phase 5; Phase 4 closes with the first one
**Decision (Jon, 2026-11-22):** the macOS/Windows run that closes Phase 4 is deferred to the first cross-platform run Phase 5 needs. In Phase 5, platform-sensitive items are built, proven locally and committed as they're finished, then ticked together after one on-demand cross-platform run every two to four items. The session log says which built items are waiting for a run.
**Why:** each full run costs about 30–40 billed minutes (macOS counts ten times, Windows twice), and almost every Phase 5 item is platform-sensitive. One run per item would spend the most minutes for the least extra assurance.
**Rejected:** a separate run to close Phase 4 now (an extra run with nothing platform-specific in it); one run per item (most minutes); asking before every run (Jon chose batching as the standing rule).
**Consequences:** some built items stay unticked until their batch's run. If a run fails on macOS or Windows, it's fixed before anything else (a red `main` rule for that batch) and the run is repeated.

### D-50 Device names are sealed under the account master key, registered as "pending" first
**Decision (Claude, 2026-11-22, F-5.14):** a device's name is sealed with AES-256-GCM under `HKDF(AMK, "dsx/device/name/v1", accountId)`, bound to the account and device IDs (encryption.md §4.6). Login needs `enc_name` before the client has the AMK, so a new device registers the single byte `0x00` ("pending") and seals its real name with `RenameDevice` straight after unlocking.
**Why:** only the account's own devices should read the names, and every one of them has the AMK. Binding the device ID stops the server moving a name to another device.
**Rejected:** a key from the password (names would break on every password change); a key from the device's own key pair (no other device could read the name); a format with no "pending" state (the first login would have to send a meaningless sealed value).
**Consequences:** a device list shows a pending device as unnamed until it seals its name. A golden vector from the Python reference covers the format.

### D-51 The large-transfer run is 1 GB for now, not 50 GB
**Decision (Jon, 2026-11-23):** F-5.13's large-transfer acceptance is met by a 1 GB file synced between two devices. The test (`A_large_file_syncs_between_devices`, `DSX_E2E_LARGE_GB`) runs at 1 GB in every full local check and in CI's Linux job. Larger sizes are tested later.
**Why:** a 50 GB run needs about 150 GB of free disk (source folder, store, destination). Neither the development container nor a GitHub-hosted runner has it.
**Rejected (for now):** a self-hosted large runner; running 50 GB only during the M1 run.
**Consequences:** G4.2's memory budget at 50 GB stays proven by the upload memory test (`UploadMemoryTests`, streaming generated data with no disk). The two-device path is proven at 1 GB. A 50 GB two-device run belongs with the scale tests (Phase 9).

### D-52 The M1 run happens in GitHub Actions, on one machine
**Decision (Jon, 2026-11-23):** M1 is run by `.github/workflows/m1.yml` (on demand). One Windows runner runs PostgreSQL, the API, the Workers and two agents, each agent with its own data folder and sync folder. The store is the real S3 bucket of the nightly setup (A10), reached through GitHub OIDC under a per-run key prefix that's deleted afterwards. `scripts/m1/m1-ci.sh` automates every check of the runbook.
**Why:** this session has no working AWS credentials (the injected keys are placeholders AWS rejects) and no macOS or Windows machine. The OIDC role is the AWS access that works, and it keeps keys out of the repository and the session.
**Rejected:** fixing the session's AWS access and using two physical machines (Jon chose the CI route); Jon running the runbook himself (the earlier plan).
**Consequences:**
- The run covers a deployed server process, real cloud storage and two independent agents, but they share one machine, and the server is reached over loopback without TLS. A two-machine run over the internet stays in the runbook for when staging exists.
- On Windows, the agent's pipe name now includes a hash of its data folder, so two agents of one user don't collide.

### D-53 Clients for macOS and Linux first; Windows deferred
**Decision (Jon, 2026-11-23):** "continue and complete phase 6 and phase 7 focusing on MacOs and Linux Client - skip the windows client for now".
- **The agent supports Linux.** Device secrets go to the user's Secret Service keyring (GNOME Keyring, KWallet…) through libsecret. That's an OS-protected store, so G1.6 holds: secrets stay out of plain files.
- **No keyring, no secrets:** a Linux machine without a Secret Service can't keep device secrets, and the agent refuses to sign in rather than fall back to a file.
- **Windows is deferred:** cross-platform runs cover Linux and macOS only. Items are proven on those two, and a phase closes with a green Linux + macOS run.
- **The Windows code stays and keeps building** (DPAPI, named pipe). It gets a run again when the Windows client resumes.

**Why:** Jon's direction. libsecret is the standard Linux desktop secret API, and every desktop environment provides a Secret Service.
**Rejected:** a file encrypted with a key on the same disk (not OS protection, G1.6); the Linux kernel keyring (doesn't survive a reboot, so a restarted agent couldn't sign itself in).
**Consequences:**
- CI's Linux job runs the checks inside a D-Bus session with an unlocked throwaway GNOME Keyring (`scripts/with-keyring.sh`, `DSX_REQUIRE_SECRET_SERVICE=1`), and the cross-platform matrix is macOS only.
- Windows regressions can go unnoticed until the Windows client resumes, which starts with a Windows run.
- D-49's batching still applies.

### D-54 How shares behave on the server
**Decision (F-6.2):**
- **Access follows the share row.** A mount node is only a pointer in the recipient's tree. Whether they can reach anything depends on the share's status and expiry, checked on every call (F-6.3). When a share ends, its mounts go to trash afterwards, as a courtesy, so the recipient's devices notice.
- **Ending cascades.** Declining or revoking a share ends every re-share made through it. Narrowing it ends the re-shares it no longer allows. A cascaded share is always recorded as *revoked*, since its recipient didn't decline.
- **Only the granter re-signs a share; the owner can revoke any share of their nodes.** The owner can't re-sign someone else's re-share, and needn't.
- **Invites come only from the owner** (a re-share goes to an existing account) and are completed only after the invitee confirms the address. The completing grant must give exactly what the invite promised.
- **Grants are checked against current keys.** That means the granter's current signing key and the recipient's current fingerprint. A key change on either side means a new grant.
- **Expiry is computed, not stored.** A share past its expiry reads as `EXPIRED` and can't be accepted or used.

**Why:** a mount that carried access itself would let a stale or restored mount outlive a revocation. One source of truth makes revocation immediate (F-6.6). An invitee who hasn't confirmed the address might not own it, so completing early could hand the key to the wrong person.
**Rejected:** deleting mount nodes outright (it would break the recipient's journal, and trash is how removals reach devices); letting re-sharers send invites (invites email strangers, so they stay scarce and the owner's).
**Consequences:** the server's scope checks (F-6.3) read `shares` on every call through a share. A restored mount of an ended share shows nothing.

### D-55 The web client is TypeScript, not Blazor WebAssembly
**Decision (F-7.1):** the browser side of DataSynx (the public link viewer, then the admin console) is written in TypeScript in `web/`, bundled with esbuild, and served by `DataSynx.Web`.
- **Crypto:** AES-GCM, HKDF, HMAC and SHA-256 from WebCrypto; BLAKE3 and Argon2id from hash-wasm (WebAssembly builds of the reference C code); zstd decompression from fzstd.
- **Dependencies:** those three at runtime, pinned exactly with a lockfile. There's no framework.
- **Proof:** the formats pass the golden vectors of the independent Python references under Node and in Chromium, Firefox, WebKit (Safari's engine) and Edge (`scripts/browser-golden.mjs`, CI's `web` job).

**Why:** measured in the spike (Chromium 153):
- **Bundle:** the golden suite with every format and primitive is 58 KB minified. A Blazor WebAssembly app starts at several MB of runtime before any code, and `DataSynx.Core` would still need WebCrypto through JavaScript interop.
- **Speed:** AES-GCM opens 357 MiB/s, BLAKE3 hashes 502 MiB/s, and Argon2id at the link floor (64 MiB × 2) takes 334 ms.
- **WebCrypto is asynchronous,** which fits a TypeScript design but needs interop plumbing through every synchronous `DataSynx.Core` reader.

**Rejected:** Blazor WebAssembly reusing `DataSynx.Core` (bundle size and interop, above); pure-JavaScript AES or Argon2 (slower, and not the browser's own constant-time AES).
**Consequences:**
- There are two implementations of the formats a browser needs (names, manifests, envelopes, key wraps, links). Both are held to the same golden vectors, which stay the single source of truth.
- `scripts/check.sh` runs the TypeScript type check and the Node golden suite. CI's `web` job adds the four browsers.
- Only the formats the browser needs are ported. Writing (uploads, commits) stays in the .NET clients.

### D-56 How the browser saves large files, and what the page's policy allows
**Decision (F-7.2):**
- **Downloads stream through a service worker.** The page decrypts, then hands each chunk to its own service worker. The worker serves it as an `attachment` response at a one-time `/dl/<random>` URL, opened by a hidden same-origin frame. Browsers send `<a download>` straight to their download manager, past the worker.
  - Back-pressure runs end to end, so memory stays bounded whatever the size.
  - Without a worker, files up to 256 MB are collected into a Blob; larger ones are refused with an explanation.
- **Folders download as a stored (uncompressed) ZIP64 archive,** written as it streams, so no size or count limits apply and nothing is held whole.
- **The page's content security policy:**
  - `script-src 'self' 'wasm-unsafe-eval'`: `'wasm-unsafe-eval'` lets the page compile WebAssembly (BLAKE3, Argon2id) and nothing else. JavaScript `eval` stays blocked.
  - `frame-src 'self' blob:` (the download frame, PDF previews), and `media-src`/`img-src blob:` for previews.
  - `connect-src` lists only the API and the configured storage origins.

**Why:** the File System Access API exists only in Chromium, and a Blob holds the whole file in memory. Deflating media and already-compressed files in the browser costs more than it saves.
**Consequences:**
- Previews decrypt into memory, so they're limited to 300 MB; larger files are download-only.
- The storage origins download tickets point at must be listed in `Web:StorageOrigins`.

### D-57 How the agent places, syncs and checks shares
**Decision (F-6.5):**
- **Where a share goes.** Accepting puts the share in `Shared with me` at the top of the user's tree, created on first use. The folder is named as the user chooses, or after the owner's address by default, because the recipient can't read the owner's name for the folder. A name already taken gets " (2)", " (3)" and so on.
- **Folders only, for now.** A shared file is listed, but the agent won't accept it: a mount is a folder on disk, and a single shared file needs another way to show up (the desktop app, Phase 8).
- **One engine per mount.** Each accepted folder share runs its own engine and state database through the share. The user's own engine keeps only the mount's folder.
- **A viewer's mount is read-only on disk.** An edit or a new file in it is copied to `<mount name> (my changes)` in the user's own tree, the share's version comes back, and the user is told. Nothing is ever sent up through a viewer's share.
- **Every version by someone else is checked.** In the user's own tree and in a share, an author other than the user must be the owner, or hold an Editor grant traced back to the owner (each grant verified with its granter's pinned key). Their pinned key must sign the version. Otherwise sync stops with an error until a grant arrives that explains it.
  - Through a share, a device sees only the shared subtree. Grants the server lists on nodes outside it are on nodes above it, and their order up there is unknown, so they count as one level.
  - The server gives a version's time in whole seconds, so the end of that second is used.
- **Keys are pinned on first sight.** A share whose granter's keys have changed is not accepted or synced until the user trusts the new keys (`trust-keys`), ideally after comparing safety numbers.
- **The owner's agent completes invites.** Once an invitee has signed up and confirmed the address, the owner's agent seals the grant the invite promised to their keys.

**Why:** the server decides access, but a client never takes its word for who wrote what (encryption.md §4.5). A separate engine per mount keeps each share's state, keys and rules apart, so ending one share stops exactly one engine.
**Consequences:**
- Revoking a share or changing its role takes effect within one check (30 seconds, sooner after each sync round).
- A grant made in the same second as a version can count for that version.
- A grant above the share, ordered wrongly by a lying server, can only widen the check across levels the recipient can't see. The server's own refusal of writes still applies.

### D-58 Revoking re-keys the folder; re-encrypting existing content waits
**Decision (F-6.6):**
- **Revoking from the owner's agent** ends the share on the server at once, then gives the folder a new key in one commit. Its direct children's keys are re-wrapped and their names re-sealed under it.
- **The folder's other shares from the owner** get grants for the new key straight away. Their recipients' agents see the new grant and restart the mount with it. Shares of the folder made onward by recipients can't be renewed by the owner (the grant must be the re-sharer's), so they stop opening until shared again, and the owner is told.
- **Links to the folder stop** (the server compares the link's key generation with the node's) and are listed as needing a new secret. A new secret means a new URL, since the old secret could open the old key.
- **Files are not re-keyed.** A file's versions are sealed under its key, so a new key would orphan its history. A shared file's revocation relies on the server no longer serving it.
- **"Re-encrypt existing content" moves to the backlog.** It means new keys for every node in the subtree and uploading every file again, and it would make old versions unreadable unless old keys were kept. It needs its own design and a long-running job the desktop app can show.

**Why:** what matters most is that the revoked person gets nothing new: the server stops serving them at once, and the re-key keeps new names and new files directly in the folder from them even if they kept keys. Re-encrypting everything costs a full re-upload for content they could already have copied.
**Consequences:** a former recipient who kept keys and got hold of the stored data (from the server or a store) could still read content from before the revocation, and anything later added inside a subfolder they knew. encryption.md §1 lists this as an accepted limitation.

### D-59 The admin console is a page of the web host, with the admin's session in the tab
**Decision (F-7.3):**
- **One page at `/admin`,** served by `DataSynx.Web` under the same content security policy as the link viewer, never cached. It calls only `AdminService`, over gRPC-Web, from the origins in `Web:Origins`.
- **The session token lives in `sessionStorage`:** one tab, gone when the tab closes, and sent only as a bearer token to the API. The server's idle (30 minutes) and absolute (12 hours) limits still apply.
- **New admins set up from a link** (`/admin#/setup/<token>`). The token stays in the fragment, so the web host never sees it.
- **The console enforces nothing.** Roles are the server's to check. The console hides only the admins page from non-owners, and shows any refusal as the server words it.
- **System health** is a new read-only call (`GetSystemHealth`, support and up, audited) built from what the server already knows. There's no separate monitoring agent.

**Why:** an HttpOnly cookie would mean the API setting cookies across origins for a bearer-token API. A token in the tab's storage is exposed only to script on the console's own origin, and the policy allows no script but the console's own. Keeping it per tab means closing the tab is signing out.
**Consequences:**
- Anything that can run script on the web origin could read the admin session. F-7.4's integrity checks and published hashes are what make the served script verifiable.
- The browser test needs Playwright and the built pages. It runs in `scripts/check.sh` (the pre-push check) and is skipped elsewhere.

### D-60 Web hardening: integrity, published hashes and abuse reports
**Decision (F-7.4):**
- **Subresource Integrity on every page.** The build hashes each page's script and stylesheet (SHA-384) into its `integrity` attribute.
- **Published asset hashes.** `asset-hashes.json` lists the SHA-256 of every served file, and a release publishes it. The web host refuses to start unless `wwwroot` matches it exactly: nothing missing, changed or unlisted. It also serves the file for anyone to compare.
- **Reach of the web host.** The host now references `DataSynx.Core`, for SHA-256 only. The architecture rules allow that, and the host still has no path to `DataSynx.Keys`.
- **Extra headers.** HSTS over https and `Cross-Origin-Resource-Policy: same-origin`, on top of F-7.2's policy. No third-party scripts, as before; the policy forbids them anyway.
- **Abuse reports.** `LinkService.ReportLink` is anonymous and rate-limited. It stores the link ID, a category (malware, phishing, illegal, copyright, other), up to 1000 characters of the reporter's words and the reporter's network prefix (migration 0025). Support and up read the queue; operators take the link down or dismiss, which resolves all of that link's open reports. A plain takedown resolves them too. Nothing about a link's content is ever in a report.
- **Rate limits on link endpoints** were done in F-6.7 and are unchanged.

**Why:** the page that decrypts links and the admin console are only as trustworthy as the script served. SRI stops a changed file from running even if the host's check were bypassed (for example, a cache in front of it). The published hashes let anyone check the deployed site against the release. The server can't see what a link holds, so reports are how abuse reaches operators.
**Consequences:**
- Changing `wwwroot` means rebuilding.
- The pages and the admin session are protected against a changed file, but not against a changed build. Reproducible builds and signed releases (F-9.x) close that gap.
- An operator judging a report may need the link from the reporter; the runbook covers it.

### D-61 How the desktop app works with the agent (Phase 8)
**Decision:**
- **The agent runs in the background; the app is its window.** `datasynx-agent serve` is a long-running process, started at login (a login item on macOS, an XDG autostart entry on Linux). It serves the local API from the start, whether or not anyone is signed in. The desktop app starts it if it isn't running.
- **The app does nothing itself.** Every action goes through the agent's local API, including sign-up, sign-in with MFA, showing and confirming the recovery key, and choosing the folder and initial selective sync (G3.5). The app references only `DataSynx.Protocol`.
  - Signed out, the API answers status (`SIGNED_OUT`) and the onboarding calls; the sync calls are refused (`FAILED_PRECONDITION`).
  - After sign-in, the sync session starts. After sign-out or a session that ends, it stops and the agent waits again.
- **The local API's token is in a file, no longer in the OS secret store.** `agent-ipc-token` is mode 0600 in the agent's data folder (mode 0700), beside the socket. A new random token is written at each start.
  - **Why:** on macOS a keychain item made by one program prompts when another reads it, so the app couldn't connect silently. The token isn't a device secret (G1.6): it's made fresh at each start and only gates a socket that is already this user's alone.
- **The chosen folder and server** are kept in `settings.json` in the data folder; nothing in it is secret.
- **Platforms:** macOS and Linux now. The Windows host and Explorer integration (F-8.10, F-8.11) are deferred with the Windows client (D-53). Linux desktop integration is added as F-8.15.
- **Desktop toolkit:** Avalonia 12 with MVVM (CommunityToolkit.Mvvm). The UI is tested headlessly with Avalonia.Headless on xUnit v3, against a fake local API.

**Why:** a background agent keeps syncing when the window is closed, and one process owns the keys and the session. The UI can then crash, update or be replaced without touching sync.
**Consequences:**
- Onboarding needs local API calls that the CLI did directly. The CLI's `signin` and `signup` keep working, for headless use.
- A process running as the same user can read the token file, just as it could reach the keychain item or the socket. That is the same trust boundary as before.

### D-62 Checks once per stage; quick hooks
**Decision (Jon, 2026-11-24):** the full local check and CI were running after every change (over 20 minutes each). Instead:
- **While building**, each item's own tests (and the tests of what it touches) run locally, with its mutation checks. Pushes go straight to `main`.
- **Once per stage** (a PLAN phase, or a smaller group of items declared in SESSION-LOG), `scripts/check.sh --full` and an on-demand CI run (`gh workflow run ci.yml --ref main`) go once. Every failure is fixed, then the stage's items are ticked with the run's ID. A red result is fixed before the next stage.
- **Hooks:** the pre-commit hook stays. It is a gitleaks scan of the staged changes, takes well under a second, and is the main guard against committing a secret (G1.7; this repository has had leaked keys before, A1). The pre-push hook no longer runs the full check; it scans only the commits being pushed for secrets, also in under a second.
- **Trade-off:** a break can sit on `main` until the stage ends. Mitigated by running the tests of everything an item touches, and by the stage-end run fixing it before more is built on top.
- **Supersedes** D-48's "the full local check gates every push"; CI stays on demand.

### D-63 Client diagnostics go through the API
**Decision (Session 44, for F-8.14):** clients send opt-in crash reports and usage counts to the server they sign in with (`DiagnosticsService.Report`), not straight to an OTLP collector.
- **Why:** clients don't know the operator's collector, and shouldn't need a route to it. With the API in between, the server decides what it takes: a strict allow-list of versions, OS names, .NET type and method names, and bounded counts. That leaves nothing a user named or typed. The report then joins the server's own OpenTelemetry pipeline (a structured log entry per crash, counters for the rest), which is what clients.md §5 asked for.
- **Anonymous:** no account, device or install ID is sent, and the call needs no sign-in. It is rate-limited per network (30 an hour), and nothing is stored in the database.
- **On the device:** off by default. Crash reports wait in the agent's data folder and are deleted unsent unless the user has opted in. The app drops its own reports there for the agent to send.
- **Not included:** exception messages, file or source paths, stack-frame line numbers, and anything else free-form.

### D-64 The Finder extension reads a badges file and opens app links
**Decision (Jon, Session 45, for F-8.9):** the Finder Sync extension doesn't talk to the agent. Its badges come from `badges.json`, which the agent writes into the app group's container. Its menu items open `datasynx:` links, which the app already handles (F-8.7).
- **Why:** a Finder extension must be sandboxed, and a sandboxed extension can reach only its app group's container. A file there needs no IPC client in Swift, and no second way into the agent. The menu reuses the app's link handling, so every action still happens in the app, where the user confirms it.
- **The file:** the agent's state, plus paths still syncing and paths that need the user, relative to the sync folder. Lists are capped at 10,000 paths each, beyond which the whole folder shows as syncing. The file is rewritten only when it changes, is readable by the user alone, and is marked "stopped" when syncing stops. Its format is versioned and fixed by a fixture that both the agent's C# tests and the extension's Swift tests check.
- **The menu:** Share with DataSynx…, Make a DataSynx link…, Version history…. "Copy link" opens the link page rather than making a public link silently. "Exclude from sync" and "Show in DataSynx" from clients.md are left out for now.
- **Needs A3:** a signed release uses the group `<Team ID>.com.datasynx`. Builds use `group.com.datasynx` until then, so loading the extension in Finder is checked by hand on a Mac once A3 is in place.
- **Changes:** clients.md said the extension would use local IPC; this replaces that.

### D-65 Releases are signed and notarised in CI, and published by hand
**Decision (Session 46, for F-8.12):** macOS releases are built, signed with the Developer ID and notarised by `release.yml`, in a temporary keychain deleted at the end of each job. A version tag creates a **draft** GitHub release, never a published one; Jon checks it and publishes it himself. A hand-started run only keeps the DMGs as artifacts.
- **Why:** publishing needs Jon's say-so (CLAUDE.md), and a draft keeps that a separate, deliberate step even when a tag is pushed.
- **Notarisation** uses an App Store Connect API key, not an Apple ID password, so nothing tied to Jon's personal sign-in is stored.
- **Hardened runtime:** .NET needs JIT (`allow-jit`, `allow-unsigned-executable-memory`). Library validation stays on, because everything in the bundle carries the same signature. No debugging exceptions.
- **One DMG per architecture** (Apple Silicon, Intel) rather than a universal app: .NET publishes per runtime.
- **The app group** is `<Team ID>.com.datasynx` in signed builds (D-64).


### D-66 A native SwiftUI app on macOS; Avalonia for Linux and Windows; macOS 15 minimum
**Decision (Jon, Session 48):** on macOS, the desktop app is a native SwiftUI app built from an Xcode project (`native/macos`), replacing the Avalonia app there. The Avalonia app (`DataSynx.Desktop`) stays for Linux and, later, Windows, restyled to the same layout. The native app needs **macOS 15 Sequoia or later**. Supersedes D-03 for macOS, and amends D-25's macOS 14 minimum.
- **Why:** Jon found the Avalonia UI poor on the Mac, and asked for an intuitive, Mac-native app.
- **Layout (Jon approved the clickable mockup, Session 48):**
  - A menu-bar popover for quick status.
  - A main window with a sidebar (Overview, Sharing, Problems, History & Trash, Security) and segmented tabs inside the sections that group lists (Sharing → Shared with Me / Shared by Me / Links; Problems → Conflicts / Can't Sync / Waiting for You; History → Version History / Deleted Files / Removed from This Mac; Security → Password & Recovery / New Devices / Contacts).
  - A standard Settings window (⌘,) with General, Account, Devices, Sync and Network tabs. Changes apply at once, with no Save button.
- **Same architecture (G3.5):** the app holds no sync logic and talks only to the agent's local API (`datasynx.agent.v1` over `agent.sock`, with the token from `agent-ipc-token`), as the Avalonia app does. The agent is unchanged.
- **gRPC in Swift:** grpc-swift 2 with its NIO transport over the Unix socket, plus swift-protobuf (Apple, Apache-2.0, actively maintained). grpc-swift 2 needs macOS 15, which is why the minimum moved. Apple's security updates for macOS 14 ended in September 2026, and the supported releases are now 15, 26 and 27. The generated Swift code is committed; `native/macos/generate-protos.sh --check` in CI proves it matches the .proto.
- **Testable core:** the agent client and the screen models are a Swift package, `DataSynxKit`, tested with `swift test`. Its tests use a fake agent served over a real Unix socket, plus a wire test against the real agent. The SwiftUI views stay thin.
- **Packaging:** `make-app.sh` builds the Xcode project unsigned. It then adds the self-contained .NET agent and signs inside out with the same entitlements and identity as before (D-65), so `make-dmg.sh`, `release-local.sh` and `release.yml` work as they did. The Finder extension (D-64) becomes a target of the Xcode project.
- **Rejected:** grpc-swift 1.x, which would keep macOS 14 but is in maintenance mode; hand-writing an HTTP/2 client; and keeping Avalonia on macOS with a new theme.

### D-67 Finder's badges file lives in the agent's data folder, not the app group's container
**Decision (Session 48, for F-8.9/F-8.12):** the agent writes `badges.json` to `~/Library/Application Support/DataSynx/Finder/`, a folder that holds nothing else. The Finder extension stays sandboxed, with one read-only exception for exactly that folder (`com.apple.security.temporary-exception.files.home-relative-path.read-only`). The app group is gone: neither the app, the agent nor the extension claims one, and `DSX_APP_GROUP` is removed from the build. Amends D-64's file location and D-65's app group.
- **Why:** with 0.9.1 on Jon's Mac (macOS 27), the agent couldn't write into `~/Library/Group Containers/642GVV48WY.com.datasynx`, so there were no badges. macOS protects group containers and refused it (`TCC denied kTCCServiceSystemPolicyAppDataDetailed`, "requires indirect object have an associated app bundle": the container's owner is the extension). Probes signed with the Developer ID, hardened runtime and the group entitlement were refused too, even notarised, as an app's child and as the app itself. Only a provisioning profile would authorise the claim, and the agent is a bare executable, which can't carry one.
- **Safety:** the exception is read-only and covers one folder, which holds only the badges (paths relative to the sync folder, and the sync state). A probe with the same exception read `Finder/badges.json` but was refused the `agent-ipc-token` beside it. The extension still has no network and no access to the user's files. The file stays readable by the user alone (mode 600).
- **Rejected:** a Developer ID provisioning profile for the group (the agent couldn't use it, and it adds a portal step to every build); having the Swift app write the file (it has the same container problem); talking to the agent over IPC from the extension (D-64 chose no second way into the agent).

### D-68 App updates come from GitHub Releases
**Decision (Jon, Session 48, Q22, for F-8.13):** desktop apps look for updates in the repository's GitHub Releases: one feed for every install, whichever server it uses. Not a feed hosted beside each operator's server.
- **Only published releases count.** `release.yml` and `release-local.sh` make drafts (D-65), which the update check never sees, so nothing reaches users until Jon publishes a release.
- **Signed twice:** each download is signed and notarised for the OS (F-8.12), and carries Sparkle's EdDSA signature, checked against the key in the app before anything is unpacked (`SUVerifyUpdateBeforeExtraction`). A changed or substituted DMG is refused. The private key is in Jon's keychain and, for `release.yml`, a GitHub secret (A16).
- **The repository goes public (Jon, 2026-11-28).** GitHub serves a private repository's releases only to signed-in users, so installed apps couldn't reach them. Jon chose to make `data-synx` public rather than keep a separate public releases repository. Jon flips the visibility himself (A15). Before that, every pushed branch was scanned: `main` and `legacy-2022` have no secrets; the old leaked keys (rotated in A1) survive only on Jon's local `master`, which is never pushed (A14).
- **macOS uses Sparkle, not Velopack (Jon, 2026-11-28).** Amends D-14 for macOS. The Mac app is native Swift (D-66) and Velopack has no Swift library; Sparkle 2 (MIT) is the standard updater for native Mac apps, with an EdDSA-signed feed. Windows and Linux keep Velopack (D-14).

### D-69 Deleting an account: 7 days to change your mind, then nothing left
**Decision (Jon, Session 48, approving the F-3.9 mockup):** asking to delete an account doesn't delete anything for 7 days. Signing in during those days offers to keep it, which puts everything back; after them, everything of the account goes, and a check confirms it.
- **Asking** needs the password again and, with two-step verification on, a code (authenticator or backup). Every device is signed out at once. Wrong passwords and codes count towards the sign-in lockout (F-3.7).
- **During the 7 days** the account's shares and links are **paused, not ended**: nothing can be read, written, shared onward or linked through them, and nobody can share with the account. That's what makes keeping the account a full undo. Recipients see the folder as paused, with the date, and their copy stays on their computers. (This changes what `DeleteAccount`'s note in the protocol said: "shares revoked at once".)
- **Signing in meanwhile:** only after a correct password and second factor (so it reveals nothing to anyone else) the server answers with the deletion date and a single-use, hashed, 15-minute token instead of a session. Keeping the account with it cancels the deletion and finishes the sign-in. Administrators (support and up) can cancel a deletion at the user's request, with a reason in the audit trail; they can never start one.
- **Day 6:** a reminder email. **Day 7** (the Workers' maintenance pass): the account's shares end exactly as a revoke ends them (re-shares made through them too, recipients' mounts to their trash); every object it stores, in any store, is queued for deletion in the same transaction that deletes its rows. Then a check: no rows of the account left, nothing queued, and nothing under its prefixes in any store. Only then does the last email go and the address get forgotten. Until it passes, the problem is recorded and the check runs again each pass.
- **Kept:** the daily usage records (D-31, for billing) and the admin audit trail, by account ID only. The address can sign up again as a new account.
- **Emails** (requested, to each person it shares with, the day before, done, kept) are HTML with the app icon embedded in the message (`cid:`), plus plain text. The server can't read names, so none names a file or folder. The Workers host needs `App:PublicBaseUrl`, as the API does.
- **Files on people's computers are never touched**, the deleting account's or anyone else's, except that a recipient's mount of an ended share goes to their trash, as for any revoked share.
- **Rejected:** deleting at once (no way back from a mistake or a stolen session); ending shares on day 0 (keeping the account couldn't restore them without everyone re-sharing); a cancel link in the email (a forwarded email would cancel it, and it would bypass the password).

### D-70 Master keys in a key service: Vault built in, cloud KMS as adapters, and moving by re-wrapping
**Decision (Session 49, F-2.10; Jon: "lets keep going"):** the server's master key can live in HashiCorp Vault or OpenBao (Transit), AWS KMS, Azure Key Vault or Google Cloud KMS, as well as in the local keyring. In every case the key never leaves the service; it only wraps and unwraps 32-byte data keys, each bound to its secret's purpose.
- **Where the code lives:** the keyring and Transit (plain HTTP, not cloud-specific) are in `DataSynx.Secrets`. The three cloud adapters are each their own assembly, `DataSynx.Secrets.Adapters.Aws`/`.Azure`/`.Gcp`, because cloud SDKs may live only in adapter assemblies (G3.1, G3.6). Each registers its kind with `AddServerSecrets`; the API and Workers register all three. A host without an adapter says so when it's configured.
- **Binding the purpose:** Transit and Cloud KMS as associated data, AWS KMS as the encryption context `dsx:purpose`, and Azure Key Vault (whose wrap has no associated data) by wrapping the data key with SHA-256 of the purpose and checking it on unwrap.
- **Which key an envelope names:** what the service needs to unwrap it later, so a change elsewhere can't silently break it. AWS records the key's ARN, never the alias; Azure the key version; Transit and Cloud KMS the key (their versions are inside the ciphertext). So rotating inside Vault, AWS or GCP needs nothing, and rotating in Azure is followed by a re-wrap.
- **Start-up check:** each host connects (resolving an alias or the current Azure version) and wraps and unwraps a test key; failing that, it doesn't start. Settings a provider doesn't take are refused.
- **Moving** (to another provider, or another key): the old provider is configured as `ServerKeys:Previous`, its envelopes still open, and the Workers' maintenance pass re-wraps every envelope column and every export header onto the new one, logging how many are left. A test fails if a new envelope column appears that the step doesn't cover. This also finishes keyring rotation, which F-2.6 left to a re-wrap job that hadn't been built.
- **Exports:** an export's frames aren't bound to its wrapped key, so its header is rewritten (a new object, then the old one deleted) without decrypting it. What an export holds is as it was, so restoring a pre-move export after the old provider is gone loses that account's TOTP secret; backup codes still work.
- **Proof:** one conformance suite for every provider, run on each check against OpenBao, local-kms and Lowkey Vault, and against an in-process Cloud KMS stand-in (there's no emulator). Two emulator gaps are declared, not faked (D-36): local-kms doesn't authenticate its ciphertext header, and Lowkey Vault checks different key operations. The ticking gate is the real-service runs: HashiCorp Vault's own dev server (no setup) and AWS, Azure and GCP after Jon's actions A17–A19, all through OIDC, with no long-lived keys in GitHub.
- **Rejected:** the cloud SDKs inside `DataSynx.Secrets` (breaks G3.6); the vendors' gRPC client for Cloud KMS (pulls in gRPC, IAM, Location and LongRunning packages for two REST calls); recording an alias or an unversioned Azure key (a later change to either would make every envelope unopenable); re-exporting instead of rewriting export headers (unchanged accounts get no new export, so old ones would never move).

### D-71 Linux packages: an AppImage and a tarball, with the agent started through the AppImage
**Decision (Session 50, F-8.17):** Linux releases carry an AppImage and a tarball for x64 and arm64, unsigned, built from the same folder (the app at the top, the self-contained agent in `agent/`).
- **The agent runs from a mount of its own.** An AppImage's mount lives only as long as the process it started. So the app starts the agent as `<the .AppImage> agent serve`, the login items and the menu entry name the `.AppImage` file (`$APPIMAGE`, trusted only when the process runs inside `$APPDIR`), and the menu icon is copied out of the mount.
- **Children don't inherit the app's descriptors** (close-on-exec before each start, Linux). Found by the package check: the agent held the runtime's keep-alive pipe, so the app's mount never went away.
- **Pinned tools:** appimagetool 1.9.1 and the type-2 runtime 20251108 by SHA-256, never the moving `continuous` tag.
- **Rejected:** one shared folder for the app and agent (two `Microsoft.Extensions.*.Abstractions` assemblies differ); starting the agent straight from the app's mount (it would lose its files when the app quits); `.deb`/`.rpm` packages and Flatpak (more formats to keep working; Flatpak's sandbox would need portals for the sync folder); signing (AppImage signatures aren't checked by desktops).

### D-72 Open source under the MIT License
**Decision (Jon, 2026-11-29: "make this a very permissive license"):** the repository is licensed under MIT, copyright WCKDRZR Ltd (`LICENSE`). Anyone may use, modify, redistribute and sell it, provided the notice is kept; there is no warranty.
- **Why MIT:** among the most permissive standard licenses, short and widely understood, and the same family as the dependencies G6 allows (MIT, Apache-2.0, BSD), so there are no compatibility problems.
- **Rejected:** Apache-2.0 (permissive too, but longer, with patent and notice conditions); public-domain dedications such as the Unlicense or 0BSD (not recognised in every country, and no notice requirement at all).

### D-73 Deployment: three images, compose with Caddy, a Helm chart, and one E2E suite for every install
**Decision (Session 51, F-9.1):** the server ships as three OCI images (API, Workers, web host) built by one Dockerfile, installed either with docker compose on one server or with a Helm chart on any Kubernetes. One deployed-stack E2E suite (`deploy/test/e2e.sh`) proves every install; only a few commands differ per install (confirm an address, take the API away and back).
- **Images:** framework-dependent on Microsoft's chiseled ASP.NET image (`-extra`, for ICU and time zones): non-root, no shell or package manager, read-only root filesystem in the chart. Built on the build machine's architecture and cross-published for amd64/arm64.
- **The API behind a proxy:** cleartext HTTP/2 on 8080 for everything, gRPC and browsers' gRPC-Web alike (the proxy or ingress terminates TLS and speaks h2c upstream); HTTP/1.1 on 8081 only for health probes. Only the proxy's own address is trusted for `X-Forwarded-For` (compose pins Caddy's address; the chart takes the ingress network).
- **compose:** Caddy for automatic TLS; secrets in a 0600 `secrets.env` written once by `init.sh` (which refuses to overwrite it: a new keyring would orphan the stored credentials); an optional bundled SeaweedFS (`compose.storage.yaml`) for a fully on-prem install.
- **Helm:** separate Ingresses for the API and the web host so each can carry its controller's annotations; secrets from an existing Secret or values; `customCA` and `hostAliases` for private CAs and split DNS on-prem.
- **Migrations:** the API and the Workers both migrate at start under the existing advisory lock, so start order doesn't matter and nothing crash-loops waiting.
- **Fixes this needed:** publishing the web host produced `.br`/`.gz` copies that its integrity check refused (it could never start once published), so publish compression is off; Npgsql's default GSS encryption probe needs libgssapi, absent from the images, so it's off unless a connection string sets it. `add-store` takes `--settings-json` (settings aren't secret) for containers without a shell to copy a file into; credentials stay file-only (`/dev/stdin` works).
- **Not yet:** publishing images to a registry (with the CD pipeline, F-9.2); the reference Terraform and the two-cloud runs (F-9.1b).
- **Rejected:** a self-contained image per host (bigger, and the runtime would be patched only by rebuilding); an nginx or Traefik container in compose (Caddy does TLS with no extra configuration); one Ingress for both hosts (the API needs different annotations); keeping the keyring as a mounted file in compose (the non-root container can't read a 0600 host file; an env file read by Docker can).

### D-74 Disaster recovery: devices outlive a restore, and exports carry the server's secrets
**Decision (Session 52, F-9.6; found by the drills):**
- **Rewound history is detected, not resumed.** Change-feed cursors are `c2.<position>.<fingerprint>`, the fingerprint naming the journal entry at that position (its time in microseconds and the random end of its node ID). A cursor past the head, or whose position now holds another entry (commits made since a restore reuse positions), gets `reset_required` with the new `rewound` flag (additive, `ListChangesResponse` field 6). Older `c1` cursors still work.
- **On `rewound`, the agent distrusts its merge base.** After the fresh snapshot it forgets every Synced entry the Remote tree doesn't match exactly (gone, deleted, moved, renamed, another version) and logs event 5013. The planner then uploads what's only local and keeps a differing local file as a conflicted copy. Before this, a database restore made every device delete or revert the changes made after the backup (G2.1).
- **Exports carry the server's secrets** (format 2): the `server_secrets` rows (the password pepper, the PreLogin salt key, token-signing keys), still sealed under the master key. Without them a fresh database made its own pepper and no restored account could sign in. On restore: added if missing; accepted if the same (compared opened, in constant time); replaced only while no account exists (a fresh database's own); refused if accounts here depend on different ones. Restored secrets are sealed again under the current key (an export from before a key move opens with `ServerKeys:Previous`). Format 1 is still read.
- **`restore-namespace --all`** finds each account's newest export in a store (an operator who lost the database knows no account IDs) and skips accounts already present, so it can run again.
- **Backups for compose:** `backup.sh` dumps the database before copying the bundled store (objects outlive their last reference by the pack grace period, so the copy holds everything the dump needs) and records `SHA256SUMS`; `restore.sh` checks them and the master keyring first and restores the store only when asked.
- **Proof:** `deploy/test/compose-dr.sh` (both drills on a real install with real devices), in CI's deployment job; unit and integration tests for the cursor, the server's rewound answer, the agent's forgetting, and the secrets' restore rules.
- **Rejected:** a server "epoch" bumped by restores (a restore is a database operation the server doesn't see); treating every reset as rewound (after history compaction a missing node really was deleted); a separate server-secrets export (one file per account is self-sufficient and needs no ordering); copying the export's envelopes verbatim (a moved master key would leave them unopenable).

### D-75 Releases name clients and server; server images published; the Windows client resumes
**Decision (Jon, 2026-12-02):** "ensure that the linux, windows and MacOS latest builds are published to Github … more clearly named clients"; server images published with each release ("Yes, publish images"); and the Windows client built in full ("Create a windows build (installer, signing and Explorer integration)"), ending D-53's deferral.
- **Names:** desktop apps are `DataSynx-Client-<version>-<os>-<arch>.<ext>`; the server's install files are `DataSynx-Server-<version>.tar.gz`. The update feeds keep their names (`appcast-<arch>.xml`), so installed apps find updates whatever the DMG is called.
- **The server bundle** holds `compose/` (with `VERSION`, so `init.sh` points `.env` at that release's images) and `helm/datasynx` (the chart, its version and default tag set to the release). Local state (`.env`, `secrets.env`, `storage/`, `backups/`) and `compose.build.yaml` never go in. Installing needs no clone or build.
- **Images** go to `ghcr.io/jonathanfarina/datasynx/{api,workers,web}:<version>` and `:latest`, amd64 and arm64, pushed by `server-images.yml` only when a release is **published** (a draft has no visible side effects). This part of F-9.2 is split out as F-9.2a; staging, promotion and rollback stay in F-9.2.
- **compose.yaml pulls; building is opt-in:** the build sections moved to `compose.build.yaml`. The Helm chart's default registry is ghcr.io/jonathanfarina.
- **The developer stack is `compose.dev.yaml`**, so the root file can't be mistaken for a server install.
- **Windows:** F-8.10, F-8.11 and F-8.16 (and F-8.22 after) are no longer deferred; Windows rejoins the cross-platform runs as its work starts. Windows can only be run on GitHub's Windows runners (or a Windows machine of Jon's), not in the local CI on the Mac.
- **Unsigned at first (Jon, 2026-12-02: "lets just build it and publish the binaries to Github Releases").** The Windows client ships unsigned: a per-user Setup.exe (no admin rights) and a portable zip, `DataSynx-Client-<version>-windows-<x64|arm64>`. Users see SmartScreen's "Run anyway" and an "Unknown publisher" prompt; Smart App Control, where it's on, blocks unsigned apps outright. Hence no MSIX (refuses unsigned packages), and the Explorer menu items sit under "Show more options" on Windows 11 (the top-level menu needs a signed package). A personal code-signing certificate (A21, Jon's own name, not WCKDRZR's) is an optional later upgrade that changes nothing else.
- **Rejected:** pushing images when the tag's draft is made (they'd be public before Jon publishes); a git clone as the documented install (needs the build toolchain and builds on the server); keeping the root file named `compose.yaml` (it read as the server install).

### D-76 No per-file status icons in Windows Explorer
**Decision (Jon, 2026-12-02: "re:Windows we can do B - Skip per-file icons on Windows"):** the Windows client shows sync status in the app and its notification-area icon only. Explorer gets the navigation-pane entry and the right-click items (F-8.11), not badges on files.
- **Why:** native per-file status needs the Cloud Files API, which means converting every synced file into a Cloud Files placeholder and re-marking it after each write: a change to how users' files are stored on disk (G2), for a cosmetic gain. Overlay-icon handlers are no better (a native COM DLL loaded into Explorer, and 15 slots shared with OneDrive and Dropbox).
- **Consequences:** F-8.11 is complete without status icons. On-demand files (Phase 10, D-16) would bring the Cloud Files API in anyway; status icons can be revisited then.
- **Rejected:** Cloud Files placeholders now; overlay icons.

