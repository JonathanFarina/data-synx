# Sync Engine & Transfer Engine

## 1. Sync model

### 1.1 Server side: namespace + journal
- Each account has one **namespace**: a tree of **nodes** (folders and files) with stable `nodeId`s (UUIDv7).
- Every change is an entry in an append-only **journal** with a strictly increasing per-account sequence number (`seq`). A client's position is its **cursor**.
- File content changes create a new immutable **version** (manifest + chunk refs). Renames and moves change only `parentId`/`encName`, never content.
- Deletes are **tombstones**. The node goes to Trash and keeps its versions for the retention period (**30 days** by default, configurable per tier, D-25), so it can be restored.

### 1.2 Client side: three trees (merge base)
The agent stores three views of the namespace in SQLite:

| Tree | Meaning |
|---|---|
| **Remote** | The server's state as of our cursor |
| **Local** | What is on disk, as last observed |
| **Synced** | The last state on which Local and Remote agreed (the merge base) |

The **planner** diffs Local vs Synced and Remote vs Synced per node and emits operations:

| Local vs Synced | Remote vs Synced | Action |
|---|---|---|
| changed | unchanged | upload / remote move / remote delete |
| unchanged | changed | download / local move / local delete |
| changed | changed, same content | adopt, no transfer |
| changed | changed, different | **conflict** → keep both |
| deleted | changed | resurrect: remote edit wins, file is re-downloaded |
| changed | deleted | resurrect: local edit is re-uploaded |

