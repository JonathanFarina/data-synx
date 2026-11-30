# Disaster recovery (F-4.10, F-9.6, D-74)

DataSynx has two independent ways back from losing the database:

1. **Database backups** (primary): restore the whole database to a recent point. Devices that changed files after that
   point send them again by themselves.
2. **Encrypted per-account exports** (second line): for when the database *and* its backups are gone. Each export holds
   an account's namespace, devices and keys, plus the server's own secrets, sealed under the master key. With the packs
   and manifests already in object storage, it brings the account back.

Either way you need the **master keyring** (or the key service it lives in). Without it, neither backups nor exports can
be opened. Back it up separately ([server-master-keys.md](server-master-keys.md)).

What's never at risk: file contents, names and keys are encrypted on the devices, so the server and its backups hold only
ciphertext, and every device keeps its own copy of the files it syncs.

## 1. Backups

### The compose install

```sh
cd deploy/compose
./backup.sh                       # → backups/<UTC time>/; copy it somewhere off the server
```

It writes the database dump, then (with the bundled store) a copy of the store's data, then `.env`, `secrets.env` and
`storage/`, with a `SHA256SUMS`. The order matters: a store copy made after the dump holds every object the dump refers
to, because objects are deleted only after `Maintenance:PackGracePeriod` (7 days). So **finish each backup within 7
days of starting it** (in practice, minutes). The bundled store is paused for its copy; the apps retry meanwhile.

Run it daily (cron or a systemd timer) and keep several. The folder holds `secrets.env`, so store it as a secret.

### Kubernetes and managed databases

Use the database's own backups with point-in-time recovery: a managed service (RDS, Azure Database for PostgreSQL,
Cloud SQL) or an operator such as CloudNativePG with WAL archiving. Back up the master keyring Secret (or rely on your
key service's own durability), and turn on versioning or a retention lock on the buckets.

## 2. Restoring the database from a backup

### The compose install

```sh
cd deploy/compose
./restore.sh backups/20261130-031500              # the database; the API and Workers are stopped meanwhile
./restore.sh backups/20261130-031500 --with-storage   # only if the bundled store itself was lost too
```

`restore.sh` checks the backup's `SHA256SUMS`, and refuses if this install's master keyring differs from the backup's
(restore `secrets.env` from the backup first). Don't restore the store when only the database was lost: an older copy
would discard files uploaded since.

### What devices do afterwards (and why nothing is lost)

A restored database is behind the devices: they've synced changes it no longer has. Every change-feed cursor names the
journal entry it stands at (D-74), so when a device reconnects, the server says its history was **rewound**. The device
then:

- logs `The server was restored from a backup and is behind this device` (event 5013);
- forgets what it believed the server held, for everything the restored server doesn't confirm;
- sends its newer files again; where the server now has an older version of a file the device changed, it keeps the
  device's version as a **conflicted copy** beside the server's (G2.1: never a silent revert);
- a file deleted after the backup comes back from the server (delete it again if it's unwanted).

Other devices then receive what the first ones sent. A device that was offline throughout does the same when it returns.

## 3. Recovering from exports (the database and its backups are gone)

What the Workers write: each maintenance pass exports up to 20 accounts (`Maintenance:ExportBatchSize`; 0 turns exports
off) whose namespace changed since their last export and whose last export is at least `Maintenance:ExportInterval` (a
day) old, to `Maintenance:ExportStoreId`. **Set that to a store separate from the data stores**: another bucket, ideally
another provider or region, with its own credentials and versioning or a retention lock. Without it, each account's
exports go to its own write store. Keys: `exports/<account>/<yyyyMMdd-HHmmss>-<journal position>.dsxe`; the newest
`Maintenance:ExportsKept` (7) per account are kept.

To recover:

1. **An empty database** at the release's schema, and the same master keyring. With compose:
   ```sh
   docker compose stop api workers
   docker compose exec -T postgres psql -U datasynx -d postgres -c "DROP DATABASE IF EXISTS datasynx WITH (FORCE)" -c "CREATE DATABASE datasynx OWNER datasynx"
   docker compose start workers        # migrates the empty database; keep the API stopped until step 4
   ```
2. **The stores again**, with the same IDs as before (`add-store`, `set-default-profile`), at least the one holding the
   exports. Tiers and other admin settings are recreated by hand; admin accounts with `create-admin`.
3. **Every account**:
   ```sh
   docker compose run --rm workers restore-namespace --store <export store> --all
   ```
   It takes each account's newest export, restores it with the server's secrets (the password pepper and signing keys,
   without which nobody could sign in), and skips accounts already there, so it's safe to run again. One account:
   `--key exports/<account>/<file>.dsxe`, or `--file ./x.dsxe` for a downloaded export.
4. **Restart the Workers and start the API** (`docker compose restart workers && docker compose start api`), so both
   read the restored secrets.
5. **Devices sign in again** (sessions aren't exported). They keep their files and sync from the export's position, as
   after a backup restore (§2). Anything committed after the export reaches the server again from the devices.

A restore stops with an error and changes nothing when the export is corrupt, altered or cut off, the keyring is wrong,
the database is at another schema version, the account already exists (skipped with `--all`), or the database already
holds accounts that depend on different server secrets. An export made before a master-key move needs the old key
configured as `ServerKeys:Previous`.

## 4. Measured, and rehearsed

`deploy/test/compose-dr.sh` runs both drills on a real compose install with real devices (CI's deployment job runs it
too):

| Drill | What it proves | Measured (Session 52, one machine) |
|---|---|---|
| 1. Database restored from a backup | Changes made after the backup are kept on every device and sent again; a new device then gets every file | Restore to API answering: **13 s** for a small database; data loss: **none** (devices resend) |
| 2. Database and backups lost | Every account restored from its export with the server's secrets; devices sign in again; new devices get every file | Recovery: **8 s** for two accounts |

Restore time grows with the database's size: measure yours with a drill on a copy. For the server's own state the
recovery point is the backup's time (or the export's); for files it's effectively zero, because the devices hold them.

**Rehearse** before each release and at least every three months: run `deploy/test/compose-dr.sh`, and once a year
restore your real backups into a scratch install and sign in.
