# Disaster recovery: namespace exports

DataSynx keeps two independent ways back from losing the database:

1. **PostgreSQL backups with point-in-time recovery.** This is the primary path; restore the whole database (operator-managed).
2. **Encrypted per-account exports (F-4.10).** These are the second line, for when the database and its backups are both gone or unusable. Combined with the packs and manifests already in object storage, an account's export brings back its files, history, trash, devices and keys.

## What the Workers write

Each maintenance pass exports up to 20 accounts (`Maintenance:ExportBatchSize`, 0 turns exports off). An account is exported when its namespace changed since its last export and that export is at least `Maintenance:ExportInterval` old (a day). Exports go to `Maintenance:ExportStoreId`. **Set this to a store separate from the data stores**: another bucket, ideally another provider or region, with its own credentials and object versioning or retention lock. Without it, each account's export goes to its own write store.

- **Keys:** `exports/<account id without dashes>/<yyyyMMdd-HHmmss>-<journal position>.dsxe`, so listing an account's prefix and taking the last key finds its newest export. After the server's master key is rotated or moved to another provider (F-2.10), the Workers rewrite each export's header under the new key as `…-<journal position>-rw<unix ms>.dsxe` and delete the original; the order is unchanged.
- **Retention:** the newest `Maintenance:ExportsKept` (7) per account are kept; older ones are deleted through the deletion queue.
- **Tracking:** the `namespace_exports` table records each export, for monitoring. The store listing doesn't need it.
- **Failures:** a failed export is logged (event 4207) and retried at the next pass.

### What's in an export

The account row (with its key wraps and identity keys), identity key history, devices, two-factor settings, namespace head, usage counters, every node (including trash and tombstones), every version, the journal, version chunk sets, chunks, packs, pack locations and manifest-page records. The rows are read from one consistent snapshot. Short-lived state is left out: sessions, challenges, upload sessions, idempotency keys and rate limits. After a restore, devices sign in again.

### How it's protected

Names, file keys and manifests are already client-encrypted, so the server never had them. On top of that, the export is gzip-compressed JSON encrypted with AES-256-GCM, in frames of 1 MiB, under a random key per export. That key is wrapped by the **server master keyring** (purpose `namespace-export:<account>`). An export is useless without the keyring, so **back up the keyring separately** ([server-master-keys.md](server-master-keys.md)). Every frame is bound to its account, its position and whether it is the last one, so reordered, swapped, cut-off or altered files are refused.

## Restoring an account

What you need:
- A database at the **same schema version** the export was written at, with the admin configuration the account refers to: its tier, storage profile and stores. Use the database restored from backup, or a fresh one migrated to that version with the configuration recreated.
- The **same keyring**.
- The account must **not** already exist in that database.

Then run, with the Workers' normal configuration (database, `ServerKeys`, stores):

```sh
# From a file you downloaded:
DataSynx.Workers restore-namespace --file ./20261122-031500-4711.dsxe
# Or straight from the export store:
DataSynx.Workers restore-namespace --store dr-exports --key exports/<account>/20261122-031500-4711.dsxe
```

The restore is all or nothing. It prints the account, its journal position and the row count. Then migrate the database forward if it's behind the current release, and start the services. The account's files come back as of its export: anything committed after it is lost, and its packs and manifests must still be in their stores. Devices see the namespace at that journal position and sync from there.

The restore stops with an error, changing nothing, when:
- the export is corrupt or altered, or was cut off;
- the keyring is wrong;
- the database is at another schema version;
- the account already exists.

## Drill

F-9.6 runs this end to end on a schedule. Until then, run it by hand once per release:
1. Export a test account.
2. Restore it into a scratch database.
3. Check that it signs in and syncs.
