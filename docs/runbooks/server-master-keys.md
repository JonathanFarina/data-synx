# Server master keys (F-2.6)

The server encrypts its own secrets (store credentials, the auth pepper, token-signing keys) with **envelope
encryption**. Each secret has its own random data key, and that data key is wrapped by a **master key** from the
configured key provider. Users' files are not involved: they are end-to-end encrypted with keys the server never has.

The portable default provider is a **keyring** of 256-bit keys. It works on any host, cloud or on-prem. Instead, the
master key can live in a key service, where it never leaves: HashiCorp Vault or OpenBao (Transit), AWS KMS, Azure Key
Vault or Google Cloud KMS ([below](#use-a-key-service-instead-f-210)). The server then only sends it 32-byte data keys
to wrap and unwrap.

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
3. **Wait for the re-wrap.** The Workers move every stored secret onto the new key on their own: each maintenance
   pass (every 10 minutes) re-wraps the database's envelopes and the headers of the disaster-recovery exports. Only
   each 32-byte data key is re-wrapped; the secrets, and the exports' contents, are never decrypted. Each pass that
   moves something logs `Server secrets: N moved onto key provider local key <id>, … M still on another key.`
   (event 4230).
4. When that says **0 still on another key**, **remove** the old key from the keyring and deploy again. A secret that
   was missed then fails with "Master key '…' is not in the keyring", and nothing is silently lost. A secret that
   can't be opened at all is logged (event 4231) and counted in M, so M never reaches 0 while one is stuck.

## Back it up

Losing the keyring means losing every server secret it protects. Store credentials would have to be re-entered, and
users would have to sign in again. **User data is unaffected**, because it doesn't depend on server keys. Keep an
offline copy of the keyring with the same care as a database backup.

## Use a key service instead (F-2.10)

Set `ServerKeys__Provider` and that provider's settings on **both** the API and the Workers. At start-up each host
connects and wraps and unwraps a test key; a wrong setting, a missing permission or an unreachable service stops it
with a message that names the problem (never a token or key). Settings a provider doesn't take are refused, so a typo
can't be silently ignored.

| `Provider` | Settings | Credentials | Permissions it needs |
|---|---|---|---|
| `vault` (HashiCorp Vault or OpenBao) | `Address`, `Key` (a Transit key of type `aes256-gcm96`), one of `TokenFile` (recommended) or `Token`; optional `Mount` (default `transit`), `Namespace`, `CaFile` | A token. Run a Vault/OpenBao Agent beside the host (Kubernetes, AppRole or cloud auth) and point `TokenFile` at the file it keeps fresh: the file is read again whenever the token is refused. | `update` on `<mount>/encrypt/<key>` and `<mount>/decrypt/<key>`. Not `create`: with it, Transit makes a missing key on first use instead of failing. |
| `aws-kms` | `KeyId` (key ARN, ID or alias); optional `Region`, `ServiceUrl` (a VPC endpoint) | The SDK's default chain: an IAM role, IRSA or EKS Pod Identity. No keys in DataSynx settings. | `kms:Encrypt`, `kms:Decrypt`, `kms:DescribeKey` on the key. |
| `azure-key-vault` | `KeyId` (`https://<vault>.vault.azure.net/keys/<name>`, an RSA key of 2048 bits or more; add `/<version>` to pin one); optional `ManagedIdentityClientId` | Managed identity, workload identity or the environment. | *Key Vault Crypto Service Encryption User* on the key (get, wrap key, unwrap key). |
| `gcp-kms` | `KeyName` (`projects/…/locations/…/keyRings/…/cryptoKeys/…`, symmetric); optional `Endpoint` | Application Default Credentials: an attached service account or GKE Workload Identity. | *Cloud KMS CryptoKey Encrypter/Decrypter* on the key. |

How each binds a secret to its purpose: Transit and Cloud KMS as associated data, AWS KMS as the encryption context
`dsx:purpose` (visible in CloudTrail), and Key Vault, whose wrap takes no associated data, by wrapping the data key
together with a hash of the purpose.

**Rotating inside the key service** (Vault `rotate`, AWS automatic rotation, a new Cloud KMS version) needs nothing
here: older versions keep decrypting. Azure Key Vault is the exception worth knowing: envelopes record the key version
that wrapped them, so after you add a version and restart the hosts, the Workers re-wrap everything onto it and the log
line above reaches 0, after which the old version can be disabled.

### Move between providers (or to another key)

For example from the keyring to AWS KMS, or from one KMS key to another:

1. **Keep the old provider as `Previous`** and configure the new one. With environment variables:
   ```sh
   ServerKeys__Provider=aws-kms
   ServerKeys__KeyId=alias/datasynx-prod
   ServerKeys__Previous__Provider=local                       # the old settings, moved under Previous
   ServerKeys__Previous__KeyringFile=/etc/datasynx/keyring.json
   ```
2. **Deploy** to every API and worker instance. New secrets use the new provider, and old ones still open.
3. **Wait** until the Workers log `0 still on another key` (as for rotation).
4. **Remove** the `Previous` settings and deploy again. Keep the old keyring, or don't delete the old KMS key, until
   the next point no longer matters to you.

Disaster-recovery exports made before the move have their headers re-wrapped too, so they restore under the new
provider. What's **inside** an older export is as it was when it was made, though: if you restore one after the old
provider is gone, the restored account's two-step secret can't be opened, and that user signs in with one of their
backup codes and sets two-step up again. Exports made after the move have no such limit, and one is made for each
changed account every day.

Pointing an AWS alias at a different key is a move too: envelopes record the key's ARN, not the alias, so configure the
old key's ARN as `Previous` while the Workers catch up.
