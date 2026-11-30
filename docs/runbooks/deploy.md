# Runbook: deploying the server (F-9.1, D-73)

Two supported ways, from the same OCI images: **docker compose** on one server, and the **Helm chart** on any
Kubernetes (k3s, RKE, AKS, EKS, GKE…). Both run the API, the Workers and the web host against PostgreSQL. Storage is your
bucket, added at runtime; the compose install can also bundle an S3-compatible store (SeaweedFS) on the same server.

What you always need: DNS names for the API and the web host (plus the store's, if bundled), an SMTP relay for email,
and somewhere safe to back up the database **and** the master key.

## The images

`deploy/docker/Dockerfile` builds three images from the repository's root, for amd64 or arm64:

```sh
docker build -f deploy/docker/Dockerfile --target api     -t datasynx/api:0.9.7 .
docker build -f deploy/docker/Dockerfile --target workers -t datasynx/workers:0.9.7 .
docker build -f deploy/docker/Dockerfile --target web     -t datasynx/web:0.9.7 .
```

They run as a non-root user on Microsoft's chiseled ASP.NET image (no shell, no package manager). The API listens on
8080 (cleartext HTTP/2, for the proxy in front: gRPC needs HTTP/2) and 8081 (HTTP/1.1, health at `/healthz`); the web
host on 8080; the Workers on nothing. TLS ends at the proxy or ingress. Images aren't published to a registry yet
(that comes with the CD pipeline, F-9.2): build them, or push your builds to your own registry.

## A. docker compose (one server)

On a Linux server with Docker and Compose v2, ports 80 and 443 open, and DNS for each host name pointing at it:

```sh
git clone https://github.com/JonathanFarina/data-synx.git && cd data-synx/deploy/compose
./init.sh api.example.com web.example.com s3.example.com   # leave out the third name to use your own bucket
```

`init.sh` writes `.env` (host names) and `secrets.env` (0600: a random database password, a new master keyring, SMTP
settings). It never overwrites `secrets.env`. Then:

1. **Email:** fill in the `Email__Smtp__*` lines in `secrets.env`.
2. **Storage origin:** with your own bucket, set `DSX_STORAGE_ORIGIN` in `.env` to its https origin (for example
   `https://my-bucket.s3.eu-west-1.amazonaws.com`); `init.sh` sets it for the bundled store.
3. **Start** (Caddy gets the certificates from Let's Encrypt on first use):

   ```sh
   docker compose build                                              # the images, from this checkout
   docker compose -f compose.yaml -f compose.storage.yaml up -d      # bundled store; or just: docker compose up -d
   ```

4. **Add the storage and make it the default.** The probe writes, reads, lists and deletes before anything is saved.
   With the bundled store (`init.sh` wrote both files):

   ```sh
   docker compose run --rm -T -v ./storage/settings.json:/store/settings.json:ro workers \
     add-store --id main-store --provider s3 --name "Main store" --settings /store/settings.json --credentials /dev/stdin \
     < storage/credentials.json
   docker compose run --rm -T workers set-default-profile --id main --store main-store
   ```

   With your own bucket, give the settings inline instead: `--settings-json '{"bucket":"my-bucket","region":"eu-west-1"}'`,
   and the credentials file on stdin (keys per provider: [storage §2.4](../architecture/storage-and-multicloud.md)).
   Then delete the credentials file: the server keeps them encrypted under the master key.

5. **First admin:** `docker compose run --rm workers create-admin --email you@example.com --name "Your Name" --role owner`,
   then open `https://web.example.com/admin` with the token it prints ([admin-accounts.md](admin-accounts.md)).

6. **The apps:** the server is `https://api.example.com`.

**Upgrading:** `git pull`, `docker compose build`, `docker compose up -d`. The API and the Workers migrate the database
on start, under a lock; migrations stay compatible with the previous release (expand → migrate → contract).

**Backups:** the `postgres` volume (or `pg_dump`), `secrets.env`, and with the bundled store the `seaweedfs` volume.
Without the keyring in `secrets.env`, the stored storage credentials can't be decrypted. See
[disaster-recovery.md](disaster-recovery.md).

## B. Helm (any Kubernetes)

You need PostgreSQL 16+ (managed, or an operator such as CloudNativePG), an ingress controller that can speak HTTP/2
to its backends, and certificates (cert-manager, or a TLS Secret).

1. **The secret** (or set `secret.*` in values and let the chart create it):

   ```sh
   kubectl create namespace datasynx
   kubectl -n datasynx create secret generic datasynx-secrets \
     --from-literal=database-connection-string='Host=…;Database=datasynx;Username=…;Password=…' \
     --from-file=keyring-json=keyring.json \
     --from-literal=smtp-password='…'
   ```

   `keyring.json` comes from `scripts/new-master-keyring.sh`; or keep the master key in Vault/OpenBao or a cloud KMS
   instead, through `extraEnv` ([server-master-keys.md](server-master-keys.md)).

2. **Values** (everything is in `deploy/helm/datasynx/values.yaml`):

   ```yaml
   image: { registry: registry.example.com/you, tag: "0.9.7" }
   hosts: { api: api.example.com, web: web.example.com }
   storageOrigins: [https://my-bucket.s3.eu-west-1.amazonaws.com]
   existingSecret: datasynx-secrets
   email: { host: smtp.example.com, port: 587, username: datasynx, from: "DataSynx <no-reply@example.com>" }
   trustedProxies: [10.42.0.0/16]        # your ingress controller's pod network: only its X-Forwarded-For is believed
   ingress:
     className: traefik                  # or nginx, with ingress.api.annotations:
     tls: { secretName: datasynx-tls }   #   nginx.ingress.kubernetes.io/backend-protocol: GRPC
   ```

3. **Install:** `helm upgrade --install datasynx deploy/helm/datasynx -n datasynx -f values.yaml --wait`

4. **Storage and the first admin**, through the Workers (the settings inline, the credentials on stdin):

   ```sh
   kubectl -n datasynx exec -i deploy/datasynx-workers -- ./DataSynx.Workers add-store --id main-store --provider s3 \
     --name "Main store" --settings-json '{"bucket":"my-bucket","region":"eu-west-1"}' --credentials /dev/stdin < credentials.json
   kubectl -n datasynx exec deploy/datasynx-workers -- ./DataSynx.Workers set-default-profile --id main --store main-store
   kubectl -n datasynx exec deploy/datasynx-workers -- ./DataSynx.Workers create-admin --email you@example.com --name "You" --role owner
   ```

**Ingress notes.** The API's Service has `appProtocol: kubernetes.io/h2c` and Traefik's `serversscheme: h2c`
annotation; ingress-nginx needs `backend-protocol: GRPC` on the API's Ingress. Browsers' gRPC-Web calls go the same
way (as HTTP/2 to the API). Long-lived streams carry change notifications: don't set short proxy read timeouts.

**On-prem with a private CA or split DNS.** If the server must reach a store whose certificate comes from your own CA,
put the complete trust bundle (your CA plus the public ones) in a ConfigMap and set `customCA.configMap`; it's mounted
into the API and the Workers as `SSL_CERT_FILE`. `hostAliases` pins host names to internal addresses.

**Scaling.** The API is stateless (any number of replicas; two by default). Every Workers job is safe on several
replicas. The web host holds nothing.

## How it's proven

`deploy/test/e2e.sh` runs real agents against an installed server: sign-up and devices, sync of a large file,
rename/move/delete, a conflict, the server going away and coming back, a kill mid-transfer, the mass-delete hold,
sharing with another account (arrives, follows changes, goes on revoke), and the web host serving the link viewer with
the API accepting its browser calls. Two harnesses install the server and run it:

- `deploy/test/compose-e2e.sh`: the compose install with the bundled store and Caddy's private CA;
- `deploy/test/k3s-e2e.sh`: k3s in a container, PostgreSQL and SeaweedFS in the cluster, the chart with Traefik.

The two-cloud runs, with reference Terraform, are F-9.1b.