**How the planner resolves the rest** (`DataSynx.Sync.Planning`, F-5.4):
- **Placement and content are merged separately.** A rename on one side and an edit on the other both survive. When both sides moved a node, the remote placement wins (only a placement is lost, never content).
- **Folders survive if anything inside them must.** A folder deleted on one side is kept (restored from the server, or re-created as a new node) if it holds an edit, a new file, or something left unsynced (an unhashed file, an unconfirmed watcher hint, a symlink).
- **Collisions and cycles.** Moves that would form a cycle fall back to the remote placement. Names that collide case-insensitively (as the server's `nameIndex` compares them) are resolved by renaming the local side to a conflicted copy, numbered if needed.
- **Local operations carry what they expect to find**, so a change made after the plan never gets overwritten. They run in a fixed order:
  1. moves through temporary `.dsx-move-*` names, deepest first;
  2. trash of unchanged content;
  3. final placements and new folders, shallowest first;
  4. downloads.
- **Remote operations form one commit with at most one operation per node**, because each operation gets its own journal position. Deletes come first so the names they free can be reused, but a folder is never deleted while something in it still has to move out. Creates and moves follow, parents first, never into their own subtree. Swaps that deadlock step one node aside under a temporary name, and the rest follows next round.
- **The merge base moves forward per node** (`MergeBase.Reconcile`) as soon as Local and Remote agree, after every operation. Later changes are therefore measured against what both sides last had.

This model is the industry-standard approach for sync engines (it's how Dropbox's rewritten "Nucleus" engine works). It makes sync **convergent and restart-safe**: after a crash the planner re-derives what's left from the three trees, with no fragile in-memory state.

### 1.3 Commit protocol (optimistic concurrency)
`Commit(ops[])` is atomic. Each op carries the `baseVersionId`/`baseSeq` it was derived from. If the server's current state for that node differs, the op is rejected with `CONFLICT` and the current state. The client then fetches, re-plans, and either merges or writes a conflicted copy. The server never silently picks a winner. (The legacy engine used "newest timestamp wins", which loses data when clocks drift.)

### 1.4 Conflicts
Both versions are kept. The incoming remote version takes the original name. The local one is renamed `Report (Jon's MacBook Pro conflicted copy 2026-11-04).docx` and uploaded as a new file. Conflicts appear in the UI.

### 1.5 Detecting local changes
- **Watchers are hints, scans are truth.** FSEvents (macOS) and ReadDirectoryChangesW (Windows) mark paths dirty. A reconciliation scan of dirty subtrees confirms them. A full scan runs at startup, on watcher overflow, and periodically (default every 6h) as a safety net.
- A file is considered changed when `(size, mtime, fileId)` differs from the local DB. Content is only re-hashed when those differ, which keeps rescans of millions of files cheap.
- **Settling:** a file is only read once it's been stable for a short window (300 ms, extended while it's still growing). On Windows the agent opens with share-deny-write, and backs off if the file is locked. After reading, the agent re-stats. If the file changed mid-read, the result is discarded and retried.
- **Move detection:** match by file ID (inode on APFS, `FileId` on NTFS) so renames and moves never re-upload.
- **Folders** are tracked by kind and file ID only. A folder's mtime moves whenever its contents change, so it isn't treated as a change to the folder itself.
- **Settle outcomes:** settled (hashed with BLAKE3, the manifest's whole-file hash), gone, busy (locked by a writer; back off), unstable (still changing after 30 s or 3 reads; retry later), inaccessible (unreadable by this user; skipped until it changes). A hash is recorded only if the Local tree still describes the same `(size, mtime, fileId)` when the hash is written.
- **Dirty scans** rescan each dirty subtree once, starting from the nearest ancestor the Local tree already knows. That way a new folder whose own event was lost is still found through an event for something inside it.

### 1.6 Cross-platform name and path rules
- Names are stored **NFC-normalised**. macOS paths are NFD on disk, so they're mapped on read and write. NTFS and Linux don't normalise names, so a name created in NFD is found by matching each path component's normalised form against its parent's entries.
- Folders are **case-insensitive / case-preserving** across the namespace. The server enforces uniqueness via the `nameIndex` HMAC.
- Names illegal on Windows (`<>:"/\|?*`, trailing dot or space, `CON`, `PRN`, `AUX`, `NUL`, `COM1`…) are synced, but **not materialised** on Windows. The UI lists them as "can't sync on this device" rather than renaming the user's files.
- Windows long paths (> 260 chars) are supported via `\\?\` paths: .NET adds the prefix in its own file APIs, and the agent's one direct Win32 call (`FileIdentity`) adds it itself.
- **As built (F-5.10):**
  - **`NameRules`** decides what each platform can hold.
  - **The planner** leaves unmaterialisable nodes (and their contents) untouched on both sides and reports them in `SyncPlan.Unmaterializable`.
  - **The agent** passes `NameRules.CanMaterialize` as the planner's `CanMaterialize`.
- **Default ignore list**: `.DS_Store`, `Thumbs.db`, `desktop.ini`, `~$*` (Office lock files), `.~lock.*`, `*.tmp` inside the sync root, and `Icon\r`. The list is user-extendable.
- **Symlinks** are not followed. They're shown as unsynced in v1 (D-15).

### 1.7 Safety rails
- **Never destroy local data that the server doesn't have.** A remote delete or overwrite of a file with unsynced local edits becomes a conflict, never a loss.
- Local deletes caused by sync go to a **local DataSynx cache/trash** (kept 7 days), not straight to oblivion.
- **Mass-delete guard:** if a local change set would delete more than 1,000 files or more than 25% of the namespace, sync pauses and the UI asks the user to confirm. This protects against an unmounted drive or a script gone wrong.
- Downloads are written to a temp file on the same volume, verified against the manifest's whole-file hash, then swapped in atomically (`rename`/`ReplaceFile`).
- **A server restored from a backup (F-9.6, D-74):** cursors name the journal entry they stand at (`c2.<position>.<fingerprint>`), so a device whose history the server no longer has is told `rewound` (not just "reset"). It then forgets every merge-base entry the fresh snapshot doesn't confirm, so its newer files are sent again and a file the server has in an older version is kept as a conflicted copy. Without this, the base said "the server had this", the safety rule above passed, and the restore reverted or deleted the devices' newest work (found by the DR drill).

- **As built (F-5.9):**
  - **Conflict log:** conflicts the planner resolves go into the state database's `conflicts` table once their local move is done.
  - **Local trash:** `.dsx-trash` at the top of the sync root, kept 7 days.
  - **Mass-delete guard (`MassDeleteGuard`):** the share rule applies from 50 files up, so deleting one of two files isn't a "mass" delete. Deletes this device carried to the server in the last 5 minutes count too, so a mass delete that reaches sync a few files at a time is still held as a whole. While running, a plan with remote deletes also waits for the folder to be quiet for 2 seconds and re-plans if it changed, so the guard sees a bulk deletion whole before any of it is sent (both found by the M1 run).
  - **Missing sync root:** an error, never a delete.
  - **A local move cut short (Session 48):** swaps and cycles move through a temporary name in the root (`.dsx-move-<node>`), which the scanner ignores. If the agent stopped between the steps, the content stayed hidden there, its place read as deleted, and that delete synced everywhere (found by the crash test under load). Now, before its first scan, the engine puts each one back: where the state still has the node, or where the merge base has it, or beside that place as "name (recovered)" if it's taken. The round then plans the move again. Tested for both stopping points and a taken place.

### 1.8 Selective sync
Users can exclude folders on a device. Excluded folders stay in the Remote tree but are never materialised locally. Local deletion of a folder because it was excluded is not a "delete".

- **As built (F-5.11):**
  - **Storage:** exclusions live in the state database's `excluded` table, and `SyncSnapshot.Excluded` carries them to the planner.
  - **What's removed:** excluding a folder that's on disk trashes only clean content (nothing with local changes not yet uploaded), and the merge base forgets the removed nodes.
  - **What holds:** excluded nodes keep their names, so a new local item with the same name is renamed.

### 1.9 On-demand files (post-v1.0, D-16)
This comes after v1.0, as Phase 10. It uses Apple's **File Provider** (`NSFileProviderReplicatedExtension`) and Windows' **Cloud Files API** (placeholders that hydrate on open). The three-tree engine is designed to support it: "Local" gains a *dehydrated* state. Nothing earlier in the plan needs rework.

### 1.10 Shared folders (mounts)
- A received share appears as a **mount node** in the recipient's tree (default under `Shared with me`, which the user can move). The agent treats a mount like any folder, using the shared node key to reach its subtree.
- The change feed and download tickets cover the owner's subtree for as long as the grant is valid. Losing access (revoke or expiry) removes the mount. Local copies go to the DataSynx local trash, never silently deleted (G2.3).
- **Viewer mounts** are materialised read-only (read-only attribute / POSIX mode). If the user changes a file there anyway, the change is saved as a copy in their own space and they're notified. It's never uploaded into the owner's folder.
- **Editor** changes commit into the owner's namespace and count against the owner's quota. Conflicts between collaborators are handled exactly as between one user's devices (§1.4), with the author's name in the conflicted-copy label.

### 1.11 The engine (as built, F-5.13)
`DataSynx.Agent.Engine.SyncEngine` runs the model above against the real server.

- **A round:**
  1. Scan and settle.
  2. Fetch.
  3. Plan, move the merge base by what already agrees, and plan again.
  4. Local operations.
  5. Plan again.
  6. One commit run.
  7. Move the merge base.

  Every local operation re-checks the disk against what the plan saw just before acting (and again before swapping a finished download in), so a user acting mid-round never loses work: the operation is skipped and the next round re-plans.
- **When rounds run:** while plans are busy, rounds run back to back. Otherwise the engine sleeps until the local watcher, the server's `WatchChanges` stream or the local API wakes it. There is no polling (G4.5). Rounds woken by the watcher scan only the dirty paths. A full scan runs at start, when the watcher lost events, and every 6 hours. A failed round is retried with backoff and reported as *offline* (the server couldn't be reached) or *error*.
- **The Remote tree** (`DataSynx.Sync.Remote.RemoteFetcher`) is fetched with a paged snapshot the first time, then with the change feed. Every node is decoded on the way in:
  - its key is unwrapped under its parent's (`RemoteKeyring`, cached in memory; a re-key replaces the cached key);
  - its name is opened under the parent's NameKey;
  - for files, the current version's sealed root manifest is opened, after checking it against `manifest_hash`, for the whole-file hash, size and modification time. For versions this account wrote, the version MAC and author signature are checked too.

  Anything that fails authentication stops the fetch. A version already checked isn't fetched or opened again.
- **Deletes and restores in the feed:** a deleted node is journalled alone, so the client marks its whole subtree as tombstones. An undelete gives every restored node its own journal position, parents first, so the feed carries the subtree back. A change under a parent the client doesn't know, or `reset_required`, rebuilds the tree from a snapshot. Mounts are left to F-6.5.
- **Commits** (`RemoteCommitter`):
  - **Encoding:** new nodes get fresh keys wrapped under their parent. Names are sealed and indexed under the parent's folder keys. Moves re-wrap the key and re-seal the name under the new parent. File content goes through the upload pipeline, and the version is sealed with the file's MAC key and the account identity key.
  - **Stale content:** a file whose content no longer has the hash the plan saw is left out of the commit, and the next round uploads what's there.
  - **Batching and retries:** at most 1,000 operations per commit, in plan order. Each commit has its own idempotency key, reused when a transient failure is retried, so a lost reply never applies twice.
  - **The reply** goes into the Remote tree at once.
  - **A refusal** ends the run, and the next round re-plans. An over-quota refusal is reported to the user and doesn't loop.
- **Mass deletes:** a held plan is published through the local API, and the user answers (or a configured callback does). Refused, the deleted nodes leave the merge base, so the next round downloads them again instead of deleting them everywhere.
- **Downloads** use a fixed temporary name per version (`.dsx-download-<version>`, ignored by the scanner), so an interrupted download resumes (F-5.8). The file gets the version's modification time before it's swapped in. Temporary files nothing waits for any more are swept on a quiet round.
- **The suite** (`SignInTests.Sync.cs`): two or three real engines, each with its own folder, state database, session and network switch, against the in-process API with PostgreSQL and a file-system store. It covers:
  - creates, edits, moves and deletes;
  - concurrent edits and same-name creates;
  - a rename storm;
  - delete against edit;
  - the mass-delete guard (with a callback, and through the local API);
  - a device offline;
  - rounds killed at random points, with restarts;
  - skewed clocks and odd modification times;
  - a user acting mid-round;
  - stale hashes and lost commit replies;
  - small-edit latency between two running engines (G4.4; measured locally at p50 0.23 s and p95 0.25 s).

  The large-transfer test runs with `DSX_E2E_LARGE_GB`.

## 2. Transfer engine

### 2.1 Pipeline
```mermaid
flowchart LR
  subgraph Upload
    direction LR
    R["Read<br/>(1 MiB buffers, ArrayPool)"] --> CH["Chunk (FastCDC)"] --> HS["Hash<br/>(BLAKE3)"] --> Q{"missing?"} --> CZ["Compress"] --> EN["Encrypt"] --> PK["Pack builder"] --> UP["PUT workers<br/>(adaptive N)"]
  end
```
- Stages are connected by **bounded `System.Threading.Channels`**. When the network is the bottleneck, back-pressure stops reading. **Memory is fixed no matter the file size** (target < 300 MB RSS at peak).
- CPU stages (hash, compress, encrypt) run in parallel across cores. Chunking is sequential per file, but many files are chunked at once.
- Throughput target for the local pipeline: **≥ 1 GB/s on Apple Silicon** (BLAKE3 and AES-GCM are hardware-fast; zstd-3 is the limiter, and it's skipped for incompressible data).
- **As built (F-5.5, `DataSynx.Transfer.Upload.UploadPipeline`):**
  - **Stages:** reader (chunk, BLAKE3, chunk IDs, manifest) → packer (one `PrepareUpload` per batch asks which chunks are missing; only those are compressed and encrypted, in parallel, then packed in file order) → PUT workers (a `PrepareUpload` for the pack's ticket, the PUT, `ConfirmPack`).
  - **Fixed buffers:** every big buffer is allocated once, at its exact size, and reused:
    - three batch buffers (`BatchBytes` plus one maximum chunk);
    - one envelope area per packing upload;
    - `Workers + 1` pack buffers;
    - one compression scratch buffer per CPU worker.
    
    A stage that can't get a buffer waits. With the defaults (8 MiB batches and packs, 4 PUT workers) memory stays under 300 MB at any file size: CI checks 2 GiB; 8 GiB and 50 GiB were run by hand (`DSX_UPLOAD_MEMORY_GB`; nightly per D-25).
  - **Packs:** they aim for `PackBytes` but never exceed the store's `max_pack_bytes`. A chunk too big for any pack is refused up front.
  - **Result:** the caller gets the file's BLAKE3 hash, to check it uploaded what it meant to (an edit during the read is caught by the settle re-stat), and a `NewVersion` sealed with the file's MAC key and the author's identity key.
- **Downloads as built (F-5.6, `DataSynx.Transfer.Download.DownloadPipeline`):**
  - **Verification layers**, each tested on its own:
    - every envelope is authenticated (AES-GCM, bound to its chunk ID);
    - every chunk's content must hash to its ID;
    - the whole file must match the manifest's sealed BLAKE3;
    - the server must give a ticket for every chunk.
  - **Writes:** a chunk that repeats is fetched once and written at each offset. A failed download deletes its temporary file, and the user's copy is only replaced by `ReplaceAtomically` after everything verified.
- Downloads mirror this pipeline: ranged GET workers → verify tag → decrypt → decompress → verify chunk ID → positional write into a sparse temp file.

### 2.2 Maximising bandwidth
- **Parallel connections.** A single TCP stream's throughput is capped by its window and the round-trip time. Uploading several packs at once over separate connections fills the pipe, even for one huge file.
- **Adaptive concurrency (AIMD):** start at 4 concurrent transfers. Increase while aggregate throughput rises by more than 5% per step. Halve on timeouts, 5xx or 503 SlowDown. Cap at 32 (configurable).
- Connection pooling via a tuned `SocketsHttpHandler` (keep-alive, HTTP/2 to providers that support it, large send/receive buffers).
- **Range coalescing** on download: neighbouring chunks in the same pack become one GET.
- No double hop: bytes go **straight to the cloud**, never through DataSynx servers.

- **As built (F-5.7, `DataSynx.Transfer.Scheduling`):**
  - **`TransferScheduler`:**
    - AIMD over bulk concurrency, measured once per interval (1 s): step up by one while there's demand; keep stepping while a step raises throughput by more than 5%; otherwise step back and hold ten intervals before probing again.
    - Halving on congestion: `TicketExecutorOptions.OnCongestion` fires on network errors, timeouts and 408/429/5xx, retried or not.
    - Interactive slots bulk can never take, plus borrowing of idle bulk slots; interactive waiters are served first.
    - Pause and resume.
  - **`BandwidthLimiter`:** a token bucket in GCRA form with a 100 ms burst, changeable at run time; it backs §2.5's caps.
  - **Pipelines:** both take one slot per pack PUT or range GET and run up to the scheduler's maximum workers, with packs of 4 MiB so 16 in flight stay inside the memory budget.
  - **Proven on a simulated shaped link:** shared capacity, a 20 ms round trip, and a per-connection cap of an eighth of the link, so only parallel connections fill it. Uploads reach at least 90% of the link, and 8 KiB interactive uploads keep their idle-link p95 (within 100 ms) while a bulk upload saturates it.

### 2.3 Minimising latency <a id="latency"></a>
- **Priority lanes:** an *interactive* lane (small files, files the user just touched, metadata) has reserved slots that bulk transfers can never take. A document save doesn't queue behind a 200 GB upload.
- **Fewer round trips:** "which chunks are missing?" and "give me upload tickets for them" are one call. The change feed includes download tickets for small files, so device B can fetch immediately.
- **Push, not poll:** each device keeps a server stream open (`WatchChanges`). Notifications fan out across API instances via Postgres LISTEN/NOTIFY.
- **Packs flush when idle**, so a lone small change goes immediately.

Latency budget for a small edit (same region, ~30 ms RTT):

| Step | Budget |
|---|---|
| FS event + settle | 350 ms |
| Chunk/hash/encrypt (small file) | 10 ms |
| Missing-chunks + tickets (1 RTT) | 40 ms |
| PUT pack (1 RTT + transfer) | 80 ms |
| Commit (1 RTT) | 40 ms |
| Notify device B (stream) | 30 ms |
| Device B: list changes incl. tickets (1 RTT) | 40 ms |
| Device B: GET + decrypt + atomic write | 80 ms |
| **Total** | **≈ 0.7 s** → targets **p50 < 2 s, p95 < 5 s** |

### 2.4 Very large files
- No size limit in the design. Manifests are paged (see encryption.md §4.3).
- **Resumable at pack granularity:** at most 32 MiB is redone after an interruption. The agent's transfer journal in SQLite records completed packs. On restart it re-asks the server for the missing set (the server is the source of truth) and continues.
- Downloads record completed ranges of the sparse temp file, and resume where they stopped.
- **As built (F-5.8):**
  - **Uploads** need no journal of their own: re-running the pipeline asks the server which chunks it still lacks, and the server is the source of truth.
  - **Downloads** keep a `<temp>.progress` record of chunks already flushed to disk; a torn last line is ignored, and the final whole-file hash is the backstop.
  - **Expired tickets** for packs and ranges are renewed and retried rather than failed.
- The file can be edited mid-upload. Detection: re-stat after read. Chunks already uploaded are kept (dedup makes them useful), and the planner re-runs.
- Test targets: **50 GB in nightly CI, 500 GB manual pre-release** (D-25).

### 2.5 User controls
Pause/resume, upload and download bandwidth caps (token bucket), "pause on metered network" (Windows metered connection, macOS Low Data Mode), and "pause on battery below X%".
