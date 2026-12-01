# Real-cloud nightly conformance

The storage conformance suite runs on every push against emulators (SeaweedFS for S3; Azurite and fake-gcs-server
follow in F-2.4 and F-2.5). The nightly CI run also runs it against **real** cloud storage. Each provider's nightly
job is dormant until Jon sets it up (action A10 and its successors), because Claude never touches real cloud
accounts or credentials (CLAUDE.md).

## AWS S3 (F-2.3, action A10)

The nightly job `s3-aws` signs in with **GitHub OIDC**, so no long-lived AWS keys are stored in GitHub. It can only
reach one dedicated test bucket.

1. **Create a dedicated test bucket** in an account you use for testing, e.g. `datasynx-ci-<random>` in `eu-west-2`:
   - block all public access (the default);
   - add a lifecycle rule that expires objects under `conformance/` after 1 day and aborts incomplete multipart
     uploads after 1 day (the suite cleans up after itself; this catches anything a cancelled run leaves).
2. **Add GitHub as an OIDC identity provider** (IAM → Identity providers): provider URL
   `https://token.actions.githubusercontent.com`, audience `sts.amazonaws.com`. Skip this if it already exists.
3. **Create a role** `datasynx-ci-s3-conformance` with this trust policy, so only this repository's `main` branch
   can assume it:
   ```json
   {
     "Version": "2012-10-17",
     "Statement": [{
       "Effect": "Allow",
       "Principal": { "Federated": "arn:aws:iam::<ACCOUNT_ID>:oidc-provider/token.actions.githubusercontent.com" },
       "Action": "sts:AssumeRoleWithWebIdentity",
       "Condition": {
         "StringEquals": { "token.actions.githubusercontent.com:aud": "sts.amazonaws.com" },
         "StringLike": { "token.actions.githubusercontent.com:sub": "repo:JonathanFarina/data-synx:ref:refs/heads/main" }
       }
     }]
   }
   ```
   and this inline permission policy (the bucket only, nothing else):
   ```json
   {
     "Version": "2012-10-17",
     "Statement": [
       { "Effect": "Allow", "Action": ["s3:ListBucket"], "Resource": "arn:aws:s3:::<BUCKET>" },
       { "Effect": "Allow", "Action": ["s3:GetObject", "s3:PutObject", "s3:DeleteObject"], "Resource": "arn:aws:s3:::<BUCKET>/*" }
     ]
   }
   ```
