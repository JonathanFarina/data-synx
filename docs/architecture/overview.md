# Architecture Overview

> Status: **accepted** (2026-11-05). See [DECISIONS.md](../DECISIONS.md).

## 1. Design principles

1. **The server is not trusted with content.** All encryption and decryption happen on the client. The server stores ciphertext and opaque identifiers only.
2. **The server is not in the data path.** Clients move bytes directly to and from the cloud object store, using short-lived, scoped transfer tickets (pre-signed URLs) that the server issues. The server only coordinates metadata. This is how we get full bandwidth and horizontal scale without paying for traffic twice.
3. **Cloud providers are interchangeable, and so is where the control plane runs.** Provider SDKs live behind one interface (`IBlobStore`) in one assembly per provider. Client code and all other server code never see a provider type. Stores are configured by admins at runtime. The control plane uses only portable building blocks (containers, PostgreSQL, SMTP, OTLP), so it runs on any cloud or on-premise (D-27, D-29).
7. **Sharing hands over keys, never access to plaintext.** Every file and folder has its own key. Sharing seals that key to the recipient, and public links carry it in the URL fragment (D-26, D-28).
4. **Stream everything.** Memory use stays fixed whatever the file size. No code path loads a whole file.
5. **Content addressing and immutability.** Chunks and packs are immutable once written. Mutation happens only in metadata, which is versioned and append-only via a journal.
6. **Every on-disk and wire format is versioned** from day one.

## 2. System context

```mermaid
flowchart LR
  subgraph Device["User device (macOS / Windows)"]
    UI["DataSynx UI<br/>(tray app, settings, onboarding)"]
    Agent["DataSynx Agent<br/>(sync engine, crypto, transfer)"]
    FS[("Sync folder<br/>~/DataSynx")]
    LDB[("Local state DB<br/>SQLite")]
    KC[("OS keychain<br/>Keychain / DPAPI")]
    Ext["OS integration<br/>Finder ext / Explorer"]
    UI <-- "local gRPC (UDS / named pipe)" --> Agent
    Ext <-- "local IPC" --> Agent
    Agent <--> FS
    Agent <--> LDB
    Agent <--> KC
  end

  subgraph Control["DataSynx control plane (stateless, horizontally scaled)"]
    API["DataSynx API<br/>ASP.NET Core · gRPC + REST"]
    Workers["Background workers<br/>GC · compaction · scrub · usage metering"]
    Web["DataSynx.Web<br/>public link viewer · admin console"]
  end

  Browser(["Browser<br/>link recipients · admins"]) --> Web
  Browser == "encrypted packs (link downloads,<br/>decrypted in the browser)" ==> S3

  PG[("PostgreSQL<br/>accounts · namespace · journal · chunk index")]

  subgraph Clouds["Object storage (ciphertext only)"]
    S3[("AWS S3 /<br/>S3-compatible")]
    AZ[("Azure Blob")]
    GCS[("Google Cloud<br/>Storage")]
  end

  Agent -- "metadata: commit, list changes,<br/>auth, transfer tickets (HTTPS/gRPC)" --> API
  API -- "change notifications (server stream)" --> Agent
  Agent == "encrypted packs<br/>(pre-signed PUT / ranged GET)" ==> S3
  Agent == " " ==> AZ
  Agent == " " ==> GCS
  API <--> PG
  Workers <--> PG
  Workers -- "copy / delete ciphertext" --> Clouds
```

## 3. Components

### Client side

