# Guardrails

These rules apply to every line of DataSynx, whoever writes it (Jon, Claude, or any future contributor). A change that breaks a guardrail isn't merged, even if it "works". Where possible each rule is **enforced by automation**, marked 🤖.

Changing a guardrail requires a new entry in [DECISIONS.md](DECISIONS.md) approved by Jon.

---

## G1. Security & privacy (non-negotiable)

1. **Plaintext never leaves the client.** File contents, file names, folder names and extended attributes are encrypted on the device before any network call. 🤖 *"Server is blind" canary test (F-9.4).*
2. **The server can never decrypt.** Server-side code (Api, Workers, the Web *host* and admin console) never references **`DataSynx.Keys`**, the project that holds the user key hierarchy (key unwrapping, node keys, chunk keys, share and link keys), and no server component receives the password, the KEK, the AMK, an unwrapped node key or a link secret. Only code that runs on the user's side (agent, desktop app, the in-browser link viewer bundle) may decrypt. 🤖 *Architecture test: `DataSynx.Api` and `DataSynx.Workers` can't depend on key-handling namespaces.*
3. **Crypto only via `DataSynx.Core.Crypto`.** No other namespace calls `AesGcm`, `HKDF`, `RandomNumberGenerator`, libsodium, or any hash used for security. No home-grown primitives. 🤖 *Architecture test + banned-API analyzer.*
4. **Sharing is key handover, never server access.** Shares are sealed to the recipient's identity key. Public-link secrets live only in the URL `#fragment` and are never sent to, logged by or stored on the server. Permissions are enforced server-side *and* verified client-side via signed grants.
5. **Nonces are random and keys are single-purpose.** Never derive or reuse a GCM nonce. Every derived key uses a unique, versioned HKDF `info` label.
6. **Secrets are never logged**, put in exception messages, serialised to telemetry, or written to disk unencrypted. On devices, secrets live only in the OS keychain/DPAPI/Secret Service (Linux, D-53). 🤖 *Log-scrubbing tests; Roslyn analyzer flags logging of `SecretBytes`-typed values.*
7. **No credentials in the repo. Ever.** Cloud keys, connection strings, signing certs and `.env` files come from the admin store registry (encrypted), secret providers or untracked local config. 🤖 *gitleaks in pre-commit and CI; the build fails on a hit.*
8. **Constant-time comparison** for MACs, tags, tokens and verifiers (`CryptographicOperations.FixedTimeEquals`).
9. **TLS everywhere**, with certificate validation on. There is no "ignore cert errors" flag, even in debug builds. Development uses mkcert or real certificates.
10. **Least privilege.** Transfer tickets are scoped to one object, one method and a TTL of 15 minutes or less. Cloud credentials used by the API can't list or delete. Only workers can.
11. **Formats are versioned and covered by golden test vectors.** Changing bytes on disk or on the wire means bumping the version and keeping a reader for every previous version. 🤖 *Golden-file tests.*

## G2. Data safety

1. **Never lose user data.** No code path deletes or overwrites local data the server doesn't already hold a version of. Ambiguity becomes a *conflicted copy*, never a silent overwrite.
2. **Atomic writes only**: temp file on the same volume → verify the whole-file hash → atomic rename/replace.
3. **Sync-initiated local deletes go to the DataSynx local trash** (7 days), not to permanent deletion.
4. **Server deletes are soft.** Version history and trash are retained for the policy period. Physical blob deletion happens only in GC, after a grace period.
5. **The mass-delete guard can't be disabled** by configuration in release builds.
6. **Verify everything on read**: GCM tag, chunk ID recomputed from the plaintext, whole-file hash, and version MAC.

## G3. Architecture boundaries

1. **Cloud SDKs only in `DataSynx.Storage.<Provider>`.** No other project references AWSSDK, Azure.Storage or Google.Cloud.Storage. 🤖 *Architecture test.*
2. **The client never knows the provider.** It executes `TransferTicket`s only. 🤖 *`DataSynx.Transfer` can't reference `DataSynx.Storage.*`.*
3. **Every provider passes 100% of the storage conformance suite** before it's marked done, and on every CI run after that.
4. **OS-specific code lives behind interfaces** (`IFileSystemWatcher`, `ISecretStore`, `IFileIdentity`, …), and there's a real implementation per OS. A fake is acceptable only in tests.
5. **The UI holds no sync logic.** All behaviour is in the agent and reached through the local API.
6. **The control plane stays cloud-agnostic** (D-29). Nothing outside an optional adapter assembly may require a cloud-specific service (managed queue, cloud KMS, cloud email…). Each such adapter has a portable default. 🤖 *Architecture test.*
7. **Dependency direction** (explicit allow-list in `tests/DataSynx.Architecture.Tests/ArchitectureRules.cs`): `Core` ← `Keys` ← `Sync`/`Transfer` ← `Agent`. `Desktop` references only `Protocol` and `Web` only `Protocol` + `Hosting` (they talk to the agent and API over gRPC). `Hosting` (shared telemetry/config bootstrap) references nothing in DataSynx and is used by every host process. `Core` ← `Storage` ← `Storage.<Provider>` ← `Api`/`Workers` (composition roots). A new project fails the build until it's added to the allow-list deliberately. 🤖

