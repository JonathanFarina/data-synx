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