| Component | Tech | Responsibility |
|---|---|---|
| `DataSynx.Core` | .NET 10 class library | Chunking (FastCDC), hashing (BLAKE3), compression (zstd), the crypto primitive wrapper (`DataSynx.Core.Crypto`), file formats (chunk envelope, pack, manifest). No I/O to the network. Shared with the server where formats are needed. |
| `DataSynx.Keys` | .NET 10 class library | **Client-side only.** The user key hierarchy: AMK, identity keys, per-node key tree, chunk-key derivation, share-grant sealing, link keys. Server projects are forbidden from referencing it (G1.2, enforced by architecture tests). |
| `DataSynx.Sync` | .NET 10 class library | Local state DB, file-system watching, three-tree reconciliation, planner, conflict handling. |
| `DataSynx.Transfer` | .NET 10 class library | Upload and download pipelines, pack builder, adaptive concurrency, priority lanes, resume. Executes provider-agnostic transfer tickets. |
| `DataSynx.Agent` | .NET 10 executable | Headless background process. Hosts Sync and Transfer, talks to the API, and exposes a local gRPC API to the UI. Runs per user. |
| `native/macos` (DataSynx.app) | SwiftUI (D-66) | The macOS app: menu bar, main window with sidebar and tabs, Settings; the Finder extension. Talks to the agent's local API only. |
| `DataSynx.Desktop` | Avalonia UI (.NET) | The Linux (and later Windows) app, restyled to the macOS layout (F-8.20): tray/menu-bar, onboarding, login, recovery key, preferences, activity, conflicts, version history, devices, **sharing and links**. |
| macOS integration | Swift (small) | Finder Sync extension (badges, context menu). Post-v1.0: File Provider extension for on-demand files (D-16). |
| Windows integration | .NET + Win32 (CsWin32) | Explorer status icons and context menu. Post-v1.0: Cloud Files API placeholders for on-demand files (D-16). |

### Server side

