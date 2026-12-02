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

> **Status:** pre-1.0. The sync engine, sharing, public links, accounts, the admin console, the macOS and Linux apps,
> the Windows app (not yet code-signed), and the server's docker compose and Helm installs are built and tested. See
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

Each [release](https://github.com/JonathanFarina/data-synx/releases/latest) has the desktop apps (`DataSynx-Client-…`)
and the server's install files (`DataSynx-Server-…`). For your computer, download the client:

| Platform | File | Notes |
|---|---|---|
| macOS 15 or later, Apple Silicon | `DataSynx-Client-<version>-macos-arm64.dmg` | Signed and notarised; updates itself |
| macOS 15 or later, Intel | `DataSynx-Client-<version>-macos-x64.dmg` | Signed and notarised; updates itself |
| Linux x64 / arm64 | `DataSynx-Client-<version>-linux-<arch>.AppImage` or `.tar.gz` | See [Linux](#linux) |
| Windows 10 22H2 or 11, x64 / ARM | `DataSynx-Client-<version>-windows-<x64\|arm64>-Setup.exe`, or the `.zip` | Not code-signed yet: see [Windows](#windows) |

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

The simplest way is **docker compose on one Linux server**: it runs PostgreSQL, the DataSynx API, Workers and web host,
and [Caddy](https://caddyserver.com), which gets and renews the TLS certificates for you. It can also run the storage
on the same server, so nothing leaves your hardware. For Kubernetes, there's a [Helm chart](deploy/helm/datasynx).

You need:

- **A Linux server** with Docker (Compose v2), ports 80 and 443 open to the internet, and curl, OpenSSL and Python 3.
- **Three DNS names** pointing at it, for example `api.example.com` (the apps connect here), `web.example.com` (public
  links and the admin console) and `s3.example.com` (the bundled storage). Using your own S3, Azure or GCS bucket
  instead? Leave out the third.
- **An SMTP account** for sign-up and notification emails.

**1. Download the server and prepare the settings**

```bash
v=0.9.7   # the latest release's version
curl -fsSLO "https://github.com/JonathanFarina/data-synx/releases/download/v$v/DataSynx-Server-$v.tar.gz"
tar xzf "DataSynx-Server-$v.tar.gz" && cd "datasynx-server-$v/compose"
./init.sh api.example.com web.example.com s3.example.com
```

Nothing is built on your server: the release's images come ready-made from GitHub's container registry.

This writes `.env` (your host names) and `secrets.env`: a random database password and a new **master key**, which
protects the server's own secrets (it can't decrypt your files). Back up `secrets.env` somewhere safe.

**2. Add your email settings**

Open `secrets.env` and fill in the `Email__Smtp__…` lines with your SMTP server's details.

**3. Start DataSynx**

```bash
docker compose -f compose.yaml -f compose.storage.yaml up -d
```

The first start downloads the images, which takes a minute or two. Using your own bucket instead of the bundled storage? Set `DSX_STORAGE_ORIGIN` in
`.env` to its https address, and start with just `docker compose up -d`.

**4. Connect the storage**

```bash
docker compose run --rm -T -v ./storage/settings.json:/store/settings.json:ro workers \
  add-store --id main-store --provider s3 --name "Main store" \
  --settings /store/settings.json --credentials /dev/stdin < storage/credentials.json
docker compose run --rm -T workers set-default-profile --id main --store main-store
```

DataSynx tests the storage first (write, read, list, delete) and saves it only if everything works. For your own bucket,
see [the deployment runbook](docs/runbooks/deploy.md#a-docker-compose-one-server).

**5. Create the first admin**

```bash
docker compose run --rm workers create-admin --email you@example.com --name "Your Name" --role owner
```

It prints a setup token, valid for 24 hours. Open `https://web.example.com/admin`, enter the token, choose a password
and add the two-step code to your authenticator app. Admins can manage accounts, quotas and storage, but can never see
anyone's files.

**6. Connect the apps**

Install the app on each computer, choose **Create account**, and enter `https://api.example.com` as the server. Confirm
your email, choose the folder, and you're syncing.

**Keep it safe:** run `./backup.sh` daily (it saves the database, the bundled storage and `secrets.env`) and copy the
result off the server; `./restore.sh` brings it back. Devices that changed files after a backup send them again by
themselves. To upgrade, follow [the runbook](docs/runbooks/deploy.md#a-docker-compose-one-server): back up, copy in
the new release's files, set its version in `.env`, then `docker compose pull` and the same `up -d` command. Everything else, including
Kubernetes, your own bucket and a key service for the master key, is in [docs/runbooks/deploy.md](docs/runbooks/deploy.md)
and [docs/runbooks/disaster-recovery.md](docs/runbooks/disaster-recovery.md).

---

## Windows

- **Installer:** run `DataSynx-Client-<version>-windows-<arch>-Setup.exe`. It installs for you alone (no administrator
  rights) and adds DataSynx to the Start menu. **The app isn't code-signed yet**, so Windows shows "Windows protected
  your PC": choose **More info**, then **Run anyway**. Where Smart App Control is turned on, Windows won't run unsigned
  apps at all.
- **Zip:** unpack it anywhere and run `DataSynx.exe`.
- Uninstalling (Settings › Apps) keeps your DataSynx folder and your account's data on the computer.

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