## G4. Performance & resource budgets

1. **Streaming only.** No API reads a whole file into memory. Buffers come from `ArrayPool`/`MemoryPool`, and channels are bounded.
2. **Agent memory < 300 MB RSS** during a 50 GB upload. 🤖 *Nightly large-file test asserts it.*
3. **Local pipeline ≥ 1 GB/s** for incompressible data on Apple Silicon, and **≥ 500 MB/s** on a CI runner. 🤖 *BenchmarkDotNet; a regression over 10% fails the nightly run.*
4. **Small-edit end-to-end p95 < 5 s** (target p50 < 2 s). 🤖 *E2E latency test.*
5. **Idle agent:** < 1% CPU, no polling loops. Wake-ups are driven by events or the server stream.

## G5. Definition of Done (for ticking any PLAN item)

A PLAN item can only be ticked when **all** of these are true:

- [ ] The acceptance criteria in PLAN.md are met **and demonstrated by automated tests** (unit + integration; E2E where the item touches sync behaviour).
- [ ] At the end of the item's stage (D-62), the full local check is green (`scripts/check.sh --full`: every test, with PostgreSQL and the S3/Azure/GCS emulators required) and so is an on-demand CI run (macOS and Linux; Windows while the Windows client is deferred is not required, D-53). Until then the item is marked *built*, not ticked.
- [ ] No `TODO`, `NotImplementedException`, stub, hard-coded value or mock standing in for real behaviour in production code. Anything deferred is a new PLAN item.
- [ ] Docs are updated if behaviour, format or architecture changed (including DECISIONS.md if a decision was made).
- [ ] Security-relevant changes were checked against G1, and the commit message says so.
- [ ] `PLAN.md` is ticked with the date and commit SHA, and `SESSION-LOG.md` has an entry.

"Fully working, not a prototype" means exactly this: **every ticked item is production-quality and proven by tests.**

## G6. Code quality

- .NET 10, C# latest, **nullable enabled, warnings as errors**, analyzers on (`AnalysisLevel=latest-recommended`), `.editorconfig` enforced. 🤖
- Central package management (`Directory.Packages.props`). Dependencies are pinned, licensed MIT/Apache-2.0/BSD (or Jon approves), actively maintained, and scanned for known vulnerabilities. 🤖
- Public APIs have XML docs. Complex algorithms (chunker, planner, GC) have design notes in `docs/architecture`.
- Async all the way, `CancellationToken` on every async API, no `.Result`/`.Wait()`.
- Structured logging with event IDs. Never string-concatenated logs.
- Tests are deterministic. Time, randomness and file-system and network faults are injectable.

## G7. Process

- **Work goes directly to `main`, with no PRs (D-30).** Commits are small, with messages prefixed by the PLAN item (`F-1.1: …`). **Checks run once per stage (D-62):** while building an item, its own tests (and the tests of what it touches) run locally, with its mutation checks; at the end of a stage, the full local check (`scripts/check.sh --full`) and an on-demand CI run go once, every failure is fixed, and only then are the stage's items ticked. A stage is a PLAN phase, or a smaller group of items declared in SESSION-LOG. **A red check at the end of a stage is fixed before the next stage starts.**
- Every clone runs `scripts/setup-dev.sh` once. It enables the gitleaks secret scans: before each commit (staged changes) and before each push (the commits being pushed). Both take seconds (G1.7).
- **Destructive or irreversible actions need Jon's explicit confirmation in the session:** force-push, history rewrite, deleting branches/tags, anything touching production infrastructure or real cloud accounts, rotating or revoking real credentials, and publishing signed releases.
- Scope changes go through PLAN.md first. If a session discovers that an item is bigger than expected, it is split, not half-ticked.
- Each session ends with a SESSION-LOG entry, even if nothing was ticked.
