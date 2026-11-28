# Encryption, Key Management & Sharing

> Requirement: *"Encrypt at rest with no ability for the stored blobs to be decrypted without the client account."*
> Plus (Q5): users can share files and folders with each other, with permissions, and create public links.
>
> This calls for **client-side, zero-knowledge, end-to-end encryption, with sharing done by handing over keys, never by giving the server access.** The DataSynx operator, the cloud providers, and anyone who steals the database plus every bucket still can't read file contents or names. Only the account holder and the people they explicitly share with (or anyone holding a public link) can.

## 1. Threat model

| Adversary | Has | Must NOT be able to |
|---|---|---|
| Cloud provider / bucket thief | All blobs | Read file contents or names; tamper undetected |
| DataSynx operator / DB thief | Postgres + all blobs + server code + logs | Read contents or names; recover passwords; forge a file version undetected; read publicly linked files without the link |
| Network attacker | Traffic (TLS 1.2+ everywhere) | Anything beyond TLS guarantees; replay a ticket beyond its TTL and scope |
| Another DataSynx user | Their own account | Access anything not shared with them; learn whether another account holds a given file |
| Former share recipient | Keys for what was shared, from before revocation | Fetch anything after revocation (server stops serving it). Read names or files added directly in the shared folder after the owner re-keys (§6.3; deeper subfolders keep their keys, D-58). |
| Stolen *unlocked* device | Device + OS session | **Out of scope.** An unlocked device is the user. Mitigation: remote revoke + key rotation. |

**Accepted limitations (documented to users):**
- The server sees: account emails; who shares with whom and which nodes are shared or linked; folder *structure* (node and parent IDs, not names); approximate sizes; change timestamps; IP addresses.
- **Public-key substitution:** a malicious server could hand an owner the wrong public key for a recipient. Mitigations: keys are pinned on first use, there's a key-change warning, and users can compare safety-number fingerprints. A key-transparency log is backlog.
- **Web link viewer:** a browser-based viewer is only as trustworthy as the JavaScript/WASM the server delivers. Mitigations: static, versioned, integrity-hashed assets, a strict Content-Security-Policy, published asset hashes, and desktop apps can open DataSynx links natively.
- Anyone holding a **public link URL** can read what it points to. That's the purpose of a public link.

## 2. Key hierarchy

```mermaid
flowchart TD
  PW["Password<br/>(never leaves device)"] --> A2["Argon2id<br/>per-account salt + params<br/>default 128 MiB × 3, floor 64 MiB × 2"]
  A2 --> ST["Stretched secret (64 B)"]
  ST -- "HKDF 'dsx/auth/v1'" --> AUTH["AuthKey → sent to server<br/>(server stores peppered hash)"]
  ST -- "HKDF 'dsx/kek/v1'" --> PKEK["Password KEK"]
  RK["Recovery Key (24 words)"] -- "HKDF 'dsx/rkek/v1'" --> RKEK["Recovery KEK"]
  PKEK -- wraps --> AMK["Account Master Key (AMK)<br/>random 256-bit"]
  RKEK -- wraps --> AMK
  AMK -- wraps --> IDK["Account identity keys<br/>X25519 (receive shares) + Ed25519 (sign)"]
  AMK -- wraps --> ROOT["Root folder key"]
  ROOT -- wraps --> FA["Folder key A"]
  ROOT -- wraps --> FB["Folder key B"]
  FA -- wraps --> F1["File key 1"]
  FA -- wraps --> FC["Folder key C"]
  FC -- wraps --> F2["File key 2"]
  F1 -- "HKDF" --> CK["ContentKey · ChunkIdKey ·<br/>ManifestKey · VersionMacKey"]
  FA -- "HKDF" --> NK["NameKey · NameIndexKey<br/>(for children's names)"]
  IDK -. "sealed box" .-> SH["Share grant to another user<br/>(wraps folder key A)"]
  LS["Link secret<br/>(in URL #fragment only)"] -. "HKDF → wraps" .-> FC
```

**Per-node key tree:** every folder and every file has its own random 256-bit **node key**, wrapped by its parent folder's key. The root folder key is wrapped by the AMK. This design lets any file or folder be shared, instantly and without re-encrypting anything. Handing over one node key gives access to that node and everything below it, and nothing else.

