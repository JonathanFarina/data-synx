# Encryption & Key Management

> Requirement: *"Encrypt at rest with no ability for the stored blobs to be decrypted without the client account."*
>
> This calls for **client-side, zero-knowledge, end-to-end encryption.** The DataSynx operator, the cloud providers, and anyone who steals the database plus every bucket together still cannot read file contents or file names.

## 1. Threat model

| Adversary | Has | Must NOT be able to |
|---|---|---|
| Cloud provider / bucket thief | All blobs | Read file contents or names; tamper without detection |
| DataSynx operator / DB thief | Postgres + all blobs + server code + logs | Read contents or names; recover the user's password; forge a valid file version undetected by clients |
| Network attacker | Traffic (TLS 1.2+ everywhere) | Anything beyond TLS guarantees; ticket replay beyond its TTL and scope |
| Malicious/compromised *other* account | Their own valid account | Learn whether another account stores a given file (no cross-account dedup) |
| Stolen *unlocked* device | Device + OS user session | **Out of scope.** An unlocked device is the user. Mitigations: remote device revoke and key rotation. |

**What the server can see (accepted metadata leakage, documented to users):** account email; device names (user-chosen, could be encrypted later); number of files and folders; folder *structure* (node and parent IDs, not names); approximate file sizes (chunk/pack sizes); timestamps of changes; IP addresses. This matches comparable E2EE products (e.g. Tresorit, Proton Drive). Hiding tree shape would cost server-side concurrency control and is not proposed.

## 2. Key hierarchy

```mermaid
flowchart TD
  PW["Password<br/>(never leaves device)"] --> A2["Argon2id<br/>salt = per-account random<br/>params stored per account"]
  A2 --> ST["Stretched secret (64 B)"]
  ST -- "HKDF 'dsx/auth/v1'" --> AUTH["AuthKey<br/>sent to server at login"]
  ST -- "HKDF 'dsx/kek/v1'" --> PKEK["Password KEK<br/>never leaves device"]
  RK["Recovery Key<br/>(256-bit, shown once as 24 words)"] -- "HKDF 'dsx/rkek/v1'" --> RKEK["Recovery KEK"]
  AMK["Account Master Key (AMK)<br/>random 256-bit, created on device at sign-up"]
  PKEK -- "AES-256-GCM wrap" --> W1["Wrapped AMK #1<br/>(stored on server)"]
  RKEK -- "AES-256-GCM wrap" --> W2["Wrapped AMK #2<br/>(stored on server)"]
  AMK --> W1
  AMK --> W2
  AMK -- "HKDF 'dsx/chunk-id/v1'" --> CIK["ChunkIdKey<br/>(keyed BLAKE3)"]
  AMK -- "HKDF 'dsx/content/v1'" --> CKR["ContentKeyRoot"]
  AMK -- "HKDF 'dsx/meta/v1'" --> MK["MetadataKey<br/>(names, manifests)"]
  AMK -- "HKDF 'dsx/name-index/v1'" --> NIK["NameIndexKey<br/>(HMAC of names for uniqueness)"]
  CKR -- "HKDF(info = chunkId)" --> CK["Per-chunk key"]
```

