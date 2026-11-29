# Server, Accounts & Operations

## 1. API surface (`DataSynx.Protocol` v1, gRPC)

| Service | RPCs |
|---|---|
| `AccountService` | `Register` · `VerifyEmail` · `ResendVerification` · `PreLogin` (stable fake parameters for unknown addresses, so no enumeration) · `Login` → MFA challenge or session · `CompleteMfa` · `Refresh` · `Logout` · `GetAccount` · `BeginTotpEnrollment` · `ConfirmTotpEnrollment` · `DisableMfa` · `RegenerateBackupCodes` · `ChangePassword` · `StartRecovery` / `CompleteRecovery` (with the recovery key) · `ReplaceRecoveryKey` (with the current auth key, F-8.6) · `ListSecurityEvents` · `DeleteAccount` (password and code again; signs out everywhere, pauses shares and links, deleted after 7 days, F-3.9) · `KeepAccount` (with the token a sign-in returns while the account waits to be deleted) |
| `DeviceService` | `ListDevices` · `RenameDevice` · `RevokeDevice` · `RequestDeviceApproval` · `ListPendingApprovals` · `ApproveDevice` (AMK sealed to the new device's X25519 key) · `DenyDevice` · `GetDeviceApproval` |
| `QuotaService` | `GetUsage` |
| `NamespaceService` | `GetSnapshot` (paged, one consistent position) · `ListChanges` (from a cursor, optionally with download tickets for small files) · `WatchChanges` (stream of "changed" signals) · `Commit` (atomic operations: create, update, move, delete, undelete, re-key, mount; restoring a version or a deleted node is a commit) · `GetVersions` · `GetManifest` · `ListTrash` · `PurgeFromTrash` |
| `TransferService` | `BeginUpload` (a session per new version) · `PrepareUpload` (missing chunks and pack tickets in one call) · `ConfirmPack` · `GetDownloadTickets` (coalesced pack ranges) · `GetManifestPageTickets` |
| `KeyDirectoryService` | `GetPublicIdentity` (by account ID or email) · `GetIdentityHistory` (for key-change warnings). Keys are published at registration. |
| `SharingService` | `CreateShares` (sealed grants, or invites for addresses without an account) · `ListShares` (owned or received) · `AcceptShare` · `DeclineShare` · `UpdateShare` · `RevokeShare` · `CompletePendingShare` (after an invitee signs up) · `ListShareGrants` (grants along a share, for checking authors) |
| `LinkService` | `CreateLink` · `ListLinks` · `UpdateLink` · `RevokeLink` · `GetLinkAccessLog`; anonymous and rate-limited: `GetLinkInfo` · `OpenLink` (LinkAuth → wrapped node key and a link session) · `ListLinkFolder` · `GetLinkDownloadTickets` · `ReportLink` (F-7.4) |
| `DiagnosticsService` | Anonymous and rate-limited: `Report` (opt-in client crash reports and usage counts, allow-listed, into the server's telemetry; F-8.14, D-63) |
| `AgentService` | Local only, served by the agent to the desktop UI and shell integrations over a Unix domain socket or named pipe for the same OS user, with a per-start token read from a 0600 file (F-5.12, D-61, clients.md §1): `GetStatus` · `WatchStatus` · `Pause` · `Resume` · `ListConflicts` · `DismissConflict` · `ListUnsyncable` · `GetSelectiveSync` · `SetExcluded` · `ListLocalTrash` · `RestoreLocalTrash` · `ConfirmMassDelete` · `SetBandwidthLimits` · `ListShares` · `AcceptShare` · `DeclineShare` · `TrustNewKeys` · `ShareFolder` · `ListOwnedShares` · `RevokeShare` (F-6.5, F-6.6); onboarding for the desktop app (F-8.2, D-61): `GetSetup` · `SignUp` · `ConfirmRecoveryKey` · `VerifyEmail` · `SignIn` · `CompleteSignIn` · `KeepAccount` (a sign-in to an account waiting to be deleted: keep it or not, F-3.9) · `ChooseFolder` · `ListRemoteFolders` · `StartSync` · `SignOut`; for the tray (F-8.3): `ListActivity`; preferences (F-8.4): `GetPreferences` · `SetPreferences` · `MoveFolder` · `ListAccountDevices` · `RenameAccountDevice` · `RevokeAccountDevice`; history and trash (F-8.5): `ListVersions` · `RestoreVersion` · `ListServerTrash` · `RestoreFromServerTrash` · `PurgeFromServerTrash`; security (F-8.6): `GetSecurity` · `ChangePassword` · `ReplaceRecoveryKey` · `DeleteAccount` (F-3.9; signs this device out, its files stay) · `ListDeviceApprovals` · `ApproveDevice` · `DenyDevice` · `ListContacts` · `MarkContactVerified` · `RequestApproval` · `CancelApproval`; public links (F-8.7): `CreateLink` · `ListLinks` · `UpdateLink` · `RevokeLink` · `GetLinkAccessLog`; desktop integration (F-8.15): `RegisterApp`; updates (F-8.13): `Shutdown` (an app updated in place restarts the older agent; `Setup.agent_version` says which it is) |
| `AdminService` | Stores (`AddStore`, `UpdateStore`, `ProbeStore`, `SetStoreDisabled`) · profiles (`UpsertStorageProfile`, `SetTierStorageProfile`, `SetUserStorageProfile`) · tiers and quotas (`UpsertTier`, `SetQuotaOverride`) · users (`SearchUsers`, `SuspendUser`, `GetUserUsage`) · `SetFeatureFlag` · `ExportUsage` · `TakedownLink` · admins and the audit trail (`CreateAdmin`, `ListAdminAudit`) · `GetSystemHealth` (F-7.3) · link abuse reports (`ListLinkReports`, `ResolveLinkReports`, F-7.4). Admin principals only, MFA required, fully audited. |

The contracts are the `.proto` files in `src/DataSynx.Protocol/Protos` (packages `datasynx.account.v1`, `datasynx.admin.v1`, `datasynx.namespace.v1`, `datasynx.transfer.v1`, `datasynx.sharing.v1`). A test keeps this table in step with them. Services whose items aren't built yet answer `UNIMPLEMENTED`.

**Versioning (F-4.1, D-47).**
- Every package carries its major version (`.v1`). Within a version, changes are **additive only**: new services, RPCs, messages, fields, enum values. Fields and values are never renumbered, retyped, renamed or moved in or out of a `oneof`; a removed one has its number reserved.
- Peers ignore what they don't know, so an older client works with a newer server and the reverse. Clients must treat an unknown enum value as "unspecified", and servers must give new fields a default that means the old behaviour.
- A breaking change means a new package (`.v2`) served beside the old one until clients have moved.
- **Enforced by test:** `tests/DataSynx.Protocol.Tests/protocol-lock.txt` records every service, RPC, message, field, enum value and reserved number. A test compares the compiled contracts with it on every run, rejects breaking changes, and asks for the lock to be regenerated (`DSX_UPDATE_PROTOCOL_LOCK=1`) after additive ones, so each contract change is a reviewable diff. The local check (`scripts/check.sh`) also compares the lock with the one on `origin/main`, so a breaking change can't slip in by regenerating the lock.
- **Before the first release only,** a breaking change to a contract that no shipped client uses can be accepted deliberately: `DSX_ACCEPT_BREAKING_PROTOCOL="D-nn: reason"` appends a `# break:` line to the lock, and the decision is recorded. After the first release this is never done.
- **Style** (also tested): packages `datasynx.<area>.v<N>` in matching folders, C# namespaces `DataSynx.Protocol.<Area>.V<N>`, PascalCase types and RPCs, lower_snake_case fields, enum values prefixed with the enum's name and `<ENUM>_UNSPECIFIED = 0`.
- **Conventions:** byte fields carry raw bytes; IDs are 16-byte big-endian UUIDs; times are Unix seconds (`*_unix_seconds`, 0 = none); pages use `page_size` / `page_token` / `next_page_token`; expected outcomes (a commit conflict, a failed probe) are in the reply, and errors use gRPC status codes.

REST/JSON is exposed only for health checks, email-verification and invite links, the server-proxied file-system blob endpoint, and (via gRPC-Web) the browser link viewer and admin console.

**Auth tokens (F-3.3, D-39):** access token = short-lived (15 min) JWT signed with Ed25519 (`EdDSA`), scoped to account, device and session. Refresh token = opaque 256-bit random (`dsx_rt_…`), **stored hashed**, rotated on every use, with reuse detection that revokes the session family. Refreshes must be signed by the device's own key, so tokens are bound to the device. Details in §2 below.

## 2. Database schema (PostgreSQL, sketch)

```
accounts(id, email_ci UNIQUE, email_verified_at, kdf_params jsonb, kdf_salt,
         auth_verifier, wrapped_amk_pw, wrapped_amk_recovery,
         identity_x25519_pub, identity_ed25519_pub, wrapped_identity_priv, wrapped_root_key,
         storage_profile_id, tier, quota_bytes, suspended_at, created_at, deleted_at)
identity_key_history(account_id, x25519_pub, ed25519_pub, valid_from)
devices(id, account_id, name, platform, x25519_pub, ed25519_pub, created_at, last_seen_at, revoked_at)
sessions(id, account_id, device_id, refresh_hash, family_id, expires_at, revoked_at)
mfa_totp(account_id, secret_enc, confirmed_at) ; mfa_backup_codes(account_id, code_hash, used_at)

namespace_heads(account_id, seq, floor_seq)              -- journal head: positions handed out in-txn (F-4.2)
nodes(account_id, node_id, parent_id, kind, enc_name, name_index, wrapped_key, key_generation,
      current_version_id, mount_share_id, seq, deleted_at, trashed_by, PRIMARY KEY(account_id, node_id),
      UNIQUE(account_id, parent_id, name_index) WHERE deleted_at IS NULL)   -- root: no parent, name or key
versions(account_id, version_id, node_id, base_version_id, size_bytes, stored_bytes, manifest_hash,
         manifest_root, manifest_pages, version_mac, author_account_id, author_sig, device_id,
         key_generation, created_at, expires_at)
version_chunks(account_id, version_id, chunk_id)          -- refcount source (F-4.4)
journal(account_id, seq bigint, op, node_id, version_id, device_id, at,
        PRIMARY KEY(account_id, seq))                    -- what happened at each position

chunks(account_id, chunk_id, pack_id, offset, length, refcount, pinned_until,
       PRIMARY KEY(account_id, chunk_id))
packs(pack_id, account_id, size_bytes, live_bytes, state, created_at)
pack_locations(pack_id, store_id, object_key, state, verified_at)
stores(id, provider, display_name, settings jsonb, credentials_enc, version, disabled_at,
       last_probe_at, last_probe_ok, updated_by)          -- admin-managed (F-2.7, D-46)
storage_profiles(id, display_name, write_store_id, is_default)  -- also tiers/accounts.storage_profile_id
shares(share_id, owner_account_id, node_id, granter_account_id, via_share_id NULL, recipient_account_id NULL,
       recipient_email, role, can_reshare, status, grant_bytes, grant_signature, sealed_node_key,
       mount_node_id, created_at, expires_at, updated_at)   -- F-6.2 (migration 0020); a mount is a kind-3 node
links(id, owner_account_id, node_id, wrapped_node_key, auth_verifier, password_salt NULL,
      download_only, expires_at, revoked_at, taken_down_at, created_at)
link_access_log(link_id, at, ip_prefix, user_agent_class, bytes)
usage_daily(account_id, day, logical_bytes, physical_bytes, upload_bytes, download_bytes, link_bytes)
admins(id, email_ci, auth_verifier, totp_secret_enc, role, disabled_at)
admin_audit(id, admin_id, action, target, at, ip)
feature_flags(key, value jsonb)
audit_log(id, account_id, device_id, event, ip, at)
```

Partitioning: `journal`, `version_chunks` and `chunks` are hash-partitioned by `account_id` once volume warrants it.

**Migrations and data access (F-3.1, D-37).** The schema lives in versioned SQL files, `src/DataSynx.Data/Migrations/NNNN_name.sql`, embedded in the assembly and applied by `MigrationRunner`. Data access is Npgsql with hand-written SQL.
- **Each migration** runs in one transaction with its bookkeeping row, under `lock_timeout = 10s`, so a failure leaves nothing half-applied. `-- dsx:no-transaction` opts out, e.g. for `CREATE INDEX CONCURRENTLY`.
- **Concurrent runs** (many instances starting) are serialised by a Postgres advisory lock. This is mutation-checked: without the lock, the 8-runner test fails.
- **The runner refuses** an applied migration whose SQL changed (SHA-256, line endings normalised) and a gap (an earlier migration missing while later ones are applied). It **tolerates a database ahead of the code**, because that's normal mid-way through a rolling deploy.
- **Expand → migrate → contract:** a migration with a destructive statement (drop, rename, type change, `SET NOT NULL`, truncate) must start with `-- dsx:contract` (enforced by a test).
- **Start-up:** with `Database:MigrateOnStartup` the host migrates at start; otherwise it refuses to start while migrations are pending, so code never runs against an older schema.
- **Schema snapshot:** `tests/DataSynx.Data.Tests/schema-snapshot.txt` (tables, columns, constraints, indexes, read from the catalogue) is checked on every test run, so each schema change is a reviewable diff. Regenerate with `DSX_UPDATE_SCHEMA_SNAPSHOT=1`.
- **Tests** use a fresh database per test class on real Postgres (`PostgresTestDatabase`): in CI via the pinned `postgres:18.6` image, locally via `make up` + `make test-db`.
- **Tables arrive with the items that use them.** Migration 0001 (F-3.1) creates accounts, identity-key history, devices, sessions, MFA and the audit log. It enforces key and verifier byte lengths, the D-34 KDF bounds and normalised-email uniqueness in the database itself, and device names are stored sealed (`enc_name`).

**Registration and email verification (F-3.2).** `AccountService.Register` / `VerifyEmail` / `ResendVerification` (gRPC, `datasynx.account.v1`).
- **The client creates every key** (F-1.5) and sends only the KDF parameters and salt, its AuthKey, the wrapped AMK (password and recovery), its public identity keys and wrapped private keys, and the wrapped root-folder key. The server stores `HMAC-SHA256(pepper, AuthKey)` as the verifier, never the AuthKey; the pepper is a server secret (F-2.6), created on first use.
- **Proof of possession:** the request carries an Ed25519 signature by the new identity key over a domain-separated message binding the account ID, normalised email, both public keys and the root-folder ID (`RegistrationProof`). Registrations that fail it, or any length, UUID or KDF-floor check, are `InvalidArgument` and store nothing.
- **No enumeration:** registering an address that already has an account returns the same empty success; the owner gets an "already registered" email instead. Resend is silent for unknown or verified addresses and throttled per account. A client-chosen account ID that's already in use is `AlreadyExists` (it reveals nothing about any email).
- **Verification links** are `{App:PublicBaseUrl}/verify-email#<token>`: 32 random bytes, stored only as SHA-256, single-use, expiring after `Registration:VerificationTtl` (48 h). The token sits in the URL **fragment**, so it never reaches server logs, proxies or `Referer`; a page on the **web host** (F-7.5: `web/src/verify`, strict CSP, Subresource Integrity, no inline script) posts it to the API's `/api/verify-email`, which accepts cross-origin calls from `Web:Origins` only. The page says "expired or already used" without telling which, as the API doesn't either.
- **Uploads are gated** on `email_verified_at` (`Registration.MayUploadAsync`); the upload calls that enforce it arrive with F-4.4. Open sign-up is the `Registration:Open` flag (default **off**: closed instances refuse with `PermissionDenied`).
- **Email (D-38):** emails are written to `email_outbox` in the **same transaction** as the account, and a dispatcher sends them over SMTP (`Email:Smtp`, MailKit; any provider, Mailpit in dev). It runs in the Workers host, or in the API with `Email:DispatchInProcess` for single-host installs. Many dispatchers can run at once (`FOR UPDATE SKIP LOCKED`; mutation-checked). Temporary failures back off exponentially (30 s doubling, capped at 1 h, `MaxAttempts` 8); a 5xx reply fails permanently. Bodies are wiped once sent or failed, because they hold one-time links. Plaintext SMTP is refused at start-up except to a local relay.

**Sign-in and sessions (F-3.3, D-39).** `PreLogin`, `Login`, `Refresh`, `Logout`, `GetAccount`.
- **PreLogin** returns the account's KDF parameters and salt. An unknown address gets the default parameters and a salt of `HMAC(prelogin-salt-key, address)`, a server secret, so it's stable across calls, restarts and instances, and shaped like a real reply.
- **Login** takes the email, the AuthKey and this device: a client-generated device ID, its sealed name, platform, X25519 and Ed25519 public keys, and a fresh Ed25519 signature over `DeviceProof.LoginMessage` (email, device ID, both public keys, a timestamp within `Auth:ProofClockSkew`, 5 min). Format and proof checks come before the account lookup, so no refusal depends on whether the address exists. A wrong password and an unknown address both give the same `UNAUTHENTICATED`; the unknown case still runs the HMAC and a constant-time comparison. Signing in with the password registers and approves the device; a device signing in again must present the same keys; a revoked device is refused (`PERMISSION_DENIED`, sign in as a new device); a device ID owned by another account or another key is `ALREADY_EXISTS`. The reply carries the session and the account's wrapped key material.
- **Refresh tokens** are single use. A refresh must be signed by the session's device over `DeviceProof.RefreshMessage` (the token's hash, the device ID and a timestamp). The signature is checked **before** reuse detection, so a thief with the token but not the device key can neither use it nor sign the user out by tripping reuse. A token presented again revokes its whole session family (`RefreshTokenReused` audit event), with one exception: the same device retrying within `Auth:RefreshReuseGrace` (30 s) while the token it was swapped for is still unused (a lost response). That retry supersedes the unused successor. Sessions end after `Auth:RefreshIdleLifetime` (30 days) without a refresh. Clients must not refresh concurrently.
- **Access tokens** are validated strictly: exactly `{"alg":"EdDSA","typ":"at+jwt","kid":…}`, a known key, then issuer, audience, `exp`/`iat` within a 30 s skew and no longer-lived than configured. Every authenticated call also checks that the session family is live, the device isn't revoked and the account isn't suspended, so sign-out and revocation take effect on the next call, not 15 minutes later.
- **Signing keys** are server secrets (`token-signing-key:<kid>`). The first has a fixed ID, so instances starting together create exactly one. A rotated key is published first and signs only after 60 s, and instances reload the key list every 30 s, so every instance knows a key before tokens signed with it arrive. Old keys keep verifying until deleted.

**Namespace and change feed (F-4.2).** `NamespaceService.GetSnapshot` / `ListChanges` (`datasynx.namespace.v1`).
- **Every account has a namespace from the start:** a trigger on `accounts` creates its journal head and root folder in the registration transaction (existing accounts were back-filled by migration 0011). The root has no parent, name or wrapped key of its own: its key is read from `accounts.wrapped_root_folder_key` and `root_folder_generation`, so password changes and recovery never touch nodes.
- **Journal positions are gap-free and visible in order.** A change takes its positions by updating the account's `namespace_heads` row inside its own transaction (`NamespaceJournal.AppendAsync`). That row stays locked until commit, so a later position can't become visible before an earlier one, and a rollback hands its positions back. A test with 40 concurrent writers (a quarter rolling back) and 4 readers tailing the feed shows no gaps and no reader ever skipping a change. Each changed node is stamped with its position (`nodes.seq`); `journal` records what happened at each one.
- **The change feed is state-based:** nodes whose position is after the cursor, oldest first, each with its current state, so a node changed many times appears once. A deleted folder takes its subtree to trash (`trashed_by`), but only the folder gets a new position: its change covers what's below it.
- **Snapshots** page through live nodes in node-ID order. The cursor is the head position when the first page was read, so `ListChanges` from it brings in anything that changed while paging, and the client converges.
- **Cursors** are opaque (`c1.<position>`). One that doesn't parse, is ahead of the head, or is older than `floor_seq` (where compacted history starts) gets `reset_required`, and the client snapshots again.
- **Manifests** up to 64 KiB come inline with their version; larger roots are fetched with `GetManifest` (F-4.4).

**Commit protocol (F-4.3).** `NamespaceService.Commit` (sync-and-transfer.md §1.3).
- **All or nothing:** a commit's operations (create folder or file, new version, move/rename, delete, undelete, re-key) apply in order in one transaction, each at the next journal position. The first operation that conflicts stops the commit; nothing is applied, its positions are given back, and the reply names the operation, the reason (`CHANGED`, `NAME_TAKEN`, `PARENT_MISSING`, `NODE_MISSING`, `ALREADY_EXISTS`, `CYCLE`, `UPLOAD_INCOMPLETE`) and the node's current state (for a name clash, the sibling that has the name). The server never picks a winner.
- **One commit per account at a time:** a commit locks the account's journal head first, so every check (base positions, name uniqueness, cycles) is race-free. Fifty concurrent commits for the same name, or from the same base, give exactly one success and forty-nine conflicts.
- **Bases:** every operation on an existing node carries the node's position the client derived it from (`base_seq`); a new version must also build on the current version and use the node's current key generation.
- **Names** are unique per folder through `name_index` (case-insensitive by construction, encryption.md §4.4); trash frees a name. **Moves** carry the key re-wrapped under the new parent and the name re-encrypted; a folder can't move into itself or below itself. **Trash** takes the subtree (only the top gets a new position); undelete brings back exactly what went with it, in place or somewhere new. **Re-keying** a folder replaces its key (generation + 1) and re-wraps every live direct child, each child at its own position; the root is re-keyed through the account's keys instead.
- **Versions** are checked as far as the server can without keys: the manifest hash must be the BLAKE3 of the sealed root, and the author signature must verify with the caller's identity key over exactly the version's fields (encryption.md §4.5). A restore or in-DataSynx copy reuses an existing version's chunk set, which must match the count and digest the new version declares (`version_chunks`). New content arrives through upload sessions (F-4.4); until then such a version is `UPLOAD_INCOMPLETE`. The superseded version leaves history after the tier's retention period.
- **Idempotency:** each commit carries a 16-byte key. A retry with the same key and request gets the original reply without applying again (even fifty at once); the same key with a different request is refused. Only successful commits are kept: a conflict applied nothing, so its retry evaluates afresh. Old keys are removed by the janitor (F-4.7).
- **Shapes** are checked before anything else: IDs, EncryptedName v1 and key-wrap v1 record forms, lengths, 1–1000 operations. A mount's placement has no wrapped key and every other node's has one. Writes through a share arrive with F-6.4.

**Key directory (F-6.1).** `KeyDirectoryService` (`datasynx.sharing.v1`).
- **Public identity keys** by account ID or email address (normalised as at sign-up), with their fingerprint, and an account's key history oldest first. Accounts being deleted aren't offered. Lookups are limited per caller (`key-lookup.account`, 120 a minute), enough to share and too few to sweep for addresses.
- **The server is never trusted for keys.** The fingerprint (`SHA-256("dsx/identity-fp/v1\0" ‖ X25519 ‖ Ed25519)`) is computed from the keys, and clients compute it again. Clients pin the first keys they see for an account in their state database (`IdentityPins`, trust on first use); a later lookup that differs is reported as a key change and not used until the user accepts it. **Safety numbers** (`SafetyNumber`, golden vectors in `sharing-v1.json`) are 60 digits in 12 groups of 5, the same from both sides, for comparing pins out of band; a match marks the pin verified.

**Shares (F-6.2).** `SharingService` (`datasynx.sharing.v1`), table `shares` (migration 0020).
- **What the server checks in a grant** (it can't open the sealed key): the signature under the caller's *current* identity key; that the grant names this share, node, node kind and the node's current key generation; that its granter is the caller; that the recipient is an account (not the owner, not the caller, not being deleted) and the fingerprint is of their *current* keys (a key change is `FAILED_PRECONDITION`, so the client checks and seals again); a creation time within 10 minutes of the server's clock; an expiry in the future. Shapes first: grant 121 bytes, signature 64, sealed key a 93-byte v1 record. The root and mounts can't be shared.
- **Lifecycle:** `CreateShares` stores a grant as *pending* and emails the recipient; `AcceptShare` places it in the recipient's tree as a mount node (kind 3, no wrapped key, `mount_share_id`) through the commit protocol, which makes it *active*. A retry of the same accept returns the first reply. A mount in trash can be placed again with `CreateMount`; the old one then can't be restored next to it. `DeclineShare` (recipient) and `RevokeShare` (owner or granter) end it. `UpdateShare` replaces the grant (role, re-share right, expiry), signed and sealed again by its granter. Expiry isn't a stored status: a share past it reads as `EXPIRED` and can't be accepted.
- **Re-shares** go through the share they come from (`scope.share_id`): it must be the caller's, active, unexpired and carry the re-share right, and the node must be its root or inside it. A re-share can't give a higher role or a later (or no) expiry than its parent, and goes only to existing accounts. The owner sees every share of their nodes; a re-sharer sees the ones they granted. Only the granter re-signs a share; the owner can revoke any.
- **Ending cascades:** declining, revoking or narrowing a share ends (as *revoked*) every re-share made through it that it no longer allows: all of them for an end or a lost re-share right, those with a higher role or a later expiry for a narrowing. The ended shares' mounts then go to their holders' trash, so the change reaches their devices. Access follows the share's status (F-6.3), so this step is a courtesy and is done after the status change commits.
- **Invites** go to addresses with no account: no grant, only the promised role, re-share right and expiry, and an email that says who shared a file or a folder (never its name, which the server can't read). Only the owner invites, and 50 a day at most (`share-invite.account`). Once someone has signed up *and confirmed* that address, the owner's `ListShares` shows their account ID, and the owner's client completes the invite with a grant giving exactly what was promised (`CompletePendingShare`).
- **Limits:** 1–100 shares per call; changing calls count against `share.account` (600 an hour). Pages of `ListShares` are newest first, with opaque tokens.

**Calls through a share (F-6.3).** Every namespace and transfer call takes a scope: empty for the caller's own namespace, or a share ID.
- **Checked on every call:** the share must be the caller's, active and unexpired (`ShareScopes.ResolveAsync`); otherwise `PERMISSION_DENIED`. Nothing about access is cached, so revocation and expiry take effect on the next call (D-54).
- **Only the subtree:** the shared node and what lies below it in the owner's tree, trash included, with mounts (the owner's own received shares) left out. A node or version outside it is `NOT_FOUND`, exactly as if it didn't exist. Trash and purging stay the owner's (`PERMISSION_DENIED` through a share); writes arrive with F-6.4 (`UNIMPLEMENTED` until then).
- **Snapshots** page through the live subtree. The shared node itself comes without parent, name or wrapped key: the recipient's mount gives it a place and the share gives its key.
- **The change feed** pages through the owner's journal positions (cursors are the owner's) and returns what the share covers, plus what a following device needs. Moves record the parent they left (`journal.from_parent_id`, migration 0021), which tells the two apart:
  - a node moved out of the subtree comes as deleted (only its ID, kind and position);
  - a folder moved in from outside comes with everything below it;
  - if a folder above the shared node goes to trash, the shared node comes as deleted.

  A randomised test applies the feed to a snapshot through creates, moves in, out and around, and deletes, and checks the result is exactly the subtree each round. It also checks that every node and version is reachable through the share exactly when it is inside.
- **Watching:** one stream can watch the caller's namespace and any shares together; a change to a share's owner signals that share's scope. Shares are checked again whenever the caller's own tree changes (ending a share trashes its mount there) and at least every 30 seconds (expiry). A share that no longer gives access is reported once with `access_lost` and dropped.
- **Downloads** through a share are tickets for versions in the subtree, metered to the owner, whose storage it is.

**Editor writes (F-6.4).** A commit or upload through a share needs the Editor role (a viewer gets `PERMISSION_DENIED`).
- **Inside the share only:** every node an operation touches, and every new parent, must be in the shared subtree; the shared node's own place (move, trash) and re-keying are the owner's, as are mounts. Commits to one account run one at a time, so the check can't race.
- **The editor's versions, the owner's storage:** a version's author is the editor, and its signature must verify with the editor's identity key over the editor's ID, so an editor can't pass a version off as the owner's. The version lives in the owner's tree and counts against the owner's quota.
- **Uploads:** a session begun through a share is in the owner's account but records its editor and share (migration 0022). Only that editor continues or commits it (anyone else gets `NOT_FOUND`), and the share is checked again on every call, so narrowing it to Viewer stops an upload in progress. The editor needs a verified address, and so does the owner.
- **Clients check authors themselves:** `ListShareGrants` gives a share's holder (or the owner) every grant along it: on the shared node, above it and inside it, in any status. `EditRights` (agent) accepts a version only if its author is the owner, or holds an Editor grant for the node or an ancestor, valid when the version was made, chained back to the owner through grants that carried the re-share right. A grant can't show its revocation, so this proves the right was given; refusing writes after a revocation is the server's part.

**Public links (F-6.7).** `LinkService` (`datasynx.sharing.v1`), tables `links`, `link_sessions` and `link_access_log` (migration 0023). The key derivation is in encryption.md §6.2.
- **What the server keeps:** `SHA-256(LinkAuth)`, the node key wrapped under LinkKEK, the client-sealed metadata (kind and name) and the password's Argon2id parameters. It can open none of these without the secret in the URL fragment.
- **Creating:** links point at a live file or folder in the caller's tree, or in a share whose re-share right they hold. The root and mounts can't be linked. Shapes are checked: a 61-byte key wrap, a 32-byte hash, metadata v1, and password parameters between the floor (64 MiB × 2) and 1 GiB × 10 with one lane. The owner (of the node) and the link's creator list, change (expiry, download-only, a new secret) and revoke it, and read its access log.
- **Opening (anonymous):** `GetLinkInfo` (is there a password, and its parameters), then `OpenLink` with LinkAuth.
  - **What makes a link dead:** it is unknown, expired, revoked or taken down; its owner is suspended or leaving; it went through a share that has ended; its node is in trash; or its node was re-keyed since the link's key was wrapped (F-6.6). Such a link is listed with `needs_new_secret` until `UpdateLink` gives it a new secret, which also records the node's current key generation. A wrong LinkAuth gets the same `NOT_FOUND`, compared in constant time.
  - **Rate limits:** guesses are limited per network (`link-open.ip`, 30 a minute) and per link (`link-open.link`, 60 a minute, so many networks can't share the work).
  - **The session:** a successful open returns the wrapped key, the metadata, the node (without parent, name or wrapped key) and a one-hour link session. Its token is stored only as a hash.
- **Browsing (anonymous, with the session):** `ListLinkFolder` lists the live children of a folder inside the link, without mounts. `GetLinkDownloadTickets` gives tickets for the *current* version of a live file inside it, with its manifest root and pages.
  - Every call checks that the link is still live, so revoking it, a new secret or a takedown ends its sessions at once.
  - Anything outside the link is `NOT_FOUND`.
  - Bytes are metered to the owner as link bytes and added to the access log entry.
- **Access log:** each open records the time, the network (/24 or /48, never the address), the kind of client (browser, desktop app, other, never the user-agent string) and the bytes downloaded.
- **Secrets stay out of logs:** LinkAuth and session tokens travel only in request bodies, never in URLs or headers. A test checks the server's logs for LinkAuth, the session tokens and the secret.
- **Takedown:** `AdminService.TakedownLink` (operator and above, with a 1–200 character reason, audited) stops a link at once and ends its sessions. The owner sees when it was taken down.
- **Browsers** reach `LinkService` and `AdminService` over gRPC-Web, and only from the origins in `Web:Origins` (CORS). Every other service stays HTTP/2 gRPC only.

**Uploads and downloads (F-4.4).** `TransferService` (`datasynx.transfer.v1`), plus `NamespaceService.GetManifest` and small-file tickets in `ListChanges`.
- **Bytes never pass through the API.** Clients PUT packs and GET ranges straight to and from stores with short-lived tickets (1 hour, or the store's maximum if lower), and never learn which provider is behind them (G3.2).
- **Upload sessions** (`BeginUpload`): one per new version, for 24 hours, extended by each call. They need a verified email address and an account that isn't suspended. A retried `BeginUpload` for the same version returns the same session.
- **One round trip for the common case** (`PrepareUpload`): the client sends the version's chunk IDs (batches of up to 10,000) and the packs it has built; the reply lists the chunks the server doesn't have and a ticket for every planned pack holding at least one of them. Packs of chunks that are already stored get no ticket, so stored chunks are never uploaded again (de-duplication per account). Chunks a session relies on are pinned for as long as it lasts.
- **Packs are checked against the store** (`ConfirmPack`): the object must be there at the planned size (the store has already checked its transport checksum through the ticket); the server reads the trailer and index itself (two ranged reads, at most 65,536 entries), requires them to be exactly what the client reported, and checks the index with the same reader clients use (hash, contiguity, coverage). Only then does it record the pack's location and its chunks. Each pack records its store (`pack_locations`): switching an account's profile changes where new packs go and nothing else.
- **Commit** (F-4.3) takes a version from a session only if the session is this version's and still open, declared exactly the chunk set the version declares (count and digest), holds every one of those chunks stored, and has every manifest page uploaded (confirmed with the store just before the commit). The session's chunk set becomes the version's, reference counts rise in the same transaction, and the bytes of chunks no version referenced before become the version's `stored_bytes`.
- **Downloads** (`GetDownloadTickets`): chunks of a version the caller can read, and nothing else. Neighbouring chunks in one pack (gaps under 64 KiB, ranges up to 64 MiB) share a range, and each range gets a ticket for exactly its bytes, from the store the pack is in. Files up to 256 KiB come with their ranges in `ListChanges` when asked. Paged manifests are downloaded page by page (`GetManifestPageTickets`), roots too large to inline with `GetManifest`.
- **Metering:** confirmed packs count as uploaded bytes and issued ranges as downloaded bytes (F-3.8).
- **Proof:** the full path (session, tickets, PUT, confirm, commit, ranged download, byte-for-byte compare) runs against the file system and the SeaweedFS, Azurite and fake-gcs-server emulators by switching the account's storage profile, with no other change; earlier files stay downloadable from the stores they went to.

**Change notifications (F-4.5).** `NamespaceService.WatchChanges`.
- **Across instances through PostgreSQL:** a trigger on `namespace_heads` (migration 0014) sends `NOTIFY dsx_namespace_changed` with the account ID whenever its journal head moves. Notifications go out only when the commit does, and repeats within a transaction fold into one. Every API instance keeps one listening connection (`ChangeNotifier`) and signals the account's watch streams on that instance, so a commit on any instance reaches devices watching through any other. No extra infrastructure.
- **Signals, not data:** a watcher gets "something changed" and calls `ListChanges`. Bursts coalesce (one pending signal per stream). A stream whose cursor is behind the head (or unreadable) is signalled as soon as it opens; it subscribes before reading the head, so a change in between is never missed.
- **Resilience:** if the listening connection drops, the instance reconnects within about a second and signals every watcher, since notifications may have been missed. Devices reconnect when a stream ends.
- **Bounds:** a stream ends when its access token expires (`UNAUTHENTICATED`: refresh and watch again) and after 30 minutes at most (which also spreads streams across instances after a deploy). One account may hold 64 streams per instance (`RESOURCE_EXHAUSTED` beyond).
- **Measured:** with two API instances, a commit on one reaches a watcher on the other with a 95th percentile under 500 ms (a test of 40 commits, from the start of the commit call to the signal).

**Version history, trash and retention (F-4.6, D-25).**
- **History:** `GetVersions` lists a file's versions newest first (keyset pages of up to 500). The current version never expires. A superseded version gets `expires_at` set to the moment it was superseded plus the account's tier retention (30 days by default; a later tier change doesn't move expiries already set). Restoring an old version is an ordinary `Commit` (`UpdateFile` whose new version reuses the old one's chunk set). Once the old version has left history, that commit is `UPLOAD_INCOMPLETE`.
- **Trash:** `ListTrash` lists nodes deleted in their own right, newest deletion first (keyset pages of up to 1000). A deleted folder's contents come back with it, so they aren't listed separately. Restoring is a `Commit` (`Undelete`).
- **Purging** (`PurgeFromTrash`, 1–1000 nodes, all or nothing) takes each top-level trash item with everything that went to trash with it.
  - Every version of those nodes is deleted, and their chunks' reference counts drop, in one transaction under the account's journal lock.
  - The node rows stay as tombstones (`purged_at`; a purged file has no current version). Each purged top gets a journal position (`Purge`), so devices see it through the change feed: still deleted, and gone from trash.
  - A purged node can't be restored or purged again. Anything else is `FAILED_PRECONDITION`.
  - Unreferenced chunks and the manifest pages of deleted versions are left for GC (F-4.7), which deletes the stored objects.
- **Retention sweep** (Workers, `RetentionService`, hourly; `Retention:Interval`, `Retention:BatchSize`):
  - deletes superseded versions past `expires_at`, lowering reference counts;
  - purges trash items older than their account's tier retention, counted from the deletion, exactly as a user purge would.
  - It works in bounded batches and is safe on several workers at once: expired versions are claimed with `SKIP LOCKED`, and trash is re-checked under the account's journal lock before purging.

**Garbage collection, compaction and the upload janitor (F-4.7).** These run in the Workers (`MaintenanceService`, every 10 minutes; `Maintenance:*` settings) with the same store registry as the API. Every step is a bounded transaction, safe on several workers at once.
- **Chunks:** a chunk is deleted from the index when all of these hold:
  - no version references it;
  - its pin has passed (chunks reported present to an upload are pinned for 24 h);
  - no open upload session declared it.

  Its pack's live byte count drops by its size. Commits and GC lock the chunk row, so whichever gets it first wins. GC deletes a row only if it is still unreferenced once locked, and a commit counts the references it actually took. If a chunk vanished in between, the commit applies nothing (`UPLOAD_INCOMPLETE`, so the client uploads again). A restore also share-locks its source version, so retention can't delete it mid-commit. A randomised race test of commits, deletes, purges and retention sweeps against two collectors (including compaction) checks that no live chunk is lost: every referenced chunk is indexed, counted exactly and reads back byte for byte.
- **Packs:** a confirmed pack with no chunks is retired. A pack whose live bytes fall below 50% of its size is compacted:
  - a worker claims it for 30 minutes;
  - it copies the live chunk envelopes byte for byte into a new Pack v1 in the account's write store (no keys are needed);
  - it switches the chunk index over in one transaction;
  - it retires the old pack.

  A retired pack's objects are deleted after a 7-day grace period, because download tickets already issued may still read it.
- **Uploads:**
  - A planned pack that was never confirmed is forgotten once its session closes or after 24 h (deleting the row is what stops a late confirmation).
  - Expired sessions are deleted, and so are committed ones after 7 days.
  - Idempotency keys go after 7 days.
  - Manifest pages are forgotten once no version needs them and no open session is writing them.
- **Deleting objects:** a step that forgets an object queues it in `object_deletions` in the same transaction (migration 0016). The queue is then worked off store by store. A failure (store down or unknown) stays queued with an attempt count and the exception type, never its message, and doesn't hold up other stores. Nothing is ever left in a store untracked.

**Scrub (F-4.9).** Part of each maintenance pass, 200 pack locations at a time (`Maintenance:ScrubBatchSize`), least recently attempted first, so every stored copy is visited in turn; multi-worker safe through claims. Each check:
- confirms the object exists at the recorded size;
- reads its trailer to confirm it carries the recorded index hash (a few bytes);
- when the copy's last full check is older than `Maintenance:ScrubChecksumInterval` (30 days), also streams the whole object and compares its SHA-256 and MD5 with the pack's.

When a check finds a problem:
- it records a finding in `scrub_findings` (migration 0018): one open finding per copy, refreshed by later checks;
- it logs an error (event 4205, with the store, account and pack IDs, never object keys);
- it counts the problem on `datasynx.scrub.problems`, tagged with the problem and store, for alerting.

A clean check marks the copy verified and resolves its open finding. A store that can't be reached is skipped and logged (event 4206), never reported as damage. Retired packs aren't scrubbed. The scrub never repairs or deletes anything; repair is an operator action (see the stores runbook).

**Concurrency (F-4.6 to F-4.9).** Every writer takes row locks in one global order: namespace head, nodes, versions, chunks (by account and chunk ID), packs, then usage counters (by account). Commits, purges, retention, GC and compaction therefore don't deadlock with each other. Any transaction PostgreSQL still aborts as a deadlock or serialization conflict is retried whole (`Transient.RetryAsync`), since it applied nothing.

**Two-factor sign-in (F-3.4, D-40).** TOTP (RFC 6238: SHA-1, 6 digits, 30 s, what every authenticator app supports) plus 10 single-use backup codes.
- **Setup** (signed in): `BeginTotpEnrollment` returns a 160-bit secret (base32 and an `otpauth://` URI for a QR code); `ConfirmTotpEnrollment` checks a code from the app, turns two-factor on and returns the backup codes, shown once. Setup can't be restarted while two-factor is on, so a stolen session can't swap in its own secret.
- **Login:** with two-factor on, a correct password returns only `mfa_required` and a challenge (`dsx_mfa_…`, stored as SHA-256, 5 minutes, 5 wrong codes). No device is stored and no wrapped keys leave until `CompleteMfa` succeeds with a TOTP or backup code. Device checks (revoked, hijacked ID) happen before the challenge is issued; suspension is checked again at completion.
- **Codes:** the current step ±1 is accepted (clock drift), and each step works once per account (`last_used_step`), so an observed code can't be replayed. Backup codes are `XXXXX-XXXXX` from a 30-letter alphabet with no look-alike characters (about 49 bits), typed in any case with or without the dash, and stored as `HMAC(mfa-backup-code-key, account ‖ code)`.
- **Turning it off or regenerating backup codes** needs the password (AuthKey) and a current TOTP or backup code.
- **At rest:** the TOTP secret is envelope-encrypted under the master key with a per-account purpose (`mfa-totp:<account>`), so it's useless to someone with only the database. Every change is audited (`MfaEnabled`, `MfaDisabled`, `BackupCodeUsed`, `BackupCodesRegenerated`, `MfaFailed`).

**Changing the password and recovery (F-3.5, D-41).** Neither touches the account master key (AMK), so every file, folder and received share stays readable; only the AMK's password wrap changes (and, on recovery, its recovery wrap). End-to-end tests prove it: data and a share made before are opened, by AEAD unwrap, from a fresh install after each change.
- **ChangePassword** (signed in) needs the current AuthKey and the `key_material_version` the client last saw; if another device changed the password first, it's `ABORTED` (sign in again). It sets the new KDF salt and parameters, verifier and password wrap, bumps the version, signs out every *other* session, audits `PasswordChanged` and emails the owner.
- **StartRecovery(email)** returns a one-time challenge (`dsx_rec_…`, stored as SHA-256, 15 minutes, 5 failures) and the account's wrapped key material, except the password wrap (the one wrap a password guesser could attack offline). The recovery wrap is safe to hand out because the recovery key is 256 bits. Unknown or suspended addresses get a decoy of the same shape: UUIDv7-shaped IDs, KeyWrap-sized blobs, KDF values matching PreLogin's, stable per address, from a server secret. A decoy fails exactly like a wrong recovery key (same status, same message).
- **CompleteRecovery** carries the new password material and a **new recovery key** (recovery always replaces it, since the old one may have been exposed), signed by the account's identity key over `RecoveryProof.Message`. Only the AMK unwraps that key, so the signature proves the client opened the AMK with the recovery key; it also binds the challenge and every new value. It signs out every session, audits `AccountRecovered` and emails the owner.
- **With two-factor on**, recovery also needs a TOTP or backup code. If those are lost too, `send_email_code` emails an 8-digit code bound to that challenge; using it completes the recovery **and turns two-factor off** (the recovery key plus control of the email replace the password plus the phone), and the notification says so.

**Devices and password-less approval (F-3.6, D-42).** `DeviceService`: `ListDevices`, `RenameDevice`, `RevokeDevice`, `RequestDeviceApproval`, `ListPendingApprovals`, `ApproveDevice`, `DenyDevice`, `GetDeviceApproval`.
- **List, rename, revoke** are scoped to the caller's account (another account's device is `NOT_FOUND`). Names are sealed on the client. Revoking a device ends its sessions in the same transaction and blocks it from signing in again; it would have to register as a new device. Re-keying what the revoked device could read is the clients' job (`AccountKeys.RekeyRootFolder`, encryption.md §6).
- **Approval:** the new device sends `RequestDeviceApproval` with its email, device ID, keys and a login-style proof of possession, and gets a request ID and a secret poll token (`dsx_dap_…`, hashed; 10 minutes). A signed-in device of the account lists pending requests, computes the **comparison phrase** from the relayed keys (`DeviceKeys.ComparisonPhrase`: five BIP39 words, 55 bits of SHA-256 over both public keys) and checks that it matches the new device's screen. Then it calls `ApproveDevice` with the AMK sealed to the new device's X25519 key (`AccountKeys.ApproveDevice`, 93 bytes, opaque to the server) and the new device's sealed name. That registers the device (approved, attributed to the approver). The new device polls `GetDeviceApproval`, signed with its key over `DeviceProof.ApprovalPollMessage`. Once approved, the first poll returns a normal device-bound session, the wrapped key material and the sealed AMK, and wipes the seal from the server (a check constraint allows a seal only while a request is approved-but-uncollected).
- Denied, expired and approved-then-revoked requests never yield a session. Requests for unknown or suspended addresses, and beyond 5 open requests per account, are stored without an account: they stay pending until they expire, exactly like a real request nobody approves.

**Disaster recovery note:** encrypted manifests and packs live in object storage. On top of that, the Workers write a daily **encrypted-at-rest export of each changed account's namespace and durable state** (already opaque to us) to an export store (F-4.10). Combined with Postgres PITR backups, this means losing the database is never the same as losing the data.
- **Content:** the account's rows from one consistent snapshot, as `row_to_json` JSON lines.
- **Protection:** gzip, then AES-256-GCM in 1 MiB frames bound to the account, their position and the final frame, under a per-export key wrapped by the server master keyring.
- **Location:** `exports/<account>/<time>-<seq>.dsxe`, so the store alone finds the newest export. The newest 7 per account are kept.
- **Restoring:** `DataSynx.Workers restore-namespace` brings an account back, all or nothing, into a database at the same schema version that doesn't have it. Corrupt, altered or truncated exports, a wrong keyring and a schema mismatch are refused.
- See [disaster-recovery.md](../runbooks/disaster-recovery.md).

## 3. Abuse & safety controls
Rate limits per IP and per account (login, PreLogin, register). Exponential lockout on failed logins. Email verification required before upload. Quota enforced at `PrepareUpload` and `Commit`. Audit log of security events (login, new device, MFA change, password change, recovery, device revoke, share/link created or revoked), surfaced to the user in the app. Public-link endpoints are rate-limited per link and per IP. Admins can take down a link reported for abuse without seeing its content. Account deletion takes effect after a 7-day cancellation window.

**Built in F-3.7 (D-43):**
- **Rate limits** are fixed windows shared by every API instance (table `rate_limits`, one atomic upsert per hit). Every unauthenticated account call is limited per client network: the full IPv4 address, or the IPv6 /64, since one subscriber gets a whole /64. PreLogin, StartRecovery (and separately the emailed recovery code) and device-approval requests are also limited per email address, the same for addresses with and without accounts. A gRPC interceptor applies them by request type. Over the limit is `RESOURCE_EXHAUSTED` with a `retry-after` trailer (seconds); the verification page's endpoint answers HTTP 429 with `Retry-After`. Defaults are in `RateLimiter.DefaultRules`, and each can be overridden, e.g. `Abuse:Rules:login.ip:Limit`.
- **Login lockout** is per email address (table `login_failures`). After 5 failures (wrong password or wrong second-factor code), each further failure locks the address for twice as long, 1 minute up to 15 (kept short because anyone can trigger it for any address; the per-IP limits do the heavy lifting). Unknown addresses lock out identically. Only a *complete* sign-in clears the count, so knowing the password doesn't buy unlimited code guesses. Failures are forgotten after 24 hours.
- **Nothing identifying is stored by either:** buckets are `HMAC(abuse-control-key, scope ‖ key)` under a server secret.
- **Client address:** `Network:TrustedProxies` lists the reverse proxies whose `X-Forwarded-For` is believed (one hop). With none listed, forwarded headers are ignored, even from localhost.
- **Security log:** every audit event records the device and the client's network prefix (IPv4 /24, IPv6 /48; never a full address). `ListSecurityEvents` pages through it, newest first, for the apps to show. Share and link events join it with F-6.
- Still to come: per-account limits on authenticated calls (with the file API, F-4), per-link limits (F-6), and a cleanup job for expired counters and challenges (Workers).

**Tiers, quotas and usage metering (F-3.8, D-44):**
- **Tiers** (`tiers`) set the default quota, what it counts (`quota_basis`: 2 = **physical**, the encrypted bytes actually stored after dedup, the default; 1 = logical, the sum of file sizes), the largest file, and how long versions are kept (D-25). Migration 0008 seeds `default`: 50 GiB physical, 30-day versions. Admins manage tiers in F-3.10. Every account has a `tier_id`, and `quota_bytes_override` beats the tier either way (up, down or 0); a NULL quota means unlimited.
- **Quota checks (F-4.8):**
  - **At commit:** each new version passes `Quotas.EnsureFitsAsync`. The check runs last, once the bytes the version adds are known, under the account's `usage_current` row lock, so concurrent commits can't both take the last bytes. Otherwise the commit is `QUOTA_EXCEEDED` and applies nothing. The check fails a version that is larger than the plan's largest-file limit, or one that would exceed the quota on the plan's basis.
  - Only versions that add bytes are refused, so a copy, a restore or a fully de-duplicated upload still fits after a quota is lowered below current use.
  - **At upload:** `PrepareUpload` refuses pack tickets that wouldn't fit (`RESOURCE_EXHAUSTED`). On a physical plan that means the ticketed pack bytes; on a logical plan, any upload once the quota is reached. This check is unlocked and early, so nothing is uploaded in vain; the commit is the exact check.
- **Counters (F-4.8):** `usage_current` is live; every account gets a row when it is created (migration 0017, which also back-filled existing accounts).
  - A commit adds the version's size (logical) and the stored length of chunks it is the first to reference (physical).
  - Purges and the retention sweep take off the deleted versions' sizes, and the length of chunks nothing references any more.
  - Chunk rows are always locked before usage rows, so these never deadlock with each other.
  - Once a day, before the first snapshot of a new day, the Workers reconcile every account's counters against the data. Each account is locked first, then read, so commits in flight aren't lost. Corrections are logged.
  - The GC race test checks that the counters are exact after the race.
- **Metering (D-31):** `usage_daily` has one row per account per UTC day. `UsageMeter.RecordTransferAsync` adds upload, download and link bytes as they happen (one atomic upsert, called by F-4.4 and F-6). After the day ends, the Workers host's `UsageSnapshotService` fills in stored logical and physical bytes, tier and quota. Snapshots are idempotent and safe on several workers. After downtime it fills up to 7 missed days, each recorded with when it actually ran. A first-ever run starts at yesterday, since values can't be back-dated. Rows are kept 24 months, then purged. They carry no foreign key, so they outlive a deleted account (they hold only its ID and byte counts).
- **Export:** CSV or JSON, streamed, by date range and optionally one account. Run `DataSynx.Workers export-usage --from YYYY-MM-DD --to YYYY-MM-DD [--format csv|json] [--account <id>] [--out <file>]` now; the admin API joins in F-3.10.
- **For users:** `QuotaService.GetUsage` returns the tier, quota, basis, usage both ways, file-size limit, retention and this month's transfer.

**Admins and the admin API (F-3.10, D-45):** `datasynx.admin.v1.AdminService`.
- **Separate principals:** admins (`admins`) have no account and no keys; they can never see content, names or key material (D-20).
- **Setup:** an admin is created with a one-time setup token (24 h, stored hashed), by an owner through the API or, for the first owner, with `DataSynx.Workers create-admin` on the server ([runbook](../runbooks/admin-accounts.md)). With it the new admin chooses a password (≥ 12 characters; Argon2id on the server, 128 MiB by default) and enrols TOTP; confirming a code retires the token and signs them in.
- **Sign-in:** password **and** TOTP every time (mandatory). Codes are replay-protected. A wrong address, password or code all fail identically, run the KDF either way, and count towards a per-address lockout. Sign-in and setup are rate-limited per IP.
- **Sessions:** opaque `dsx_adm_…` tokens, stored hashed, checked against the database on every call. They end after 30 minutes idle or 12 hours absolute, and at once when the admin is disabled or reset. Admin and end-user tokens are never accepted by each other's APIs.
- **Network restriction:** `Admin:AllowedNetworks` (CIDR list, e.g. a VPN) limits sign-in, setup and every admin call.
- **Roles:**
  - **support** finds users and reads account details and usage;
  - **operator** also suspends and unsuspends (ending the user's sessions at once and showing in their security log), sets quota overrides and tiers, manages tiers, flips feature flags, exports usage (streamed CSV or JSON), and manages stores and storage profiles (F-2.7, [runbook](../runbooks/stores-and-profiles.md));
  - **owner** also creates, re-roles, disables and resets admins. No change may leave zero active owners.
- **Feature flags** (`feature_flags`): a stored value overrides the configured default. `registration.open` (open sign-up, D-19) is the first.
- **Admin audit trail** (`admin_audit`): every admin call, with target (`account:…`, `tier:…`, `admin:…`, `flag:…`, `store:…`, `profile:…`), outcome (ok, denied, failed), details (e.g. a suspension reason or a search query) and network prefix. Calls refused for lack of role are recorded as `denied.<method>`. Owners page through it with `ListAdminAudit`.
- **Stores and profiles (F-2.7, D-46):** `ListStores`, `AddStore`, `UpdateStore`, `ProbeStore`, `SetStoreDisabled`, `ListStorageProfiles`, `UpsertStorageProfile`, `DeleteStorageProfile`, `SetTierStorageProfile`, `SetUserStorageProfile`. Credentials go in, never come out (only their key names are listed). Targets are `store:…` and `profile:…`; an add or update records the provider, the plain settings, which credential keys were set, and the probe's first error.
- **Moved:** link takedown to F-6.7. The admin console UI is F-7.3.

## 4. Deployment (cloud-agnostic, D-29)

The control plane runs **anywhere containers and PostgreSQL run**: any public cloud or on-premise. Sized and load-tested for 10k accounts, 1M files per account and 100 TB total (D-25).

| Concern | Portable choice | Optional cloud-native swap-ins |
|---|---|---|
| Compute | OCI images for `Api`, `Workers`, `Web` | AKS / EKS / GKE / Container Apps / ECS / Cloud Run |
| Packaging | **Helm chart** (any Kubernetes incl. on-prem k3s/RKE) and **docker compose** (single host) | — |
| Database | PostgreSQL 16+ (self-hosted or managed) | Azure Flexible Server, RDS, Cloud SQL |
| Notifications fan-out | Postgres LISTEN/NOTIFY | — |
| Secrets & master key | `IServerKeyProvider`: file / env / K8s secret, or Vault / OpenBao Transit | AWS KMS, Azure Key Vault, GCP KMS (`DataSynx.Secrets.Adapters.*`) |
| Email | SMTP | any SMTP relay (SES, ACS, SendGrid, Postfix…) |
| TLS / ingress | Any reverse proxy or ingress with HTTP/2 (nginx, Traefik, Caddy, cloud LB) | — |
| Telemetry | OTLP | any OTLP backend |
| Object storage | Configured by admins at runtime (S3 / S3-compatible, Azure Blob, GCS, file system) | — |

- **Server secrets (F-2.6):** store credentials, the auth pepper and token-signing keys are envelope-encrypted by `DataSynx.Secrets.ServerSecretProtector`, a server-only project that clients can't reference (architecture tests).
  - Each secret gets a fresh 256-bit data key and is sealed with AES-256-GCM, with AAD = purpose (e.g. `store-credentials:<storeId>`).
  - The data key is wrapped by the `IServerKeyProvider` master key, with the purpose as context, so neither part can be moved to another row.
  - Rotation re-wraps data keys only, in the Workers' maintenance pass (`SecretRewrapper`): every envelope column, and the headers of disaster-recovery exports (migration 0027 records which key each export is on). A test checks the step's column list against the schema.
  - The default provider is a local keyring (file, Kubernetes secret or environment). Vault / OpenBao Transit is built in; AWS KMS, Azure Key Vault and Cloud KMS are optional adapter assemblies the hosts register (G3.6, D-70). A `Previous` provider keeps old envelopes opening during a move.
  - Operations: [runbooks/server-master-keys.md](../runbooks/server-master-keys.md).
- Dev: `make up` (docker compose) with Postgres, SeaweedFS (S3), Azurite, fake-gcs-server and Mailpit. One command brings up a working stack, and `make smoke` proves it.
- Reference Terraform for one managed Kubernetes + Postgres per major cloud. These are examples, not requirements.
- **Proof of portability (F-9.1):** the full E2E suite runs green on two different clouds and on an on-prem k3s install.
- Zero-downtime deploys: rolling, with DB migrations backward-compatible for one release (expand → migrate → contract).

## 5. Observability
- OpenTelemetry traces, metrics and structured logs from API, workers and (opt-in) agents.
- **Log hygiene enforced by tests:** no tokens, keys, emails in non-audit logs, and nothing that could be a filename (names are ciphertext anyway, and are never logged).
- SLOs: API availability 99.9%, commit p95 < 150 ms, notification fan-out p95 < 500 ms, small-edit end-to-end p95 < 5 s (measured by a synthetic canary client).
- Dashboards and alerts for error rate, latency, GC backlog, scrub failures, quota anomalies and public-link abuse. A reference Prometheus/Grafana/Loki/Tempo bundle ships with the Helm chart, and any OTLP backend works.

## 6. Background workers
| Worker | Purpose |
|---|---|
| Retention (F-4.6) | Expire versions past retention and purge old trash, decrementing refcounts |
| GC (F-4.7) | Collect unreferenced chunks, retire empty packs, delete the objects of retired packs after the 7-day grace period, collect unneeded manifest pages |
| Account deletion (F-3.9, D-69) | Day 6: the reminder email. Day 7: end the account's shares as a revoke does, queue every object it stores for deletion and delete its rows (one transaction); send the recipients' mounts to their trash; then check nothing is left (rows, the deletion queue, every store's `packs/`, `manifests/` and `exports/` prefixes for the account) before the last email. Needs `App:PublicBaseUrl` for the emails. |
| Compaction (F-4.7) | Rewrite packs < 50% live into new packs, byte for byte |
| Scrub | Sample and verify pack existence, size and checksum; alert on any mismatch |
| Store migration | Admin-triggered copy of an account's packs to another store, then location switch |
| Usage metering | Daily `usage_daily` snapshot per account (logical/physical bytes, transfer and link bytes), kept 24 months (D-31) |
| Re-encrypt (optional) | Owner-requested background re-upload after a revocation (runs on the owner's agent, not the server) |
| Upload janitor (F-4.7) | Remove packs planned but never confirmed (session closed, or after 24 h), expired and old sessions, idempotency keys after 7 days |
| Quota | Recalculate usage nightly; reconcile against incremental counters |
