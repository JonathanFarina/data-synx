# Server master keys (F-2.6)

The server encrypts its own secrets (store credentials, the auth pepper, token-signing keys) with **envelope
encryption**. Each secret has its own random data key, and that data key is wrapped by a **master key** from the
configured key provider. Users' files are not involved: they are end-to-end encrypted with keys the server never has.

The portable default provider is a **keyring** of 256-bit keys. It works on any host, cloud or on-prem. External KMS
adapters (Vault/OpenBao Transit, Azure Key Vault, AWS KMS, GCP KMS) arrive with F-2.10.

## Create a keyring

```sh
scripts/new-master-keyring.sh > keyring.json   # write it straight to its secure destination, never into the repo
```
The output looks like `{"active": "2026-11-07-a1b2c3", "keys": {"2026-11-07-a1b2c3": "<base64 32 bytes>"}}`.

## Give it to the API and workers

Configure exactly one of the following (both the API and the workers need the **same** keyring):

| Where | Setting |
|---|---|
| A file (bare metal, VM) | `ServerKeys__KeyringFile=/etc/datasynx/keyring.json` (readable only by the service account: `chmod 0400`) |
| Kubernetes | Create a secret from the file, mount it read-only, and point `ServerKeys__KeyringFile` at the mount, with `defaultMode: 0400`. |
| Environment / secret-manager injection | `ServerKeys__KeyringJson='<the JSON>'` |

```yaml
# kubectl create secret generic datasynx-keyring --from-file=keyring.json
volumes:
  - name: keyring
    secret: { secretName: datasynx-keyring, defaultMode: 0400 }
containers:
  - volumeMounts: [{ name: keyring, mountPath: /etc/datasynx, readOnly: true }]
    env: [{ name: ServerKeys__KeyringFile, value: /etc/datasynx/keyring.json }]
```

A missing, unreadable or malformed keyring **stops the host at start-up**, with a message that never contains key
material.

## Rotate

1. **Add and activate** a new key, keeping the old one:
   `scripts/new-master-keyring.sh --rotate keyring.json > keyring.next.json`
2. **Deploy** the new keyring to every API and worker instance. New secrets now use the new key, and old ones still
   open.
3. **Re-wrap** every stored secret under the new key. This rewraps only each 32-byte data key; the secrets
   themselves are never decrypted (`ServerSecretProtector.RewrapAsync`; the store registry's re-wrap job and its
   admin report arrive with F-2.7).
4. When the report shows nothing left on the old key, **remove** it from the keyring and deploy again. A secret
   that was missed then fails with "Master key '…' is not in the keyring", and nothing is silently lost.

## Back it up

Losing the keyring means losing every server secret it protects. Store credentials would have to be re-entered, and
users would have to sign in again. **User data is unaffected**, because it doesn't depend on server keys. Keep an
offline copy of the keyring with the same care as a database backup.
