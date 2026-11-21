# Storage Efficiency & Multi-Cloud Backend

## 1. From file to stored bytes

```mermaid
flowchart LR
  F["File (any size)"] --> C["FastCDC chunker<br/>min 512 KiB · avg 2 MiB · max 8 MiB"]
  C --> H["Keyed BLAKE3<br/>→ chunkId"]
  H --> D{"Server already<br/>has chunkId?"}
  D -- yes --> R["Reference only<br/>(no upload)"]
  D -- no --> Z["zstd (skip if<br/>incompressible)"]
  Z --> E["AES-256-GCM<br/>chunk envelope"]
  E --> P["Pack builder<br/>~32 MiB packs"]
  P --> U["PUT via transfer ticket<br/>→ chosen cloud"]
```

### 1.1 Content-defined chunking (why not fixed blocks)
The original code split files into fixed 4 MB blocks keyed by position. With fixed blocks, inserting one byte near the start of a file shifts every later block, so the whole file is re-uploaded. **FastCDC** cuts chunk boundaries based on content (a rolling gear hash). After an insert or delete, only the one or two chunks around the edit change. Large files with small edits (VM images, PSTs, databases, video project files) re-upload megabytes rather than gigabytes.

Parameters (min 512 KiB / avg 2 MiB / max 8 MiB) are the starting point. F-1.1 benchmarks dedup ratio against throughput on a representative corpus and fixes them. The values are recorded in the chunker's format version, so they can never change silently.