| Key | Scope | Used for |
|---|---|---|
| AMK | Account | Wraps identity keys and the root folder key. Wrapped by Password KEK and Recovery KEK. |
| Identity keys (X25519 + Ed25519) | Account | Receiving shares; signing share grants and file versions. Public halves published by the server. |
| Device keys (X25519 + Ed25519) | Device | Approving a new device without a password; device-bound tokens. Private keys live in the OS keychain. |
| Folder key | Folder | Wraps child node keys. Derives `NameKey` and `NameIndexKey` for its children's names. |
| File key | File lineage | Derives `ContentKey`, `ChunkIdKey`, `ManifestKey` and `VersionMacKey`. Stays the same across versions, so versions de-duplicate. Copies made inside DataSynx reuse it, so copies de-duplicate too. |
| Link secret | One public link | Wraps the linked node's key. Never sent to the server. |

Notes:
- **Server-side verification of AuthKey:** the server stores `HMAC-SHA256(serverPepper, AuthKey)`. The AuthKey is already Argon2id-stretched. The pepper comes from the server's secret provider, not the DB.
- **Moves** re-wrap the moved node's key under the new parent and re-encrypt its name with the new parent's `NameKey`. That's a few hundred bytes, whatever the folder size.
- On the device, the unwrapped AMK and identity private keys are cached in the OS keychain (macOS Keychain `ThisDeviceOnly`; Windows DPAPI, current user), so the agent can sync after reboot without a password prompt.

## 3. Chunk IDs, chunk keys and de-duplication

- **Chunk ID** = `BLAKE3-keyed(ChunkIdKey_file, plaintextChunk)`. It's keyed per file lineage, so the server can't test "does anyone have this known file?", and identical content in unrelated files produces unrelated IDs.
- **Chunk key** = `HKDF(ContentKey_file, info = "dsx/chunk/v1" ‖ chunkId)`. Anyone holding the file key (owner, share recipients, link holders) can derive the key for any chunk of that file.
- **Nonce** = **96-bit random per encryption, never derived.** zstd output isn't guaranteed byte-stable across versions, so a derived nonce could repeat with different plaintext under one key. That would be catastrophic for GCM.
- **De-duplication scope = a file lineage:** all versions of a file, plus copies made inside DataSynx. An edit to a large file re-uploads only changed chunks, and copying a 50 GB file costs one manifest. Identical content added separately in two places is stored twice. That's the price of making every node shareable on its own without leaking across share boundaries (D-26).

## 4. Formats (all versioned)

### 4.1 Chunk envelope v1
```
offset  size  field
0       4     magic "DSXC"
4       1     format version (1)
5       1     algorithm (1 = AES-256-GCM)
6       1     flags (bit0 = zstd-compressed)
7       1     key generation (incremented when a file is re-keyed, §6.3)
8       12    nonce (random)
20      n     ciphertext
20+n    16    GCM tag
AAD = bytes[0..8) ‖ chunkId(32)       (header + chunk ID; the nonce is protected by GCM itself)
```

### 4.2 Pack v1 (implemented in F-1.7, `DataSynx.Core.Formats.PackWriter` / `PackReader`)
```
pack    = envelope_0 ‖ … ‖ envelope_{n-1} ‖ index ‖ trailer
index   = n × ( chunkId(32) ‖ offset(u64 LE) ‖ length(u32 LE) )      44 bytes per entry, in offset order
trailer = entryCount(u32 LE) ‖ BLAKE3(index)(32) ‖ version(1) = 1 ‖ "DSXP"   41 bytes
```
- The index is **plaintext**: chunk IDs are already opaque keyed hashes, so it leaks nothing new. Workers can **compact packs without any keys**, and the chunk index can be rebuilt from storage alone in a disaster.
- A reader needs **two range reads** to get the index (trailer, then index), and one per envelope.
- The BLAKE3 hash in the trailer detects a corrupt or truncated index. Entries must be contiguous from offset 0, unique, sized within envelope bounds, and exactly cover the data region. Corruption inside an envelope is caught by its GCM tag when the chunk is opened.

### 4.3 File manifest v1 (encrypted with `ManifestKey`; implemented in F-1.8, `DataSynx.Core.Formats.ManifestWriter` / `ManifestReader`)
The ordered chunk list `(chunkId, plaintextLength)`, the whole-file BLAKE3 hash, size, mtime, POSIX mode / Windows attributes, and selected extended attributes. A chunk list longer than one page (29,000 entries, about 1 MiB, roughly files over 55 GB at the 2 MiB average) is **paged** into encrypted manifest pages stored as blobs. The writer emits each page as it fills and the reader fetches one page at a time, so memory stays at about one page for any file size.

