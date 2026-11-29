# DataSynx

**End-to-end encrypted file sync that you host yourself, on the cloud storage you choose.**

DataSynx keeps a folder in sync across your computers, like Dropbox, but your files are encrypted on your device
before anything leaves it. The server and the storage behind it only ever hold encrypted data. Nobody but you, and the
people you share with, can read your files or even their names: not the person running the server, and not the cloud
provider.

- **Zero-knowledge encryption:** files, file names and folder names are encrypted on your device. Keys never leave your
  devices.
- **Sharing:** share files and folders with other users as viewers or editors, or make a public link that opens in any
  browser. Links are end-to-end encrypted too: the key is in the part of the link the browser never sends.
- **Your storage:** AWS S3 or any S3-compatible store (SeaweedFS, Ceph, MinIO…), Azure Blob Storage or Google Cloud
  Storage. Admins add and switch stores at runtime.
- **Runs anywhere:** the server is plain .NET and PostgreSQL, on any cloud or on your own hardware.
- **Large files and fast sync:** files are streamed in chunks with no size limit; transfers resume; small edits sync
  in seconds; identical chunks are stored once.
- **Desktop apps:** a native macOS app (Finder badges, Share menu, automatic updates) and a Linux app. Windows is
  planned.
- **Accounts and admin:** sign-up with email confirmation, two-step verification, device approval, a 24-word recovery
  key, and an admin console that can manage users but can never see their files.

> **Status:** pre-1.0. The sync engine, sharing, public links, accounts, the admin console and the macOS app are built
> and tested. Production deployment packages (Helm chart, docker compose) and the Windows app are still to come. See
> [docs/PLAN.md](docs/PLAN.md) for exactly what's done.

## How it works

```mermaid
flowchart LR
  A["Your computer<br/>DataSynx app"] -- "encrypted chunks" --> S[("Your cloud storage<br/>S3 / Azure / GCS")]
  A -- "encrypted metadata,<br/>sign-in, sharing" --> API["DataSynx server<br/>(API + Workers + PostgreSQL)"]
  API -- "short-lived upload and<br/>download permissions" --> A
  B["Another computer"] <-- "encrypted chunks" --> S
  B <--> API
```

1. The app splits each file into chunks, compresses them and encrypts them with keys only your devices hold.
2. The server checks who you are and gives the app short-lived permission to upload or download one object. It never
   sees your files or your keys.
3. The app sends the encrypted chunks straight to your storage, and your other devices fetch and decrypt them.

The full design is in [docs/architecture](docs/architecture/overview.md); the encryption is described in
[encryption.md](docs/architecture/encryption.md).

## Get the apps