### 1.2 De-duplication
- Scope: **per file lineage** (D-26; see [encryption.md §3](encryption.md#3-chunk-ids-chunk-keys-and-de-duplication)): within a file, across all its versions, across copies made inside DataSynx, and across every device and share participant.
- Not across unrelated files: identical content added separately in two places is stored twice. That keeps every file and folder independently shareable.
- Mechanism: the server keeps a chunk index `(accountId, chunkId) → (packId, offset, length)`. Before uploading, clients ask in batches of up to 10,000 IDs which chunks are missing.
- Renames and moves upload nothing. Copying a 50 GB file within DataSynx costs one manifest.

### 1.3 Compression
zstd level 3 by default. Each chunk is compressed and kept compressed **only if it saves at least 5%**. Already-compressed formats (jpg, mp4, zip, …) are detected cheaply: a fast trial compression of the first 64 KiB decides, so we don't burn CPU. Compression happens before encryption, because ciphertext doesn't compress.

### 1.4 Packs (why not one object per chunk)
Storing each small chunk as its own object means high per-request cost, high per-object overhead at the provider, and painful latency when syncing thousands of small files. Instead chunks are written into **packs**:
- Target pack size **32 MiB**. A pack is flushed when it's full **or** when the upload queue has nothing more for it right now. A single small file edit is never held back waiting for a pack to fill.
- A chunk from a large file and a hundred tiny files' chunks all travel the same way.
- Downloads use **HTTP range GETs** into packs. Adjacent ranges are merged into a single request.
- Packs are immutable. Object keys are random (`p/<accountShard>/<packId>`) and never derived from content or names.

### 1.5 Garbage collection & compaction
- Every committed version records the set of chunk IDs it references. Chunk refcounts are kept transactionally.
- When a version expires from history and refcounts drop to zero, chunks become **dead bytes** within their packs.
- **Compaction** worker: when a pack's live ratio falls below 50%, its live chunk envelopes are copied byte for byte into a new pack, the index is updated, and the old pack is deleted after a **grace period (7 days)**. **No keys are needed.** Envelopes are self-contained and the pack footer is plaintext.
- Upload/GC race: a chunk the server has reported as "present" is **pinned** for 24h, so a concurrent GC can't delete it before the client's commit lands.

## 2. Multi-cloud abstraction

### 2.1 The contract (implemented in F-2.1)

```csharp
// DataSynx.Storage
public interface IBlobStore
{
    StoreId Id { get; }                          // e.g. "aws-euw2-primary"
    BlobStoreCapabilities Capabilities { get; }  // max single upload, max ticket lifetime

    // Data plane: issued to clients, executed by the generic ticket executor
    Task<TransferTicket> CreateUploadTicketAsync(BlobKey key, long length, BlobChecksum checksum, TimeSpan ttl, CancellationToken ct);
    Task<TransferTicket> CreateDownloadTicketAsync(BlobKey key, ByteRange? range, TimeSpan ttl, CancellationToken ct);

    // Control plane: server workers only (never handles plaintext)
    Task<BlobInfo?> HeadAsync(BlobKey key, CancellationToken ct);
    Task<Stream> OpenReadAsync(BlobKey key, ByteRange? range, CancellationToken ct);
    Task WriteAsync(BlobKey key, Stream content, long length, BlobChecksum checksum, CancellationToken ct);
    Task DeleteAsync(BlobKey key, CancellationToken ct);
    IAsyncEnumerable<BlobInfo> ListAsync(string prefix, CancellationToken ct);
}

// DataSynx.Core.Transfer: shared by client and server, so the client never references DataSynx.Storage
public sealed record TransferTicket(string Method /* PUT | GET */, Uri Url, IReadOnlyDictionary<string, string> Headers, DateTimeOffset ExpiresAt);
```

The client only ever sees `TransferTicket`: a method, a URL and some headers. **The client has no idea which cloud it's talking to.** That is how "DataSynx code is consistent irrespective of storage provider" is enforced structurally rather than by convention.

**Guarantees every provider gives** (each one checked by the conformance suite, §2.3):
- An upload (ticket or `WriteAsync`) whose bytes don't match the declared length **or** checksum is rejected and leaves no object behind.
- Tickets stop working at `ExpiresAt`, enforced by the store and not just the client. Lifetimes must be positive and no longer than `Capabilities.MaxTicketTtl`.
- `OpenReadAsync` ranges return exactly the requested bytes, or throw `BlobRangeException` if the range isn't inside the object. A download ticket for such a range never yields data: the store refuses it, or (as S3 does for a range that straddles the end) returns a truncated range that the executor's `Content-Range` check rejects.
- Deleting a missing object succeeds. Reading one throws `BlobNotFoundException`, `HeadAsync` returns null, and a download ticket gets 404.
- `ListAsync` returns every key under a raw string prefix exactly once, in ordinal order, however many provider pages that takes.

**Keys** (`BlobKey`): generated by DataSynx and never derived from names or content. The grammar is deliberately narrow so it is portable across providers: 1–512 characters of `a–z 0–9 - _ . /`, with no empty, `.` or `..` segments.

**Checksums** (`BlobChecksum`): SHA-256 **and** MD5, computed in one pass. Every provider can verify at least one of them (S3 `x-amz-checksum-sha256` or `Content-MD5`; Azure and GCS `Content-MD5`), so the client never needs to know which is used. They protect against corruption only; authenticity comes from AES-GCM and the pack index hash.

**Ticket secrecy.** A ticket URL is a bearer credential. `TransferTicket.ToString()` and every executor error omit the query string. Tickets may not set `Host`, `Content-Length`, `Transfer-Encoding`, `Connection` or `Expect`.

**Ticket executor** (`DataSynx.Transfer.TicketExecutor`, client side): plain HTTP.
- Sends the ticket's method, URL and headers verbatim, plus exactly `length` bytes for uploads.
- Retries transient failures (network errors, 408, 429, 5xx) with exponential backoff and full jitter, honouring `Retry-After` up to a cap. It never retries past the ticket's expiry, and won't send a ticket within a safety margin of it.
- Classifies failures as `Expired`, `NotFound`, `Rejected`, `Transient` or `Integrity`.
- Verifies download status, length and `Content-Range`, so a store that ignores or alters a range is caught.

### 2.2 Providers

| Provider | Assembly | Upload ticket | Download ticket | Integrity header |
|---|---|---|---|---|
| AWS S3 + S3-compatible (SeaweedFS, Ceph RGW, Garage, R2, B2, Wasabi) | `DataSynx.Storage.S3` | Pre-signed `PUT` | Pre-signed `GET` + `Range` | `x-amz-checksum-sha256` |
| Azure Blob | `DataSynx.Storage.Azure` | Blob SAS, `PUT` with `x-ms-blob-type: BlockBlob` | SAS `GET` + `Range` | `Content-MD5` / CRC64 |
| Google Cloud Storage | `DataSynx.Storage.Gcs` | V4 signed URL `PUT` | V4 signed `GET` + `Range` | `x-goog-hash` (crc32c) |
| Local file system | `DataSynx.Storage.FileSystem` | Server-proxied `PUT /blob/fs/{storeId}` + signed token in `Authorization` | Server-proxied `GET`, signed range | SHA-256 + MD5 (signed into the token) |

The S3 provider (`S3BlobStore`, AWSSDK.S3 4.0.104.4; code complete in F-2.3) covers AWS and S3-compatible stores:
- **Upload tickets** are SigV4 pre-signed `PUT`s with `Content-MD5` **signed into the URL**, so the store itself rejects a body that differs in content or length (`BadDigest`). This is mutation-checked: without the signed MD5, the corrupted-upload check fails against SeaweedFS. `x-amz-checksum-sha256` is also signed when `UseSha256Checksum` is on (the default for AWS; for S3-compatibles, on once confirmed; SeaweedFS 4.52 supports it).
- **SDK settings for compatibility:** flexible-checksum trailers are "when required" (many S3-compatibles don't support aws-chunked trailers), and custom endpoints use path-style addressing.
- **Download tickets** are pre-signed `GET`s. The range travels as an unsigned `Range` header; the executor's `Content-Range` check catches a store that ignores or truncates it.
- **Server-side writes** wrap the source in an exact-length stream that peeks one byte ahead before handing over the last bytes. An over-long source therefore aborts the `PUT` before S3 can commit, and a short one fails too.
- **Ranged reads** turn S3's truncated answer to a range that straddles the end into `BlobRangeException`.
- **Listing** pages with `ListObjectsV2`. A store returning malformed, duplicate or out-of-order keys can't make the listing go backwards.
- **Options:** `{ Id, Bucket, Region, ServiceUrl (null = AWS), ForcePathStyle, KeyPrefix, AccessKeyId/SecretAccessKey (null = credential chain: IAM role, workload identity), UseSha256Checksum, MaxTicketTtl (≤ 7 days, SigV4), ListPageSize }`.
- **Tests:** 100% conformance against SeaweedFS 4.52 in the Linux CI job (`DSX_REQUIRE_S3=1`, so it can't pass by skipping). The nightly real-AWS job is wired with GitHub OIDC and waits on action A10 ([runbook](../runbooks/real-cloud-nightly.md)).

The Azure provider (`AzureBlobStore`, Azure.Storage.Blobs 12.30.1; code complete in F-2.4):
- **Upload tickets** are service SAS URLs with only `create, write` permissions, plus `x-ms-blob-type: BlockBlob` and `Content-MD5`. Azure verifies the body against the MD5, and a single Put Blob takes up to 5000 MiB. **Download tickets** are read-only SAS URLs plus a `Range` header. SAS lifetime equals the ticket's `ExpiresAt`. HTTPS-only SAS unless the endpoint is HTTP (Azurite).
- **Server-side writes** stage blocks (8 MiB by default), each with a transactional MD5 that Azure verifies. The whole object's length and SHA-256 + MD5 are computed while streaming, and the block list is **committed only if everything matches**. A rejected write therefore leaves nothing visible: uncommitted blocks are invisible and garbage-collected by Azure. This works for any size and for non-seekable sources. Block IDs include a per-write GUID, so concurrent writers to one key can't mix blocks.
- **Ranges, missing objects and listing** behave as for S3: truncated straddling ranges become `BlobRangeException`, and listings are guarded against duplicate or out-of-order keys.
- **Auth:** account name + key (shared key signs the SAS). Workload identity with user-delegation SAS is F-2.9.
- **Tests:** 100% conformance against Azurite 3.37.0, locally (npm) and in the Linux CI job (`DSX_REQUIRE_AZURE=1`). Mutation-checked twice: dropping `Content-MD5` from tickets fails the corrupted-upload check, and skipping the checksum before commit fails the write-integrity check. The real-Azure nightly job is wired and waits on action A11.

The GCS provider (`GcsBlobStore`, Google.Cloud.Storage.V1 5.0.0; code complete in F-2.5):
- **Upload tickets** are V4 signed `PUT` URLs (XML API) with **`Content-MD5` bound into the signature**, so GCS refuses a request whose MD5 (and hence body) differs. **Download tickets** are signed `GET`s plus an unsigned `Range` header. An independent V4 verifier, validated against all 29 of Google's published signing vectors, checks every ticket's signature, the bound MD5 and the expiry.
- **Server-side writes** go through the SDK's resumable upload with two independent guards: the MD5 is declared to GCS, which checks it before finalising, and `VerifyingReadStream` (shared with S3) checks exact length and SHA-256 + MD5 before handing over the final bytes. Mutation-checked: either guard alone rejects bad writes, and with neither the suite fails.
- **Server-side reads** stream through the authenticated JSON media endpoint with a `Range` header, and truncated straddling ranges become `BlobRangeException`.
- **Auth:** service-account key JSON (signs tickets, authenticates server calls). `UnauthenticatedServerAccess` is for emulators only. Workload identity (IAM signBlob) is F-2.9.
- **Tests:** conformance against fake-gcs-server 1.56.1 in CI, with two declared emulator gaps (D-36), plus the offline signature tests. The tick needs the real-GCS nightly run at 100% (action A12).

The file-system provider is for development, tests and self-hosting. It uses the **same ticket shape**, so the client path is identical. Details (implemented in F-2.2):
- **Tickets** are stateless tokens: `base64url(payload).base64url(HMAC-SHA256(storeKey, "dsx/fs-ticket/v1\0" ‖ payload))`. The payload carries the method, store, key and expiry, plus the length and both checksums (uploads) or the range (downloads). Any API instance with the store's signing key can verify them. The request can't change anything signed: the signed range wins over a `Range` header, a `Content-Length` that differs is refused, and only canonical base64 is accepted. Unknown store, bad token, wrong method and expired all return the same 403.
- **The token travels in `Authorization: DataSynx-Ticket <token>`, never in the URL** (D-35). ASP.NET Core's hosting diagnostics log full request URLs, query included. A test runs the API at Trace logging and asserts no token or signing key appears; a mutation that puts the token in the URL makes it fail.
- **Writes** stream into `<root>/tmp`, are hashed on the way, checked for exact length and both checksums, flushed to disk, and only then renamed into `<root>/objects`. Readers never see a partial or rejected object, and an open reader keeps its version through an overwrite or delete. Windows can't replace a file that's open for reading, so there a write retries briefly and then fails with `BlobBusyException` (ticket uploads get `503` + `Retry-After`, which the executor retries). Nothing changes in that case. Packs are written once under random keys, so this is rare. Stale temp files (from a crash) are swept on start.
- **Paths:** every key segment is wrapped (`d_<seg>_` for directories, `o_<seg>_` for the object). A key and keys under it can coexist, and Windows reserved names (`con`, `nul.txt`…) and trailing-dot stripping can't bite.
- **Listing** walks directories sorting each entry as `segment + "/"` (directories) or `segment` (objects). That yields exact ordinal key order even though `-` and `.` sort before `/`. It is lazy, so memory doesn't grow with store size.
- **Configuration:** `Storage:FileSystem` is an array of `{ Id, Root, PublicBaseUrl, SigningKey (base64, ≥ 32 bytes, a secret), MaxTicketTtl, MaxObjectBytes }`. It is read when the host starts, and invalid settings stop the API starting. The admin store registry (F-2.7) supersedes this for production stores.

### 2.3 Conformance suite (implemented in F-2.1)
`tests/DataSynx.Storage.Conformance` is one suite that every provider must pass (GUARDRAILS G3.3). A provider's test project derives from `BlobStoreConformanceTests` and supplies an isolated `IStoreUnderTest` (store, key prefix, HTTP client, clock, list page size, short ticket lifetime, large-object size). The checks:

| Check | What it proves |
|---|---|
| WriteThenHeadAndRead | 0-byte, 1-byte and multi-MiB objects round-trip; Head reports the right length |
| RangedReadsReturnExactBytes | First, last, middle and whole ranges are exact; ranges past the end throw `BlobRangeException` |
| MissingObjects | Head null, reads throw `BlobNotFoundException`, download ticket → NotFound |
| DeleteIsIdempotent | Delete removes; deleting again or never-written keys succeeds |
| WriteRejectsWrongChecksumOrLength | Wrong checksum, short or long stream → `BlobIntegrityException`, nothing stored (length checked independently of checksum) |
| UploadAndDownloadTickets | Upload, full download and ranged download via tickets; out-of-object ranges never yield data |
| UploadTicketRejectsCorruptedBody | Flipped bit or short body → refused, nothing stored; the ticket still works for the right bytes |
| TicketsExpire | Expired upload and download tickets are refused **by the store** (sent raw, bypassing the client's own check) |
| TicketLifetimeIsValidated | Non-positive, over-maximum lifetimes and over-size uploads are refused |
| ListingPagesThroughEverything | 2.5 pages of keys returned once each, in ordinal order, with prefix isolation |
| LargeObjects | 96 MiB (default) streams through `WriteAsync` (non-seekable source) and through tickets, verified by checksum |
| ConcurrentUploads | 32 parallel ticket uploads all land intact |

**The suite is itself tested.** `tests/DataSynx.Storage.Tests` runs it against an in-memory reference store with a real HTTP ticket endpoint (all checks pass). It then switches on twelve deliberate faults (ignored checksum, ignored expiry, a dropped item at page boundaries, unordered listing, off-by-one ranges, truncating ranges, throwing delete, missing TTL validation, wrong Head length, accepted short writes, missing objects read as empty, corrupt ticket uploads kept), and each must be caught by the named check. Writing these tests found and closed two gaps in the suite before any provider existed.

In CI the suite runs against real emulators: **SeaweedFS** (S3, D-33), **Azurite** (Azure), **fake-gcs-server** (GCS) and the local file system. An emulator that provably can't enforce a check declares it as a gap, with a reason, shown as a skip (D-36). A provider isn't "done" until a run against the **real** store passes 100% with no gaps; nightly jobs do this against real AWS, Azure and GCP test accounts (actions A10–A12).

### 2.4 Store registry & storage profiles (D-27)
- **Stores are configured in the admin console** (or admin API), not in code or deployment files. An admin picks a provider type and enters its endpoint, bucket/container, region and credentials (or chooses workload identity where the host supports it). The server runs a connectivity and permission probe before saving.
- Store credentials are **encrypted at rest** under the server master key from `IServerKeyProvider` (F-2.6). Changes hot-reload across API and worker instances (Postgres NOTIFY), with no restart.
- A **storage profile** names the store new packs are written to. Profiles are assigned per tier or per account (e.g. data residency: UK customers → a UK region), with a system default.
- Each pack records the store it lives in (`pack_locations`), so changing a profile only affects new data. Existing data stays readable from its original store.
- **Migration** between stores (e.g. moving an account from Azure to an on-prem S3-compatible store) is an admin-triggered background copy of ciphertext, followed by a location switch. No decryption, no client involvement.
- *Backlog:* keeping a live replica in a second store with automatic read failover. The `pack_locations` model already allows several locations per pack.

**As built (F-2.7, D-46).**
- **Definitions.** A store is a provider (`s3`, `azure_blob`, `gcs`, `file_system`), plain settings and secret credentials, both JSON objects with fixed snake_case keys:

  | Provider | Settings (* required) | Credentials |
  |---|---|---|
  | S3 / S3-compatible | `bucket`*, `region`, `service_url`, `force_path_style`, `key_prefix`, `use_sha256_checksum`, `max_ticket_ttl_seconds`, `list_page_size` | `access_key_id` + `secret_access_key`, or none (the host's credential chain) |
  | Azure Blob | `service_url`*, `account_name`*, `container`*, `key_prefix`, `max_ticket_ttl_seconds`, `list_page_size`, `block_bytes` | `account_key`* |
  | GCS | `bucket`*, `endpoint`, `unauthenticated_server_access` (emulators only), `key_prefix`, `max_ticket_ttl_seconds`, `list_page_size` | `service_account_json`* |
  | File system | `root`*, `public_base_url`*, `max_ticket_ttl_seconds`, `max_object_bytes` | `signing_key`* (base64, ≥ 32 bytes) |

  Unknown keys, secrets in the settings and wrong types are refused, with errors that name the field and never echo a value.
- **Probe.** Before anything is saved: write, head, read, list, tickets, delete, under `datasynx-probe/`, 20 s per step; the object is always cleaned up. A failed probe saves nothing and returns each step's result.
- **Hot reload.** A trigger on `stores` and `storage_profiles` sends `NOTIFY dsx_storage_changed`; every instance's listener reloads on it and at least every 60 s. Only changed versions are rebuilt; replaced instances are disposed after 3 minutes.
- **Resolution.** New data for an account goes to its profile's store: the account's own profile, else its tier's, else the default. A disabled store is never chosen for writes but keeps serving reads.
- **Proof.** The full conformance suite runs against stores created this way (admin call → probe → encrypted row → default profile → a real account's resolved write store) on SeaweedFS, Azurite, fake-gcs-server and the local file system. The end-to-end client suite against each provider follows with F-4.4 and Phase 5, which build the upload path it needs.
- **Operations:** see `docs/runbooks/stores-and-profiles.md`.

### 2.5 Credentials
Provider credentials come only from the admin-managed store registry (encrypted at rest), or from the host's workload identity (AWS IAM role, Azure Managed Identity, GCP Workload Identity) where available. In development they come from `dotnet user-secrets` or a git-ignored `.env`. **Never** from source code. CI runs secret scanning (gitleaks), and a committed credential fails the build. (The legacy repo contains hard-coded AWS, GCP and SSH credentials. See the assessment.)

### 2.6 Defence in depth
Buckets: private, block public access, a **CORS rule allowing GET/HEAD from the DataSynx web origin only** (needed for the browser link viewer to download directly; checked by the admin store probe), provider-side SSE enabled (on top of our E2EE), versioning off (we manage immutability), lifecycle rule to abort incomplete multipart uploads after 1 day, access logging on.