All integers little-endian. IDs (`nodeId`, `versionId`) are 16-byte big-endian GUIDs. Sealing is AES-256-GCM (`nonce(12) ‖ ciphertext ‖ tag(16)`) under `ManifestKey`.

Root body (sealed with AAD = `"dsx/manifest/v1\0" ‖ nodeId ‖ versionId`):

| Field | Size |
|---|---|
| magic `"DSXM"` | 4 |
| version = 1 | 1 |
| file size | u64 |
| whole-file BLAKE3 | 32 |
| mtime (Unix ms, signed) | i64 |
| attributes | u32 |
| chunk count | u64 |
| xattr count, then per xattr (sorted by ordinal UTF-8 name): name length u16, name, value length u32, value | 2 + … |
| layout: 0 = inline, 1 = paged | 1 |
| inline: `count × (chunkId 32 ‖ length u32)` · paged: page count u32, then per page `(entry count u32 ‖ BLAKE3(sealed page) 32)` | … |

Page `i` body: `entries × (chunkId 32 ‖ length u32)`, sealed with AAD = `"dsx/manifest-page/v1\0" ‖ nodeId ‖ versionId ‖ i (u32)`.

Integrity: the root lists each sealed page's BLAKE3, and each page's AAD binds its index and version. A page that is substituted, reordered, dropped, duplicated or taken from another version is rejected. The reader also checks that entry counts and chunk lengths add up to the stated chunk count and file size. Limits: xattr names 1–255 UTF-8 bytes, xattrs ≤ 64 KiB in total, pages ≤ 100,000 entries on read (bounds memory against a hostile server). Golden vectors: `tests/DataSynx.Core.Tests/golden/manifest-v1.json`, generated by the independent `manifest_reference.py`.