4. **Set three repository variables** (GitHub → Settings → Secrets and variables → Actions → *Variables*; none of
   these is a secret): `DSX_AWS_ROLE_ARN` (the role's ARN), `DSX_AWS_BUCKET`, `DSX_AWS_REGION`.
5. Run the **ci** workflow manually (Actions → ci → Run workflow) or wait for the nightly run. The `s3-aws` job
   must show 12 conformance checks passed; tell Claude, and F-2.3 gets ticked.

## Azure Blob (F-2.4, action A11)

Until workload-identity auth lands (F-2.9), the nightly job `azure-real` signs SAS tickets with a storage-account
key. So it must be a **dedicated test account** holding nothing else.

1. **Create a storage account just for this** (Standard, LRS, any region), e.g. `datasynxci<random>`:
   - disable anonymous blob access (the default);
   - add a lifecycle rule that deletes blobs with prefix `datasynx-ci/conformance/` after 1 day. In practice the
     suite deletes its own objects; the rule catches cancelled runs.
2. Create a container `datasynx-ci` (private).
3. Copy **key1** (Security + networking → Access keys).
4. In GitHub → Settings → Secrets and variables → Actions:
   - **Secret** `DSX_AZURE_KEY` = key1;
   - **Variables** `DSX_AZURE_URL` = `https://<account>.blob.core.windows.net`, `DSX_AZURE_ACCOUNT` = `<account>`,
     `DSX_AZURE_CONTAINER` = `datasynx-ci`.
5. Run the **ci** workflow manually. The `azure-real` job must show 12 conformance checks passed; tell Claude, and
   F-2.4 gets ticked. Rotate key1 whenever you like: update the secret, and nothing else changes.

## Google Cloud Storage (F-2.5, action A12)

Real GCS is the only place two of the checks can be proven, because the emulator ignores signed-URL expiry and
`Content-MD5` (D-36). The nightly job `gcs-real` must pass **all 12**.

Until workload-identity auth lands (F-2.9), tickets are signed with a service-account key. So use a **dedicated
project or service account** that can reach nothing but the test bucket.

1. **Create a bucket** e.g. `datasynx-ci-<random>`:
   - uniform bucket-level access;
   - public access prevention enforced;
   - a lifecycle rule deleting objects with prefix `conformance/` older than 1 day.
2. **Create a service account** `datasynx-ci-conformance` with no project roles. On the **bucket only**, grant it
   *Storage Object User* (`roles/storage.objectUser`).
3. Create a **JSON key** for that service account.
4. In GitHub → Settings → Secrets and variables → Actions:
   - **Secret** `DSX_GCS_SA_JSON` = the whole JSON key file;
   - **Variable** `DSX_GCS_BUCKET` = the bucket name.
   Then delete the downloaded key file.
5. Run the **ci** workflow manually. The `gcs-real` job must show 12 conformance checks passed with **none
   skipped**; tell Claude, and F-2.5 gets ticked.


## Master-key adapters (F-2.10)

The key-provider suite runs on every check against emulators: OpenBao's dev server for Vault's Transit API,
local-kms for AWS KMS and Lowkey Vault for Azure Key Vault. Cloud KMS has no emulator, so an in-process stand-in
runs instead (D-36). Two emulator gaps are declared rather than faked: local-kms doesn't authenticate the key ARN in
its ciphertext header, and Lowkey Vault checks the encrypt and decrypt operations where Key Vault checks wrapKey and
unwrapKey. The real-service jobs below run every check with no gaps, and **F-2.10 is ticked when all four are green**.
Each test makes its own data keys and leaves nothing behind; the keys themselves are never deleted by the tests.

- **HashiCorp Vault** needs nothing from you: the `vault-hashicorp` job runs HashiCorp's own dev server (2.2.2) on
  every manual run.

### AWS KMS (action A17)

Reuses A10's OIDC role, so still no AWS keys in GitHub.

1. In the same region as A10, **create two symmetric KMS keys** (*Encrypt and decrypt*, single-region), e.g. aliases
   `alias/datasynx-ci-primary` and `alias/datasynx-ci-other`. Two, so the suite can prove each refuses the other's
   data keys. Leave automatic rotation as you like; it changes nothing for DataSynx.
2. **Add an inline policy** to the role `datasynx-ci-s3-conformance` (these two keys only):
   ```json
   {
     "Version": "2012-10-17",
     "Statement": [{
       "Effect": "Allow",
       "Action": ["kms:Encrypt", "kms:Decrypt", "kms:DescribeKey"],
       "Resource": ["arn:aws:kms:<REGION>:<ACCOUNT_ID>:key/<PRIMARY_KEY_ID>", "arn:aws:kms:<REGION>:<ACCOUNT_ID>:key/<OTHER_KEY_ID>"]
     }]
   }
   ```
3. **Set two repository variables:** `DSX_AWS_KMS_KEY` = the primary key's ARN, `DSX_AWS_KMS_OTHER_KEY` = the other's.
4. Run the **ci** workflow manually; the `kms-aws` job must pass with nothing skipped.

### Azure Key Vault (action A18)

Signs in with **GitHub OIDC** (a federated credential), so no Azure secret is stored in GitHub.

1. **Create a key vault** for testing (Standard, any region), with the **Azure RBAC** permission model.
2. **Create two keys** in it: RSA, 2048 bits, e.g. `datasynx-ci-primary` and `datasynx-ci-other`.
3. **Create an app registration** `datasynx-ci-kms` (Microsoft Entra ID → App registrations). Under *Certificates &
   secrets → Federated credentials*, add *GitHub Actions deploying Azure resources*: organisation `JonathanFarina`,
   repository `data-synx`, entity *Branch*, branch `main`.
4. On the **two keys only** (each key → Access control), give the app the role **Key Vault Crypto Service
   Encryption User** (get, wrap key, unwrap key; nothing else).
5. **Set four repository variables:** `DSX_AZURE_CLIENT_ID` (the app's client ID), `DSX_AZURE_TENANT_ID`,
   `DSX_AZURE_KV_KEY` = `https://<vault>.vault.azure.net/keys/datasynx-ci-primary`, `DSX_AZURE_KV_OTHER_KEY` = the
   other key's URL (no versions).
6. Run the **ci** workflow manually; the `kms-azure` job must pass with nothing skipped.

### Google Cloud KMS (action A19)

Signs in with **Workload Identity Federation**, so no service-account key is created at all.

First switch on the services it uses, in the project that holds the keys (without `iamcredentials`, sign-in fails
with *IAM Service Account Credentials API has not been used in project … or it is disabled*):
`gcloud services enable cloudkms.googleapis.com iamcredentials.googleapis.com sts.googleapis.com --project=<project>`.

1. **Create a key ring** `datasynx-ci` (any location) with two keys, purpose *Symmetric encrypt/decrypt*:
   `primary` and `other`.
2. **Create a service account** `datasynx-ci-kms` with no project roles. On **each of the two keys**, grant it
   *Cloud KMS CryptoKey Encrypter/Decrypter* (`roles/cloudkms.cryptoKeyEncrypterDecrypter`).
3. **Create a workload identity pool** `github` with an OIDC provider for `https://token.actions.githubusercontent.com`,
   attribute mapping `google.subject = assertion.sub`, `attribute.repository = assertion.repository`, and the condition
   `assertion.repository == 'JonathanFarina/data-synx' && assertion.ref == 'refs/heads/main'`. Then on the service
   account, grant *Workload Identity User* to `principalSet://iam.googleapis.com/<POOL_RESOURCE>/attribute.repository/JonathanFarina/data-synx`.
4. **Set four repository variables:** `DSX_GCP_WIF_PROVIDER` (the provider's full resource name,
   `projects/<number>/locations/global/workloadIdentityPools/github/providers/<provider>`), `DSX_GCP_KMS_SERVICE_ACCOUNT`
   (its email), `DSX_GCP_KMS_KEY` = `projects/<project>/locations/<location>/keyRings/datasynx-ci/cryptoKeys/primary`,
   `DSX_GCP_KMS_OTHER_KEY` = the same for `other`.
5. Run the **ci** workflow manually; the `kms-gcp` job must pass with nothing skipped. This is the only real proof
   of the Cloud KMS adapter: CI's stand-in only shows it speaks the API as documented.
