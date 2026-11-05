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
- Scope: **per account** (see [encryption.md §3](encryption.md#3-why-the-chunk-id-is-keyed-and-the-chunk-key-is-derived)).
- Within a file, across files, across versions, and across all of the account's devices.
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

### 2.1 The contract

```csharp
public interface IBlobStore
{
    StoreId Id { get; }                          // e.g. "aws-euw2-primary"
    BlobStoreCapabilities Capabilities { get; }  // presign support, max single PUT, checksum algo, ranged GET

    // Data plane — issued to clients, executed by a generic HTTP transfer executor
    Task<TransferTicket> CreateUploadTicketAsync(BlobKey key, long length, BlobChecksum checksum, TimeSpan ttl, CancellationToken ct);
    Task<TransferTicket> CreateDownloadTicketAsync(BlobKey key, ByteRange? range, TimeSpan ttl, CancellationToken ct);

    // Control plane — used by server workers only (never handles plaintext)
    Task<BlobInfo?> HeadAsync(BlobKey key, CancellationToken ct);
    Task<Stream> OpenReadAsync(BlobKey key, ByteRange? range, CancellationToken ct);
    Task WriteAsync(BlobKey key, Stream content, long length, BlobChecksum checksum, CancellationToken ct);
    Task DeleteAsync(BlobKey key, CancellationToken ct);
    IAsyncEnumerable<BlobInfo> ListAsync(string prefix, CancellationToken ct);
}

public sealed record TransferTicket(
    HttpMethod Method, Uri Url,
    IReadOnlyDictionary<string, string> Headers,   // e.g. x-ms-blob-type, x-amz-checksum-sha256, Content-MD5
    DateTimeOffset ExpiresAt);
```

The client only ever sees `TransferTicket`: a method, a URL and some headers. **The client has no idea which cloud it's talking to.** That is how "DataSynx code is consistent irrespective of storage provider" is enforced structurally rather than by convention.

### 2.2 Providers

| Provider | Assembly | Upload ticket | Download ticket | Integrity header |
|---|---|---|---|---|
| AWS S3 + S3-compatible (MinIO, R2, B2, Wasabi) | `DataSynx.Storage.S3` | Pre-signed `PUT` | Pre-signed `GET` + `Range` | `x-amz-checksum-sha256` |
| Azure Blob | `DataSynx.Storage.Azure` | Blob SAS, `PUT` with `x-ms-blob-type: BlockBlob` | SAS `GET` + `Range` | `Content-MD5` / CRC64 |
| Google Cloud Storage | `DataSynx.Storage.Gcs` | V4 signed URL `PUT` | V4 signed `GET` + `Range` | `x-goog-hash` (crc32c) |
| Local file system | `DataSynx.Storage.FileSystem` | Server-proxied URL (`/blob/{ticket}`) | Server-proxied | SHA-256 |

The file-system provider is for development, tests and self-hosting. It uses the **same ticket shape**, so the client path is identical.

### 2.3 Conformance suite
`DataSynx.Storage.Conformance` is one test suite that every provider must pass, run against real emulators in CI: **MinIO** (S3), **Azurite** (Azure), **fake-gcs-server** (GCS), and the local FS. Coverage includes ticket expiry, checksum rejection of corrupted uploads, ranged reads, missing-object behaviour, list paging, delete idempotency, and large objects. A provider isn't "done" until it passes 100%. Nightly jobs also run the suite against real AWS, Azure and GCP test accounts.

### 2.4 Placement & redundancy (in v1 scope, D-21)
- A **storage profile** maps to an ordered list of `StoreId`s: one primary and zero or more replicas, which can be in different clouds.
- New packs are written to the primary. The **replication worker** copies ciphertext to each replica (server-side stream, no decryption) and marks the location `replicated`.
- Download tickets go to the healthiest location that holds the pack (health checks plus error-rate circuit breaker), giving **read failover across clouds**.
- Profiles are assigned per account (for example to meet data-residency needs: UK customer → UK regions).
- Migrating an account between clouds means adding the target as a replica, waiting for it to catch up, promoting it to primary and dropping the old location. No downtime and no client involvement.

### 2.5 Credentials
Provider credentials come only from configuration bound to a secret store: AWS IAM role / Azure Managed Identity / GCP Workload Identity in production, and `dotnet user-secrets` or `.env` (git-ignored) in development. **Never** from source code. CI runs secret scanning (gitleaks), and a committed credential fails the build. (The legacy repo contains hard-coded AWS, GCP and SSH credentials. See the assessment.)

### 2.6 Defence in depth
Buckets: private, block public access, provider-side SSE enabled (on top of our E2EE), versioning off (we manage immutability), lifecycle rule to abort incomplete multipart uploads after 1 day, access logging on.