### 4.4 Encrypted names (implemented in F-1.9, `DataSynx.Core.Formats.EncryptedName`, `DataSynx.Core.Text.NodeNames`)
**Name rules.** Names are stored in Unicode **NFC**, so the same name typed on macOS (often NFD) and Windows matches. A name must be 1–255 UTF-8 bytes after NFC, must not be `.` or `..`, and must not contain `/`, NUL or unpaired surrogates. Characters that are only illegal on Windows (`: * ? " < > | \`, trailing dots/spaces, `CON` etc.) are allowed in the namespace; the Windows agent maps them locally (Phase 5).

**Encrypted name v1:**
- plaintext = `UTF-8(NFC(name)) ‖ 0x80 ‖ 0x00…`, padded to a multiple of **32 bytes**, so ciphertext length reveals only a coarse length bucket;
- `encName = 0x01 ‖ nonce(12) ‖ AES-256-GCM(NameKey_parent, plaintext) ‖ tag(16)`, at most 285 bytes;
- AAD = `"dsx/name/v1\0" ‖ 0x01 ‖ nodeId ‖ parentId` (16-byte big-endian GUIDs), so the server can't move a name to another node or folder;
- on open, padding, UTF-8 and the name rules are all re-checked, so only names a correct client could produce are accepted.

**Name index:** `nameIndex = HMAC-SHA256(NameIndexKey_parent, UTF-8(NFC(fold(NFC(name)))))` lets the server enforce **case-insensitive uniqueness per folder** without seeing names. `fold` is full Unicode case folding (CaseFolding.txt statuses C + F, **Unicode 18.0**, locale-independent) **plus one extra mapping, dotless `ı` → `i`**, frozen as `src/DataSynx.Core/Text/casefold-v1.txt` (generated from the official UCD by `scripts/gen-casefold-table.py`, pinned by a test hash). Unicode's stability policy only ever adds fold mappings, for newly encoded characters. Adopting those is safe for existing names. Any other change would need name-index v2. A CI test compares the table against the runtime's own casing data on every OS, so a newer platform Unicode version is caught. Consequences: `ß` = `ss` = `ẞ`; final sigma matches sigma; the Kelvin sign matches `k`; `ı` = `i` = `I`; Turkish capital `İ` folds to `i̇` and stays distinct from `i`. The aim is that two names the server accepts never collide on a case-insensitive client file system. Full folding covers case-folding file systems (APFS, ext4 casefold). For file systems that compare by upper-casing (NTFS), an exhaustive check over Unicode 18.0's simple upper-case mappings (re-run by the generator) found `ı` (upper-case `I`) to be the only character where upper-casing merges more than full folding, hence the extra mapping. Merging it costs almost nothing: a folder can't hold both `ısık` and `isik`.

### 4.5 Version integrity & authorship (implemented in F-1.9, `DataSynx.Core.Formats.VersionIntegrity`)
`fields = nodeId ‖ versionId ‖ manifestHash ‖ baseVersionId ‖ authorAccountId`, where `manifestHash = BLAKE3(sealed root manifest)` (which itself commits to every page, §4.3) and `baseVersionId` is all zeros for a file's first version. Each committed version carries:
- `versionMac = HMAC-SHA256(VersionMacKey, "dsx/version-mac/v1\0" ‖ fields)`. Only holders of the file key can make or check it, so the server can't forge or splice versions;
- `authorSig = Ed25519(authorIdentityKey, "dsx/version-sig/v1\0" ‖ fields)`. Anyone with the author's published key (including the server) can check who made the change. Clients also check that the author had edit permission at that time, using the owner-signed share grants (§6.1, Phase 6).

The server can still withhold or roll back versions. That's a documented limitation.

### 4.6 Wrapped key record v1 (implemented in F-1.5, `DataSynx.Keys.KeyWrap`)
Every wrapped key (AMK, identity private keys, root/folder/file keys) is 32 bytes and uses one format:
```
version(1) ‖ nonce(12) ‖ ciphertext(32) ‖ tag(16)            = 61 bytes, AES-256-GCM
AAD = version ‖ "dsx/wrap/v1" ‖ 0x00 ‖ purpose(1) ‖ subjectId(16) ‖ generation(1) ‖ wrapperId(16)
```
- `purpose`: 1 AMK-by-password, 2 AMK-by-recovery, 3 identity-agreement-by-AMK, 4 identity-signing-by-AMK, 5 root-folder-by-AMK, 6 folder-by-parent, 7 file-by-parent, 8 node-by-link (wrapper = link ID; F-1.10).
- `subjectId` is the account ID (account keys) or node ID. `wrapperId` is the account ID or parent node ID. IDs are RFC 4122 big-endian GUID bytes.
- So a wrapped key can't be re-attached to another node, moved under another parent, presented as a different kind (file/folder), or replayed at an older generation.

**Password keys:** `stretched = Argon2id(NFC(password), salt16, params, 64 bytes)`, `AuthKey = HKDF(stretched, "dsx/auth/v1")`, `PasswordKEK = HKDF(stretched, "dsx/kek/v1")`.
**Recovery key:** 256 random bits shown as 24 BIP39 English words (8-bit SHA-256 checksum). `RecoveryKEK = HKDF(entropy, "dsx/rkek/v1" ‖ 0x00 ‖ accountId)`.
**Device approval seal v1:** `version(1) ‖ ephemeralPub(32) ‖ nonce(12) ‖ ciphertext(32) ‖ tag(16)` (93 bytes). Key = `HKDF(X25519(ephemeral, devicePub), salt = ephemeralPub ‖ devicePub, "dsx/device/approval/v1" ‖ 0x00 ‖ accountId)`. AAD = `version ‖ "dsx/device/approval/v1" ‖ 0x00 ‖ accountId ‖ devicePub`.
**Device name seal v1** (`DataSynx.Keys.DeviceNames`, D-50): `version(1) ‖ nonce(12) ‖ ciphertext ‖ tag(16)`.
- **Key:** `HKDF(AMK, "dsx/device/name/v1" ‖ 0x00 ‖ accountId)`.
- **AAD:** `version ‖ "dsx/device/name/v1" ‖ 0x00 ‖ accountId ‖ deviceId`.
- **Plaintext:** the NFC name in UTF-8 (1–255 bytes) ‖ `0x80` ‖ zeros to a multiple of 32.

The AMK isn't known before sign-in, so a new device registers the one byte `0x00` ("pending"), then seals its name with `RenameDevice` once it has unlocked the account.

All of these are covered by golden vectors from an independent Python reference (`tests/DataSynx.Keys.Tests/golden/keys_reference.py`).

### 4.7 Share grant v1 (implemented in F-1.10: format and signature in `DataSynx.Core.Formats.ShareGrant`, sealing in `DataSynx.Keys.ShareSeal`)
**Grant** (121 bytes, integers little-endian, IDs as 16-byte big-endian GUIDs):
`"DSXG" ‖ 0x01 ‖ shareId ‖ nodeId ‖ kind (1 folder, 2 file) ‖ nodeKeyGeneration ‖ role (1 Viewer, 2 Editor) ‖ canReshare (0/1) ‖ granterAccountId ‖ recipientAccountId ‖ recipientKeyFingerprint(32) ‖ createdAt (i64 Unix ms) ‖ expiresAt (i64 Unix ms, 0 = never)`.
- `signature = Ed25519(granterIdentityKey, "dsx/share-grant/v1\0" ‖ grant)`. The server and every client can verify a grant without secret keys, so the format lives in `DataSynx.Core` (server projects can't reference `DataSynx.Keys`).
- `recipientKeyFingerprint = SHA-256("dsx/identity-fp/v1\0" ‖ X25519 public ‖ Ed25519 public)`, the recipient's pinned identity keys (also the basis for safety numbers, F-6.1). A grant made for one identity key can't be accepted with another.

**Sealed node key** (93 bytes): `0x01 ‖ ephemeralPublic(32) ‖ nonce(12) ‖ AES-256-GCM(k, nodeKey) ‖ tag(16)`, with
- `k = HKDF-SHA256(X25519(ephemeral, recipientX25519), salt = ephemeralPublic ‖ recipientX25519, info = "dsx/share/seal/v1" ‖ 0x00 ‖ SHA-256(grant))`;
- AAD = `0x01 ‖ "dsx/share/seal/v1\0" ‖ SHA-256(grant)`.

The sealed key is bound to the exact grant, so pairing it with a different grant (e.g. Viewer → Editor) fails. **Accepting** a share means: verify the signature with the granter's pinned key, check the grant names this account and its fingerprint, check it hasn't expired, then open the node key. Golden vectors: `tests/DataSynx.Keys.Tests/golden/sharing-v1.json` from the independent `sharing_reference.py`.

## 5. Account lifecycle

| Event | What happens to keys |
|---|---|
| Sign-up | Device creates AMK, Recovery Key, identity keys and root folder key. It uploads the verifier, wrapped AMK (×2), wrapped identity private keys, public identity keys and wrapped root key. The user **must confirm** they've saved the recovery key. |
| Login on a new device | Derive AuthKey → authenticate (+ MFA) → receive the wrapped AMK → unwrap locally. Or approve from an existing device. |
| Change password | Re-wrap AMK under the new Password KEK and replace the verifier. No data or shares are touched. |
| Forgot password, has recovery key | Unwrap via Recovery KEK, set a new password, re-wrap. |
| Forgot password, no recovery key, no logged-in device | **Data is unrecoverable** (D-20). Shares *received* are also lost, but the sharer can re-share. |
| Revoke device | Refresh tokens invalidated immediately. Optional re-key of the account root (§6.3). |
| Delete account | Asked with the password (and second factor): every session ends, the account's shares and links are paused (D-69). Kept within 7 days: everything is as it was. After 7 days: its shares end as revoked, its metadata is deleted and every object it stored is deleted from every store, then checked gone. |

## 6. Sharing

### 6.1 Sharing with another DataSynx user
1. The owner chooses a file or folder, recipient email(s) and a permission: **Viewer** (read) or **Editor** (read + write), optionally with **can re-share** and an **expiry**.
2. The owner's client fetches the recipient's public identity keys. Keys are pinned on first use, and a change triggers a warning. Fingerprints can be compared in the app.
3. The client seals the node key to the recipient (§4.7) and signs the grant. The server stores the share as *pending*. If the recipient doesn't have an account yet, they get an invite email, and the owner's agent completes the seal automatically once they've signed up.
4. The recipient accepts. The shared item appears in their tree as a **mount** (by default under a top-level `Shared with me` folder, which they can move). Their agent unwraps the node key with their identity key and syncs the subtree like any other.
5. Writes by editors are stored in the **owner's** storage and count against the **owner's** quota. Edits are signed (§4.5).
6. **Permissions are enforced server-side** (viewers can't commit, nobody gets tickets outside their grants) and checked client-side via the signed grants.

### 6.2 Public links
1. The owner creates a link to a file or folder. The client generates a 256-bit **link secret S**.
2. Key derivation (implemented in F-1.10, `DataSynx.Keys.PublicLinks`). The **link ID** (chosen by the client) is the HKDF context everywhere, so one link's secret can't open another link's record.
   - With an **optional password**: `S' = HKDF(S ‖ Argon2id(password, linkSalt, 32 bytes), "dsx/link/password/v1", linkId)`. The salt is 16 bytes. The Argon2id cost defaults to the floor (64 MiB × 2), because links are opened in browsers, including on phones; the parameters are stored with the link. Without a password, `S' = S`.
   - `LinkKEK = HKDF(S', "dsx/link/kek/v1", linkId)` wraps the node key as a key-wrap v1 record (§4.6) with purpose 8 `NodeByLink`, subject = node ID, wrapper = link ID.
   - `LinkAuth = HKDF(S', "dsx/link/auth/v1", linkId)`. The server stores only `SHA-256(LinkAuth)` and compares in constant time. Even with its database, the server can't derive LinkAuth or LinkKEK; that needs S.
   - **Link metadata v1** (F-6.7) tells the viewer what the link points at, since the item's name lives under its parent's key, outside the link. The key is `LinkMetaKey = HKDF(S', "dsx/link/meta/v1", linkId)`. The record is `1 ‖ nonce ‖ AES-256-GCM(kind ‖ UTF-8 NFC name ‖ 0x80 ‖ 0…)`:
     - kind is 1 for a folder and 2 for a file;
     - the plaintext is padded to a multiple of 32 bytes;
     - the AAD is `1 ‖ "dsx/link/meta/v1\0" ‖ linkId ‖ nodeId`.

     The name must follow the name rules. The format has golden vectors in `sharing-v1.json`, which the C# and TypeScript readers both pass.
3. URL: `https://<host>/l/<linkId>#<base64url(S)>` (43 characters, no padding; only the canonical encoding is accepted). **The `#fragment` is never sent to the server** by browsers.
4. Opening the link: the web link viewer (or the desktop app) derives LinkAuth and presents it. The server checks it, plus expiry, revocation and takedown, and returns the wrapped node key, the sealed metadata and a one-hour **link session** (F-6.7). With the session, the viewer lists folders inside the link (names under each folder's key, which the viewer derives downwards from the linked node's key) and gets download tickets for current versions inside it. Decryption happens in the browser or app.
   - **The link's key generation:** a link wraps the node key of one generation. Re-keying the linked node (§6.3) leaves the link unable to open the node's new wrappings, so the owner's client makes a new secret for each of the node's links when it re-keys (`UpdateLink.new_secret`), which changes their URLs.
5. Because the link wraps the *node key*, **folder links are live**: they show the folder's current contents.
6. Options: expiry date, password, download-only (no preview), revoke at any time (takes effect immediately). Access is logged for the owner (time, approximate location, no content).

### 6.3 Revocation & re-keying
- Revoking a share or link stops the server serving it immediately: no metadata, no tickets.
- A former recipient may still hold keys for content they could reach before. The owner's client therefore **re-keys** the shared node: it generates a new node key (incremented key generation) and re-wraps direct children. New versions use the new keys. Existing chunks stay as they are. Optionally, the owner can run **"re-encrypt existing content"** as a background job (re-upload of the subtree).
- **As built (F-6.6, D-58):** the owner's agent revokes, then re-keys a shared folder in one commit (`RekeyNode`): its new key wrapped under its parent, and each direct child's key re-wrapped and name re-sealed under it. It then seals the folder's other live grants from the owner to the new key (`UpdateShare`), and recipients' agents restart those mounts with it. Links to the folder stop until they get a new secret (the URL changes). Everything inside keeps its key, so a former recipient who kept keys can still open what they could reach before, and anything later added to a subfolder they knew; but not the folder's own children's names or anything added directly in it, and the server no longer serves them any of it. A shared *file* is not re-keyed: its versions are sealed under its key. Re-encrypting existing content is in the backlog (D-58).

## 7. Implementation rules (also in GUARDRAILS)

- All crypto goes through `DataSynx.Core.Crypto`, which exposes operations (`SealChunk`, `WrapNodeKey`, `SealShareGrant`, `DeriveLinkKeys`…), not primitives.
- Every format has **golden test vectors**. A byte change means bumping the format version.
- Secrets are held in `SecretBytes`, zeroed after use, never logged, never put in exceptions or telemetry.
- Constant-time comparison for MACs, tags and verifiers.
- **"Server is blind" test** (F-9.4): write files, names, shares and links containing canary strings, then scan every byte in Postgres, all blob stores and all server logs. It must find none. Link secrets must never appear in server access logs.
- External cryptographic review before v1.0 (F-9.4).