| Component | Tech | Responsibility |
|---|---|---|
| `DataSynx.Protocol` | Protobuf / gRPC contracts | Versioned client↔server API (keeps the original project's name). |
| `DataSynx.Api` | ASP.NET Core (.NET 10) | Accounts, auth, devices, namespace/journal, commit protocol, chunk index, transfer-ticket issuance, change notifications, **sharing, public links, admin API**. Stateless. |
| `DataSynx.Storage` | .NET 10 library | `IBlobStore` contract plus the conformance test suite. |
| `DataSynx.Storage.S3` / `.Azure` / `.Gcs` / `.FileSystem` | Provider SDKs | The **only** assemblies allowed to reference a cloud SDK. |
| `DataSynx.Hosting` | .NET 10 class library | Shared bootstrap for every process (Api, Workers, Web, Agent): OpenTelemetry over OTLP, start-up validation of configuration. |
| `DataSynx.Workers` | .NET worker service | Garbage collection, pack compaction, integrity scrubbing, quota recalculation, daily usage metering. |
| `DataSynx.Web` | Static web app + ASP.NET Core host | **Public link viewer** (opens links in any browser, decrypting client-side with the key from the URL fragment) and **admin console** (stores, profiles, tiers, users, flags, usage export, link takedown). TypeScript (D-55), built by esbuild into `wwwroot`; the host checks the files against `asset-hashes.json` at startup (D-60). |
| PostgreSQL | Any PostgreSQL 16+, managed or self-hosted (D-29) | System of record for metadata. LISTEN/NOTIFY fans change notifications out across API instances. |

## 4. End-to-end flows (summary)

### 4.1 Uploading a changed file
1. The watcher reports a change. The agent waits for the file to settle, then plans an upload.
2. The file is streamed through **chunk → keyed-hash → (dedupe check) → compress → encrypt** in a bounded pipeline.
3. The agent asks the API "which of these chunk IDs don't you have?" (batched). Only missing chunks continue.
4. Missing chunks are appended to **packs** (around 32 MiB). For each pack the API issues an upload ticket for the account's storage placement. The agent `PUT`s directly to the cloud.
5. The agent **commits** a new file version: an encrypted manifest, plaintext chunk-ID references for refcounting, and the base version it edited from. The API checks the base version (optimistic concurrency), writes the journal entry and notifies the account's other devices.

### 4.2 Receiving a change on another device
1. The device holds a server stream open. On notification it pulls changes since its cursor.
2. It decrypts the names and manifest, works out which chunks it lacks locally, and requests download tickets (ranged GETs into packs, with adjacent ranges merged).
3. It decrypts, decompresses and verifies each chunk, assembles the file in a temp location on the same volume, checks the whole-file hash, then swaps it into place atomically.

### 4.3 Sharing a folder
1. The owner's client fetches the recipient's public identity key, seals the folder's node key to it, signs the grant and sends it.
2. The recipient accepts. The folder mounts in their tree and their agent syncs it like any other folder. Edits by editors land in the owner's storage and are signed by their author.
3. Public links carry a secret in the URL `#fragment` that unlocks the node key in the browser. The server never sees it. Details: [encryption.md §6](encryption.md#6-sharing).

### 4.4 Small edit latency path
For a small change to a small file, the target is **about 1–2 seconds** from save on device A to updated file on device B (same region). See [sync-and-transfer.md](sync-and-transfer.md#latency) for the budget.

## 5. Repository layout (target)

```
/docs                     ← this folder
/src
  /DataSynx.Core
  /DataSynx.Keys            (client-side only: user key hierarchy — never referenced by server projects, G1.2)
  /DataSynx.Protocol
  /DataSynx.Sync
  /DataSynx.Transfer
  /DataSynx.Agent
  /DataSynx.Desktop        (Avalonia)
  /DataSynx.Api
  /DataSynx.Storage
  /DataSynx.Storage.S3
  /DataSynx.Storage.Azure
  /DataSynx.Storage.Gcs
  /DataSynx.Storage.FileSystem
  /DataSynx.Workers
  /DataSynx.Hosting         (shared telemetry + config bootstrap)
  /DataSynx.Web            (link viewer + admin console)
  /native
    /macos/FinderSync      (Swift / Xcode)
    /windows/ShellIntegration
/tests
  /DataSynx.Architecture.Tests   (guardrail enforcement: G1.2, G1.3, G3.1, G3.2, G3.6, G3.7)
  /DataSynx.Core.Tests
  /DataSynx.Storage.Conformance
  /DataSynx.Api.Tests
  /DataSynx.Sync.Tests
  /DataSynx.E2E            (multi-device simulations against a real server + real/emulated stores)
  /DataSynx.Benchmarks
/deploy                    (docker compose, Helm chart, reference Terraform — any cloud or on-prem)
/legacy                    (removed from main; preserved via git tag — see assessment)
```

## 6. Technology choices (summary)

The full rationale is in [DECISIONS.md](../DECISIONS.md).

| Concern | Choice |
|---|---|
| Language/runtime | C# on **.NET 10 LTS** (supported to Nov 2028) |
| Desktop UI | **Avalonia** (one codebase for macOS + Windows), with small native extensions |
| Client↔server API | **gRPC over HTTP/2** (Protobuf). Server streaming for notifications. |
| Data transfer | **Direct to cloud** via pre-signed URLs / SAS / signed URLs. HTTP/2 where the provider supports it. |
| Metadata DB | **PostgreSQL** (replaces MongoDB) |
| Client local DB | **SQLite** |
| Chunking | **FastCDC** content-defined chunking (min 512 KiB / avg 2 MiB / max 8 MiB, tuned in F-1.1) |
| Hashing | **BLAKE3** (keyed mode for chunk IDs) |
| Compression | **zstd** (level 3 default; skipped for incompressible data) |
| Encryption | **AES-256-GCM** (.NET built-in, hardware accelerated). **Argon2id** and **X25519/Ed25519** via libsodium. **HKDF-SHA256**. |
| Auto-update | **Velopack** (macOS + Windows) |
| Observability | OpenTelemetry (OTLP, vendor-neutral) |
| Deployment | OCI containers · Helm chart (any Kubernetes) · docker compose (single host / on-prem) |
| Server secrets | `IServerKeyProvider`: file/env/K8s secrets or Vault / OpenBao Transit; optional AWS KMS, Azure Key Vault and Cloud KMS adapters (F-2.10) |
| Email | SMTP (any provider) |
| Web | Link viewer + admin console; Blazor WASM vs TypeScript decided in F-7.1 |
| CI | GitHub Actions (Linux for core/server; macOS and Windows runners for clients) |
