# The M1 run: two machines, one staging server, real cloud storage

M1 ("engine proven headless", PLAN) is reached when two agents on two machines keep real folders in sync through a deployed server and a real cloud store. F-5.13 is ticked when this run passes. There's no packaged server yet (Phase 9), so this runbook deploys it from source.

**Automated version (D-52):** `.github/workflows/m1.yml` (run it by hand from the Actions tab) does all of this on one Windows runner against the nightly S3 bucket. `scripts/m1/m1-ci.sh` carries out every check in §5. The steps below are for a two-machine run against a real staging server.

**Who does what:** Jon deploys and runs it. Claude doesn't touch cloud accounts or credentials (CLAUDE.md). Jon sends back the outputs listed in [§6](#6-what-to-send-back), and Claude checks them.

## 1. What you need

- **A server** (Linux VM) reachable from both machines on HTTPS, with a DNS name and a TLS certificate. The .NET 10 SDK is needed to build. PostgreSQL 18 can run on it or be managed.
- **A cloud store:** an S3 bucket, an Azure Blob container or a GCS bucket, with credentials (or a role) that can write, read, list and delete, and that can create presigned URLs. The [real-cloud runbook](real-cloud-nightly.md) has least-privilege policies for each provider.
- **An SMTP account** for the verification email. Without one, see the fallback in §3.
- **Two client machines**, macOS, Linux (with a desktop keyring: GNOME Keyring or KWallet) or Windows, each with the .NET 10 SDK. The agent keeps device secrets only in the OS keychain (G1.6, D-53).

## 2. Deploy the server

On the server, from a checkout of `main`:

```sh
dotnet publish src/DataSynx.Api -c Release -o /opt/datasynx/api
dotnet publish src/DataSynx.Workers -c Release -o /opt/datasynx/workers
scripts/new-master-keyring.sh > /etc/datasynx/keyring.json && chmod 0400 /etc/datasynx/keyring.json
```

Give the API and the Workers the same settings, as environment variables (or `appsettings.Production.json`). The keyring is described in [server-master-keys.md](server-master-keys.md).

```sh
Database__ConnectionString='Host=…;Database=datasynx;Username=datasynx;Password=…'
Database__MigrateOnStartup=true                 # the API migrates on its first start
ServerKeys__KeyringFile=/etc/datasynx/keyring.json
App__PublicBaseUrl=https://staging.example.com   # used in email links
Registration__Open=true
Email__Smtp__Host=smtp.example.com
Email__Smtp__Port=587
Email__Smtp__Username=…
Email__Smtp__Password=…
Email__Smtp__From='DataSynx <no-reply@example.com>'
```

Start the API with HTTPS on 443. Kestrel serves HTTP/1.1 and HTTP/2 there, and gRPC needs HTTP/2. A reverse proxy works too if it forwards HTTP/2 end to end.

```sh
Kestrel__Endpoints__Https__Url=https://0.0.0.0:443 \
Kestrel__Endpoints__Https__Certificate__Path=/etc/datasynx/tls/fullchain.pem \
Kestrel__Endpoints__Https__Certificate__KeyPath=/etc/datasynx/tls/privkey.pem \
  /opt/datasynx/api/DataSynx.Api
```

Then start the Workers (`/opt/datasynx/workers/DataSynx.Workers`). They send the email and run garbage collection, retention and metering.

## 3. Add the store and make it the default

Put the store's settings and credentials in two files, readable only by you, outside the repository. Their keys are in the table in [storage §2.4](../architecture/storage-and-multicloud.md). The credentials file can be left out for an S3 store using the host's role.

```sh
cd /opt/datasynx/workers   # with the same environment as the Workers
./DataSynx.Workers add-store --id m1-store --provider s3 --name "M1 store" --settings ~/m1-settings.json --credentials ~/m1-credentials.json
./DataSynx.Workers set-default-profile --id main --store m1-store
shred -u ~/m1-credentials.json   # the server keeps them encrypted under the master key
```

`add-store` probes the store first: it writes, reads, lists, makes tickets and deletes. It saves the store only if every step passes, and prints each step.

## 4. Create the account (once)

On the first machine, from a checkout of `main`:

```sh
dotnet publish src/DataSynx.Agent -c Release -o ~/datasynx-agent
~/datasynx-agent/DataSynx.Agent signup --server https://staging.example.com --email you@example.com
```

Write down the 24-word recovery key it prints. Then confirm the email with the link, or with `verify-email --server … --token <the part after #>`. Uploads stay blocked until the email is confirmed.

**Fallback without SMTP (staging only):** on the server, run `psql … -c "UPDATE accounts SET email_verified_at = now() WHERE email_normalized = 'you@example.com'"`.

## 5. Run it

On **each** machine:

```sh
~/datasynx-agent/DataSynx.Agent signin --server https://staging.example.com --email you@example.com --name "Machine A"
mkdir -p ~/DataSynx-M1
~/datasynx-agent/DataSynx.Agent run --folder ~/DataSynx-M1          # leave it running; Ctrl+C stops it
~/datasynx-agent/DataSynx.Agent status                               # from another terminal: up to date, pending, conflicts
```

Then work through these checks. "Arrives" means the change appears on the other machine within a few seconds.

| # | On A | Expect on B |
|---|------|-------------|
| 1 | Create `Docs/notes.txt` and a 1 GB file of random data (macOS: `head -c 1073741824 /dev/urandom > big.bin`; Windows PowerShell: `$b = [byte[]]::new(1GB); [Random]::new().NextBytes($b); [IO.File]::WriteAllBytes("$PWD\big.bin", $b)`) | Both arrive. The big file's SHA-256 matches on both machines (`shasum -a 256` / `certutil -hashfile big.bin SHA256`). |
| 2 | Rename `Docs` to `Papers`, move `notes.txt` to the top level, delete `big.bin` | The same on B. `big.bin` is in B's `.dsx-trash`, not gone. |
| 3 | With B's agent stopped, edit `notes.txt` on both machines; then start B | Both versions survive. One becomes `notes (Machine B conflicted copy …).txt`, and `status` shows the conflict. |
| 4 | Disconnect A from the network, edit a file and add one, then reconnect | `status` says offline while disconnected; both changes arrive after reconnecting. |
| 5 | Delete more than a quarter of the files on A | A's agent asks for confirmation (`status`: waiting for confirmation). Nothing is deleted on B. |
| 6 | Kill A's agent mid-transfer (`kill -9` / Task Manager) while copying in a large folder, then start it again | It resumes and both folders end up the same. |

Finally, list both folders with hashes and compare them (macOS: `find ~/DataSynx-M1 -type f -not -path '*/.dsx-trash/*' -exec shasum -a 256 {} + | sort -k2`).

## 6. What to send back

- Pass or fail for each check in §5, with anything surprising.
- Both machines' final hash listings (§5, last step).
- The `run` output from each machine (it logs operations and failures, never keys or tokens).
- `add-store`'s probe output (no credentials appear in it).

Don't send the keyring, store credentials, the recovery key, or anything from the agent's data folder (`~/Library/Application Support/DataSynx`, `%LOCALAPPDATA%\DataSynx`).

## 7. Afterwards

Sign the machines out (`signout`). Keep the server if staging stays up. Otherwise delete the bucket's contents and the database. The store credentials are revoked with the cloud provider.