Download from the [latest release](https://github.com/JonathanFarina/data-synx/releases/latest):

| Platform | File | Notes |
|---|---|---|
| macOS 15 or later, Apple Silicon | `DataSynx-<version>-macos-arm64.dmg` | Signed and notarised; updates itself |
| macOS 15 or later, Intel | `DataSynx-<version>-macos-x64.dmg` | Signed and notarised; updates itself |
| Linux x64 / arm64 | `DataSynx-<version>-linux-<arch>.AppImage` or `.tar.gz` | From the next release; see [Linux](#linux) |
| Windows | — | Planned |

The apps need a DataSynx server to connect to. If you don't have one, the guide below sets one up.

---

## Step-by-step guide

There are two ways to start:

- **[A. Try it on your computer](#a-try-it-on-your-computer)** — the whole system on one machine in about ten
  minutes. For trying DataSynx out or developing it. Not for real data.
- **[B. Run your own server](#b-run-your-own-server)** — a server that you and other people use for real.

### A. Try it on your computer

You need macOS or Linux with:

- the [.NET 10 SDK](https://dotnet.microsoft.com/download) (on a Mac: `brew install --cask dotnet-sdk`);
- [Node.js 22](https://nodejs.org) or later;
- Docker ([OrbStack](https://orbstack.dev) or Docker Desktop on a Mac).

**1. Get the code**

```bash
git clone https://github.com/JonathanFarina/data-synx.git
cd data-synx
```

**2. Start a local server**

```bash
scripts/dev-server.sh
```

This starts PostgreSQL, an S3-compatible store (SeaweedFS) and a mail catcher (Mailpit) in Docker, then the DataSynx
API and web app. It sets up local storage for every account. Leave it running; Ctrl+C stops it.

**3. Install the app**

Install the app for your computer from the [latest release](https://github.com/JonathanFarina/data-synx/releases/latest).

**4. Create an account**

Open DataSynx, choose **Create account**, and enter the server `http://localhost:5100`. Write down the recovery key it
shows you.

**5. Confirm your email**

Open Mailpit at <http://localhost:8025>, open the DataSynx email and follow its link. Then choose your DataSynx folder
in the app. Anything you put in it is now encrypted and synced.

To stop the Docker services afterwards, run `make down`; `make reset` also deletes their data.

### B. Run your own server

You need:

- **A Linux server** with a DNS name and a TLS certificate, and the .NET 10 SDK and Node.js 22 to build.
- **PostgreSQL 18**, on the server or managed.
- **A storage bucket:** an S3 bucket, an Azure Blob container or a GCS bucket, with credentials that can read, write,
  list and delete. [real-cloud-nightly.md](docs/runbooks/real-cloud-nightly.md) has least-privilege policies for each.
- **An SMTP account** for sign-up and notification emails.

The server has three parts: the **API** (the apps and browsers talk to it), the **Workers** (email, clean-up and
maintenance) and the **web host** (public links and the admin console).

**1. Build**

On the server, from a checkout of `main`:

```bash
(cd web && npm ci && npm test)                     # builds the web pages
dotnet publish src/DataSynx.Api     -c Release -o /opt/datasynx/api
dotnet publish src/DataSynx.Workers -c Release -o /opt/datasynx/workers
dotnet publish src/DataSynx.Web     -c Release -o /opt/datasynx/web
```

**2. Create the master key**

The server encrypts its own secrets (storage credentials, signing keys) with a master key. It can't decrypt your
files with it.

```bash
sudo mkdir -p /etc/datasynx
scripts/new-master-keyring.sh | sudo tee /etc/datasynx/keyring.json > /dev/null
sudo chmod 0400 /etc/datasynx/keyring.json
```

Back this file up somewhere safe. Instead of a file, the key can live in HashiCorp Vault, OpenBao, AWS KMS, Azure Key
Vault or Google Cloud KMS: see [server-master-keys.md](docs/runbooks/server-master-keys.md).

**3. Configure**

Give the API and the Workers the same settings, as environment variables (or in `appsettings.Production.json`):

```bash
Database__ConnectionString='Host=db.example.com;Database=datasynx;Username=datasynx;Password=…'
Database__MigrateOnStartup=true                       # the API sets up the database on its first start
ServerKeys__KeyringFile=/etc/datasynx/keyring.json
App__PublicBaseUrl=https://web.example.com            # the web host, used in email links
Registration__Open=true                               # let people create accounts
Email__Smtp__Host=smtp.example.com
Email__Smtp__Port=587
Email__Smtp__Username=…
Email__Smtp__Password=…
Email__Smtp__From='DataSynx <no-reply@example.com>'
```

**4. Start the API, the Workers and the web host**

The API serves the apps over HTTPS with HTTP/2 (gRPC needs it). A reverse proxy in front works if it passes HTTP/2
through.

```bash
Kestrel__Endpoints__Https__Url=https://0.0.0.0:443 \
Kestrel__Endpoints__Https__Certificate__Path=/etc/datasynx/tls/fullchain.pem \
Kestrel__Endpoints__Https__Certificate__KeyPath=/etc/datasynx/tls/privkey.pem \
Web__Origins__0=https://web.example.com \
  /opt/datasynx/api/DataSynx.Api

/opt/datasynx/workers/DataSynx.Workers
```

The web host holds no secrets. Put it behind your TLS proxy and tell it where the API and your storage are:

```bash
Web__ApiUrl=https://api.example.com \
Web__StorageOrigins__0=https://your-bucket.s3.eu-west-1.amazonaws.com \
ASPNETCORE_URLS=http://127.0.0.1:5080 \
  /opt/datasynx/web/DataSynx.Web
```

Run all three as services (systemd, for example) so they start with the machine. More on the web host:
[web-host.md](docs/runbooks/web-host.md).

**5. Add your storage**

Put the bucket's settings and credentials in two files (the keys for each provider are listed in
[storage-and-multicloud.md §2.4](docs/architecture/storage-and-multicloud.md)). Then, with the same settings as the
Workers:

```bash
cd /opt/datasynx/workers
./DataSynx.Workers add-store --id main-store --provider s3 --name "Main store" \
  --settings ~/store-settings.json --credentials ~/store-credentials.json
./DataSynx.Workers set-default-profile --id main --store main-store
shred -u ~/store-credentials.json      # the server now keeps them encrypted
```

`add-store` tests the bucket first (write, read, list, delete) and saves it only if everything works. Use
`--provider azure` or `--provider gcs` for the other clouds. More stores, and moving accounts between them:
[stores-and-profiles.md](docs/runbooks/stores-and-profiles.md).

**6. Create the first admin**

```bash
./DataSynx.Workers create-admin --email you@example.com --name "Your Name" --role owner
```

It prints a setup token, valid for 24 hours. Open `https://web.example.com/admin`, enter the token, choose a password
and add the two-step code to your authenticator app. Admins can manage accounts, quotas and storage, but can never see
anyone's files. See [admin-accounts.md](docs/runbooks/admin-accounts.md).

**7. Connect the apps**

Install the app on each computer, choose **Create account** (or **Sign in**), and enter your server's address, for
example `https://api.example.com`. Confirm the email, choose the folder, and you're syncing.

**Keep it safe:** back up PostgreSQL and the master key, and turn on versioning or backups for the bucket. The
disaster-recovery steps are in [disaster-recovery.md](docs/runbooks/disaster-recovery.md).

---

## Linux

- **AppImage:** make it executable (`chmod +x DataSynx-*.AppImage`) and run it. It adds itself to your desktop's menu
  the first time.
- **Tarball:** unpack it anywhere and run `DataSynx/datasynx`.

Both need a desktop Linux that .NET 10 supports, with a keyring (GNOME Keyring or KWallet), because DataSynx keeps your
device's keys only there. The AppImage needs FUSE. On GNOME, the tray icon needs the AppIndicator extension.

There's also a command-line agent for servers and scripts: `DataSynx/agent/datasynx-agent --help`.

## Developing DataSynx

```bash
make setup      # once: turns on the secret scan before each commit
make check      # restore, build, test, vulnerability and secret checks
make up         # start the local services (PostgreSQL, S3, Azure and GCS emulators, Mailpit)
make help       # every target
```

The code is C# on .NET 10 (server, sync agent, Linux app), Swift (macOS app) and TypeScript (link viewer and admin
console). Before contributing, read [docs/GUARDRAILS.md](docs/GUARDRAILS.md): the rules every change must follow,
starting with *plaintext never leaves the client*. [docs/README.md](docs/README.md) maps the rest of the documentation.

## License

DataSynx is open source under the [MIT License](LICENSE): use it, change it and share it freely, commercially or not.
Keep the copyright notice, and note that it comes without warranty.

## Security

If you find a security problem, please don't open a public issue. Report it privately through
[GitHub's security advisories](https://github.com/JonathanFarina/data-synx/security/advisories/new).