Notes:
- **Server-side verification of AuthKey:** the server stores `HMAC-SHA256(serverPepper, Argon2id-light(AuthKey))`. AuthKey is high entropy, so a fast KDF is enough. The pepper lives in the secret store, not the DB.
- **Key epoch:** the AMK carries a `keyEpoch`. Rotation (e.g. after a device revoke) creates a new AMK. New data uses the new epoch. Old epochs stay wrapped under the new AMK so history remains readable. Re-encrypting old data is an optional background job.
- **Device keys:** each device generates an X25519 (encryption) and Ed25519 (signing) key pair at registration. Private keys live in the OS keychain. This allows "approve new device from an existing device" (AMK wrapped to the new device's public key) without typing the password, and is the foundation for future sharing.
- **On the device**, the unwrapped AMK is cached in the OS keychain (macOS Keychain with `kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly`; Windows DPAPI scoped to the user) so the agent can sync after reboot without a password prompt.

## 3. Why the chunk ID is keyed and the chunk key is derived

- **Chunk ID** = `BLAKE3-keyed(ChunkIdKey, plaintextChunk)`. Because it is keyed per account, the server cannot run a "do you have this known file?" confirmation attack, and two accounts storing the same file produce unrelated IDs. **De-duplication is therefore per account only.** That's the price of zero knowledge, and it's accepted.
- **Chunk key** = `HKDF(ContentKeyRoot, info = "dsx/chunk/v1" ‖ chunkId)`. Any device in the account can rebuild the key for an existing chunk from its ID alone. That is what makes de-dup work: a new file can reference an existing chunk without fetching or storing its key.
- **Nonce** = **96-bit random per encryption, never derived.** Compression output isn't guaranteed to be byte-identical across zstd versions, so a deterministic nonce could repeat with different plaintext under the same key. That would be catastrophic for GCM. De-dup works at the chunk-ID level, so ciphertext doesn't need to be deterministic.

## 4. Formats (all versioned)

### 4.1 Chunk envelope v1
```
offset  size  field
0       4     magic "DSXC"
4       1     format version (1)
5       1     algorithm (1 = AES-256-GCM)
6       1     flags (bit0 = zstd-compressed)
7       1     key epoch
8       12    nonce (random)
20      n     ciphertext
20+n    16    GCM tag
AAD = bytes[0..20) ‖ chunkId(32)
```
Binding the chunk ID into the AAD means the server can't substitute one chunk for another undetected.

### 4.2 Pack v1
A pack is a plain concatenation of chunk envelopes plus a **plaintext footer** of `(chunkId, offset, length)` entries, a footer length and the magic `"DSXP"`. Chunk IDs are already known to the server (they're keyed hashes), so the footer leaks nothing new. It lets workers **compact packs without any keys**, and lets the chunk index be rebuilt from storage alone in a disaster.

### 4.3 File manifest v1 (encrypted with MetadataKey)
Contains the ordered chunk list `(chunkId, plaintextLength)`, the whole-file BLAKE3 hash, size, mtime, POSIX mode / Windows attributes, and selected extended attributes. Manifests over 1 MiB (roughly files over 50 GB) are **paged**: the root manifest lists encrypted manifest pages, which are stored as blobs. This keeps multi-TB files practical.

### 4.4 Encrypted names
`encName = AES-256-GCM(MetadataKey, NFC(name))` with AAD = `nodeId ‖ parentId`, so a name can't be moved onto another node.
`nameIndex = HMAC-SHA256(NameIndexKey, casefold(NFC(name)))` lets the server enforce "no two entries in a folder with the same case-insensitive name" (needed for macOS/Windows) without seeing names.

### 4.5 Version integrity
Each committed version includes `versionMac = HMAC(MetadataKey, nodeId ‖ versionId ‖ manifestHash ‖ baseVersionId)`. Clients verify it before applying, so a malicious server can't forge or splice versions. It can still withhold or roll them back, which is a documented limitation.

## 5. Account lifecycle and its consequences

| Event | What happens to keys |
|---|---|
| Sign-up | Device creates AMK and Recovery Key. It uploads AuthKey verifier material, Wrapped AMK #1 and #2, KDF params and the device public keys. The user **must confirm** they've saved the recovery key before continuing. |
| Login on a new device | Fetch KDF params, derive AuthKey, authenticate (+ MFA), receive Wrapped AMK #1, unwrap locally. Or approve from an existing device. |
| Change password | The client re-wraps the AMK under the new Password KEK and replaces the AuthKey verifier. No data is re-encrypted. |
| Forgot password, has recovery key | Unwrap via the Recovery KEK, set a new password, re-wrap. |
| Forgot password, **no** recovery key, no logged-in device | **Data is unrecoverable.** This is inherent to the requirement, and accepted: no escrow (D-20). |
| Revoke device | Refresh tokens are invalidated immediately. Optionally the AMK is rotated to a new epoch so future data is unreadable even with keys copied off that device. |
| Delete account | Metadata is deleted. Blobs are queued for GC. |

## 6. Implementation rules (also in GUARDRAILS)

- All crypto goes through `DataSynx.Core.Crypto`. That is the only namespace allowed to call `AesGcm`, `HKDF`, libsodium, `RandomNumberGenerator`, and so on. It exposes misuse-resistant operations (`SealChunk`, `OpenChunk`, `WrapKey`…), not primitives.
- Every format has **golden test vectors** checked into the repo. A change that alters the bytes must bump the format version.
- Secrets are held in pinned buffers where practical and zeroed after use (`CryptographicOperations.ZeroMemory`). They are never logged, never serialised into exceptions and never sent in telemetry.
- MACs and tags are compared in constant time (`CryptographicOperations.FixedTimeEquals`).
- An automated **"server is blind" test** (F-8.4) writes files containing canary strings and names, then scans every byte in Postgres, the blob stores and the server logs for the canaries. It must find none.
- Cryptographic design gets an external review before v1.0 (F-8.4).
