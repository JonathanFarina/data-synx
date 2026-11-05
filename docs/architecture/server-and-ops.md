# Server, Accounts & Operations

## 1. API surface (`DataSynx.Protocol` v1, gRPC)

| Service | RPCs |
|---|---|
| `AccountService` | `PreLogin(email) → kdfParams, salt` (returns stable fake params for unknown emails to prevent enumeration) · `Register` · `VerifyEmail` · `Login(email, authKey, deviceInfo) → mfaChallenge \| session` · `CompleteMfa` · `Refresh` · `Logout` · `ChangePassword(newVerifier, newWrappedAmk)` · `RecoverWithRecoveryKey` · `GetAccount` · `DeleteAccount` |
| `DeviceService` | `ListDevices` · `RenameDevice` · `RevokeDevice` · `RequestDeviceApproval` / `ApproveDevice` (AMK wrapped to the new device's X25519 key) |
| `MfaService` | `BeginTotpEnrollment` · `ConfirmTotp` · `DisableTotp` · `RegenerateBackupCodes` |
| `NamespaceService` | `GetSnapshot(cursor?) → paged` · `ListChanges(cursor, limit) → changes + newCursor (+ inline download tickets for small files)` · `WatchChanges(cursor) → stream of "changed" signals` · `Commit(ops[]) → results` · `GetVersions(nodeId)` · `RestoreVersion` · `ListTrash` · `Restore` · `PurgeFromTrash` |
| `TransferService` | `PrepareUpload(chunkIds[], packPlan) → missing chunkIds + pack upload tickets` · `ConfirmPack(packId, footerSummary, checksum)` · `GetDownloadTickets(chunkIds[] \| packRanges[])` · `GetManifestPage` |
| `QuotaService` | `GetUsage` |

REST/JSON is exposed only for health checks, email-verification links and the server-proxied file-system blob endpoint.

**Auth tokens:** access token = short-lived (15 min) signed JWT (ES256) scoped to account + device. Refresh token = opaque 256-bit random, **stored hashed**, rotated on every use, with reuse detection that revokes the session family. Tokens are bound to the device ID.

## 2. Database schema (PostgreSQL, sketch)

```
accounts(id, email_ci UNIQUE, email_verified_at, kdf_params jsonb, kdf_salt,
         auth_verifier, wrapped_amk_pw, wrapped_amk_recovery, key_epoch,
         storage_profile_id, tier, quota_bytes, created_at, deleted_at)
devices(id, account_id, name, platform, x25519_pub, ed25519_pub, created_at, last_seen_at, revoked_at)
sessions(id, account_id, device_id, refresh_hash, family_id, expires_at, revoked_at)
mfa_totp(account_id, secret_enc, confirmed_at) ; mfa_backup_codes(account_id, code_hash, used_at)

nodes(account_id, node_id, parent_id, kind, enc_name, name_index, current_version_id,
      deleted_at, PRIMARY KEY(account_id, node_id),
      UNIQUE(account_id, parent_id, name_index) WHERE deleted_at IS NULL)
versions(account_id, version_id, node_id, base_version_id, manifest_inline bytea NULL,
         manifest_blob_ref NULL, size_bytes, enc_mtime, version_mac, device_id, created_at, expires_at)
version_chunks(account_id, version_id, chunk_id)          -- refcount source
journal(account_id, seq bigint, op, node_id, version_id, device_id, created_at,
        PRIMARY KEY(account_id, seq))                    -- seq allocated per account in-txn

chunks(account_id, chunk_id, pack_id, offset, length, refcount, pinned_until,
       PRIMARY KEY(account_id, chunk_id))
packs(pack_id, account_id, size_bytes, live_bytes, state, created_at)
pack_locations(pack_id, store_id, object_key, state, verified_at)
storage_profiles(id, primary_store_id, replica_store_ids[])
audit_log(id, account_id, device_id, event, ip, at)
```

Partitioning: `journal`, `version_chunks` and `chunks` are hash-partitioned by `account_id` once volume warrants it. Migrations use EF Core migrations (schema) and Npgsql/Dapper on hot paths.

**Disaster recovery note:** encrypted manifests and packs live in object storage. On top of that, a nightly job writes an **encrypted-at-rest export of each account's namespace metadata** (already opaque to us) to the blob store. Combined with Postgres PITR backups, this means losing the database is never the same as losing the data.

## 3. Abuse & safety controls
Rate limits per IP and per account (login, PreLogin, register). Exponential lockout on failed logins. Email verification required before upload. Quota enforced at `PrepareUpload` and `Commit`. Audit log of security events (login, new device, MFA change, password change, recovery, device revoke), surfaced to the user in the app. Account deletion takes effect after a 7-day cancellation window.

## 4. Deployment

**Decided (D-23, D-25):** containers everywhere, cloud-portable. The home cloud is **Azure UK South**. Sized and load-tested for 10k accounts, 1M files per account and 100 TB total.
- `DataSynx.Api` and `DataSynx.Workers` as OCI images.
- Dev: `docker compose` with Postgres, MinIO, Azurite, fake-gcs-server and Mailpit (SMTP sink). One command brings up a working stack.
- Prod: **Terraform** for Azure: Azure Database for PostgreSQL Flexible Server, Azure Container Apps (API + workers), Azure Front Door or Application Gateway with HTTP/2 and TLS, Key Vault for secrets, Azure Communication Services for email. The modules stay cloud-portable, so AWS (ECS Fargate + RDS) or GCP (Cloud Run + Cloud SQL) remain possible later. Buckets are provisioned in each cloud used for storage.
- Zero-downtime deploys: rolling, with DB migrations backward-compatible for one release (expand → migrate → contract).

## 5. Observability
- OpenTelemetry traces, metrics and structured logs from API, workers and (opt-in) agents.
- **Log hygiene enforced by tests:** no tokens, keys, emails in non-audit logs, and nothing that could be a filename (names are ciphertext anyway, and are never logged).
- SLOs: API availability 99.9%, commit p95 < 150 ms, notification fan-out p95 < 500 ms, small-edit end-to-end p95 < 5 s (measured by a synthetic canary client).
- Dashboards and alerts for error rate, latency, GC backlog, replication lag, scrub failures and quota anomalies.

## 6. Background workers
| Worker | Purpose |
|---|---|
| GC | Expire versions past retention, decrement refcounts, mark dead chunks |
| Compaction | Rewrite packs < 50% live; delete old packs after the 7-day grace period |
| Replication | Copy new packs to replica stores; record lag |
| Scrub | Sample and verify pack existence, size and checksum in every location; repair from a replica |
| Upload janitor | Remove packs uploaded but never confirmed (after 24 h) |
| Quota | Recalculate usage nightly; reconcile against incremental counters |
