# Stores and storage profiles

A **store** is a bucket or container (AWS S3 or an S3-compatible service, Azure Blob, Google Cloud Storage, or a local directory for development and self-hosting) where DataSynx keeps encrypted data. A **storage profile** says which store new data is written to. Operators and owners manage both through the admin API (`datasynx.admin.v1.AdminService`); the admin console (F-7.3) will wrap these calls. Design: [storage and multi-cloud §2.4](../architecture/storage-and-multicloud.md), D-27, D-46.

Stores only ever hold ciphertext. Still, their credentials are powerful: they are encrypted under the server master key ([server-master-keys.md](server-master-keys.md)), never returned by any call, and never written to logs or the audit trail.

## Add a store

Call `AddStore` with an ID (lower-case letters, digits and `-`, starting with a letter; it can never change), a provider, a display name, the settings JSON and the credentials JSON. The keys for each provider are in the table in [§2.4](../architecture/storage-and-multicloud.md). Examples:

```json
// AWS S3 with the host's role (no credentials):
{ "bucket": "acme-datasynx-eu", "region": "eu-north-1" }

// SeaweedFS / Ceph / another S3-compatible service:
{ "bucket": "datasynx", "service_url": "https://s3.internal.example.com" }
// credentials: { "access_key_id": "…", "secret_access_key": "…" }

// Azure Blob:
{ "service_url": "https://acmestore.blob.core.windows.net", "account_name": "acmestore", "container": "datasynx" }
// credentials: { "account_key": "…" }

// Google Cloud Storage:
{ "bucket": "acme-datasynx" }
// credentials: { "service_account_json": "{…the whole key file as a string…}" }
```

Before anything is saved, the server **probes** the store: it writes a small object under `datasynx-probe/`, reads it back, lists it, creates upload and download tickets, and deletes it. The reply's `saved` is false if any step failed, and `probe.steps` says which step and why. Fix the cause (bucket name, permissions, network, clock) and try again. Give the bucket a lifecycle rule that deletes `datasynx-probe/` objects after a day, in case a probe is interrupted before it cleans up.

For S3-compatible services, leave out `use_sha256_checksum`: the probe finds out whether the service supports SHA-256 upload checksums and records the answer.

**Before the admin console exists**, the same can be done on the server with the Workers binary and the server's configuration: `DataSynx.Workers add-store --id … --provider s3|azure|gcs|filesystem --name "…" --settings settings.json [--credentials credentials.json]`. It probes and saves the store the same way, prints each probe step, and records the change in the admin audit trail. `DataSynx.Workers set-default-profile --id main --store <store id>` makes a default profile. Settings and credentials come from files so secrets stay out of shell history.

## Point users at it

1. `UpsertStorageProfile` with `is_default: true` makes a profile the default for everyone. There is always at most one default; to change it, make another profile the default.
2. `SetTierStorageProfile` sends a whole tier's accounts to another profile.
3. `SetUserStorageProfile` sends one account to another profile, e.g. for data residency.

An account's own profile beats its tier's, which beats the default. `GetUser` shows which profile applies to an account, why (`account`, `tier` or `default`) and its write store. Changing a profile only affects **new** data; existing data stays where it is and stays readable.

## Change, check or retire a store

- `UpdateStore` changes the display name, the settings (all of them, replaced together) or the credentials. A rename needs no probe; any other change is probed first and saved only if it passes. Leaving the credentials out keeps the current ones, so rotating keys is one call with the new credentials.
- `ProbeStore` runs the probe against the saved definition and records the result (`last_probe_ok` in `ListStores`).
- `SetStoreDisabled` stops new writes; data already there stays readable. A store a profile still writes to can't be disabled: point the profile elsewhere first. Stores are never deleted; data may still live there.

Every instance of the API and workers picks a change up within seconds (and within a minute even if a notification is missed). No restart is needed.

## If a store shows a `load_error`

`ListStores` reports a store whose definition can't be read, typically because its credentials can't be decrypted (the master key that encrypted them was removed from the keyring too early). The other stores are unaffected. Repair it with `UpdateStore` and fresh credentials: they replace the old ones without reading them. Then check the master-key rotation steps in [server-master-keys.md](server-master-keys.md).

## If the scrub reports a damaged pack

The Workers' scrub (F-4.9) checks every stored pack copy in turn. A problem shows up three ways:
- an error log, event 4205, naming the store, the account and the pack;
- the `datasynx.scrub.problems` metric, tagged with the problem and the store (alert on any increase);
- an open row in `scrub_findings`. To list them: `SELECT * FROM scrub_findings WHERE resolved_at IS NULL ORDER BY found_at`.

The problem is one of:

| Problem | Meaning |
|---|---|
| 1 `Missing` | The object isn't in the store. |
| 2 `WrongSize` | The object is a different size from the pack. |
| 3 `WrongIndex` | The object doesn't end with the pack's index. |
| 4 `ChecksumMismatch` | The object's content doesn't match the pack's SHA-256/MD5. |

To repair one:
1. Check the store itself first: provider incidents, lifecycle rules that delete or tier objects, a bucket restored from an older state.
2. Restore the object to the same key (`packs/<account>/<pack>`, from `pack_locations`) from the provider's versioning or replication, or from a backup.
3. The next scrub of that copy marks it verified and resolves the finding. To get there sooner, set `scrub_attempted_at = NULL` on its `pack_locations` row.

If the pack can't be recovered, the files whose versions reference its chunks are damaged. Clients detect this when they download (every chunk is authenticated). Owners can restore those files from another device or an earlier version. Never delete the finding or the pack rows by hand.

A store that can't be reached is logged as event 4206 and retried; it isn't reported as damage.

## Audit

Every call is in the admin audit trail with target `store:<id>`, `profile:<id>`, `tier:<id>` or `account:<id>`. Adding or updating a store records the provider, the plain settings, which credential keys were given (never their values) and the probe's first error.
