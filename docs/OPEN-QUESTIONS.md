# Open Questions

New questions go under *Open*, each with a recommended default. **Jon's rule (2026-11-05): defaults apply unless a question is explicitly answered.** Answered questions move to *Answered* with the resulting decision (D-xx in [DECISIONS.md](DECISIONS.md)).

## Open

**Q21. Key model for sharing.** Sharing individual files *and* folders needs a key per file and folder. The cost is that de-duplication only works within one file's versions and copies, not across unrelated identical files. The alternative (shared-folder namespaces) dedups better, but sharing a sub-folder for the first time means re-encrypting it, and single-file sharing becomes awkward.
*Default (applied, D-26):* **per-node key tree.** Say if you'd rather optimise for storage dedup.

**Q22. Where app updates come from (F-8.13).** Auto-update (Velopack) needs a feed of signed releases. It could be GitHub Releases on the repository, one place for everyone. Or it could be hosted beside each operator's server, so a self-hosted install updates from its own operator. Either way, publishing a release needs Jon's go-ahead, and the releases need signing (F-8.12, A3).
**Answer (Jon, 2026-11-28): GitHub Releases** on the repository, one feed for everyone (D-68).

## Actions waiting on Jon

| # | Action | Unblocks | Status |
|---|---|---|---|
| A1 | Rotate the leaked AWS key, Azure storage keys and VM SSH key | F-0.1 | ✅ Done (Q18, 2026-11-05) |
| A2 | Provide environments: AWS, Azure and GCP test accounts with a bucket each (nightly real-cloud tests), and somewhere to run staging/production (any cloud or on-prem Kubernetes) | F-2.3–F-2.5 nightly, F-9.1, F-9.2 | Needed by Phase 2 nightly / Phase 9 |
| A3 | Apple Developer Program membership and a Windows signing identity (e.g. Azure Trusted Signing) | F-8.12 (macOS), F-8.16 (Windows) | Apple: ✅ done 2026-11-25. Next, the release secrets listed in `release.yml` (A8). Windows: with the Windows client (deferred) |
| A8 | Add the release secrets (repository → Settings → Secrets and variables → Actions): `APPLE_TEAM_ID`, `MACOS_CERT_P12_BASE64`, `MACOS_CERT_PASSWORD`, `NOTARY_KEY_P8_BASE64`, `NOTARY_KEY_ID`, `NOTARY_ISSUER_ID`. Secrets can't be set or read from Claude's environment | F-8.12 | ✅ done 2026-11-26 |
| A4 | Arrange an external crypto review and pen-test | F-9.4 | Needed by Phase 9 |
| A5 | **Set `main` as the default branch** (GitHub → Settings → General → Default branch). Repository-settings writes are blocked from Claude's environment. Optionally add branch protection that requires the `secret-scan` check. | F-0.2 | ✅ Done 2026-11-05 |
| A6 | *(Optional)* Ask GitHub Support to remove the cached `refs/pull/1/head` and PR #1 views, which still reference pre-purge commits | — | Optional (keys rotated) |
| A7 | Delete the old branches `master`, `init` and `docs/plan-and-guardrails` (Jon asked for this 2026-11-05; branch deletion is blocked from Claude's environment, D-32). Run: `git push origin --delete master init docs/plan-and-guardrails` | — | ✅ Done 2026-11-05 |
| A9 | **Try the quickstart on your Mac** (README → Quickstart: `make setup`, `make check`, `make up`, `make smoke`) and tell Claude whether it worked. It's proven on Linux CI, but Claude can't run Docker on macOS. | F-0.5 | ✅ Done 2026-11-05 |
| A8 | **Re-clone the repo on your Mac.** History was rewritten, so your existing local copy (with its untracked `docs/`) no longer matches GitHub. Then run `scripts/setup-dev.sh` and `brew install gitleaks`. | — | ✅ Done 2026-11-05 |
| A10 | **Turn on the nightly real-AWS S3 test.** Create a test bucket, a GitHub OIDC role scoped to it, and three repository variables. Step-by-step with copy-paste policies: [runbooks/real-cloud-nightly.md](runbooks/real-cloud-nightly.md#aws-s3-f-23-action-a10). No AWS keys are stored in GitHub. | F-2.3 (last criterion) | **Done** 2026-11-21: bucket and role in `eu-north-1`; nightly `s3-aws` green (run 44899745743). |
| A11 | **Turn on the nightly real-Azure Blob test.** Create a dedicated test storage account and container, store key1 as the GitHub secret `DSX_AZURE_KEY`, and set three variables. Steps: [runbooks/real-cloud-nightly.md](runbooks/real-cloud-nightly.md#azure-blob-f-24-action-a11). | F-2.4 (last criterion) | Waiting |
| A12 | **Turn on the nightly real-GCS test.** Create a test bucket and a service account with access to that bucket only, store its JSON key as the GitHub secret `DSX_GCS_SA_JSON`, and set the variable `DSX_GCS_BUCKET`. Steps: [runbooks/real-cloud-nightly.md](runbooks/real-cloud-nightly.md#google-cloud-storage-f-25-action-a12). | F-2.5 (tick gate, D-36) | **Done** 2026-12-01: bucket and service account in project `datasync-cloud-1`; `gcs-real` green, 46/46 (run 46629973405). |
| A13 | **Check the signed app on your Mac** (F-8.12). First stop the old agent (quit DataSynx, then `pkill -f "datasynx-agent serve"`). Open `artifacts/release/0.9.4/DataSynx-0.9.4-macos-arm64.dmg`, drag DataSynx to Applications (it replaces the Avalonia build there), open it, then: System Settings › General › Login Items & Extensions › File Providers / Finder: turn on DataSynx; in Finder, check your DataSynx folder shows badges and that Control-click › Share with DataSynx… opens the app. Tell Claude what you saw. **Done (2026-11-28):** with 0.9.2, badges show and Control-click › Share with DataSynx… opens the app. | F-8.12 | ✅ Done (2026-11-28) |
| A14 | *(Optional)* Delete the old local `master` branch in your clone (`git branch -D master`). It's the pre-purge history (deleted on GitHub, A7; keys rotated, A1) and makes a local `gitleaks --all` scan report 3 old findings. | — | Optional |
| A15 | **Make the repository public** (D-68: installed apps fetch updates from its GitHub Releases, which GitHub serves only to signed-in users while it's private). Every pushed branch was scanned for secrets first: `main` and `legacy-2022` are clean. The old leaked keys are only on your local `master`, so don't push it (A14 deletes it). On GitHub: Settings › General › Danger Zone › Change visibility › Public. | F-8.13 | ✅ Done (2026-11-28) |
| A16 | **Back up the update signing key and give it to GitHub** (F-8.13, D-68). Sparkle's private key is in your login keychain (made 2026-11-28); every update must be signed with it, and if it's lost, installed apps can't be updated any more. 1) Export it: `artifacts/sparkle-tools/SourcePackages/artifacts/sparkle/Sparkle/bin/generate_keys -x ~/Desktop/sparkle-key.txt` (the folder appears after a release build). 2) Keep that file somewhere safe and offline (a password manager). 3) GitHub › Settings › Secrets and variables › Actions › New secret `SPARKLE_ED_PRIVATE_KEY`, pasting the file's contents. 4) Delete the file from the Desktop. `release-local.sh` uses the keychain copy; only `release.yml` needs the secret. | F-8.13 | ✅ Done (2026-11-28) |
| A17 | **Turn on the nightly real-AWS KMS test** (F-2.10). Two symmetric KMS keys in A10's region, an inline policy on A10's role allowing `kms:Encrypt`, `kms:Decrypt` and `kms:DescribeKey` on those two keys only, and two variables. Steps: [runbooks/real-cloud-nightly.md](runbooks/real-cloud-nightly.md#aws-kms-action-a17). No AWS keys stored in GitHub. | F-2.10 (tick gate) | **Done** 2026-12-02: two keys in `eu-north-1`; `kms-aws` green, 9/9 conformance (run 46897357874). |
| A18 | **Turn on the nightly real-Azure Key Vault test** (F-2.10). A test key vault with two RSA keys, an app registration with a GitHub federated credential and *Key Vault Crypto Service Encryption User* on the two keys, and four variables. Steps: [runbooks/real-cloud-nightly.md](runbooks/real-cloud-nightly.md#azure-key-vault-action-a18). No Azure secret stored in GitHub. | F-2.10 (tick gate) | Waiting |
| A19 | **Turn on the nightly real-Google Cloud KMS test** (F-2.10). A key ring with two keys, a service account allowed to use only them, Workload Identity Federation for this repository's `main`, and four variables. Steps: [runbooks/real-cloud-nightly.md](runbooks/real-cloud-nightly.md#google-cloud-kms-action-a19). No service-account key created. The only real proof of the Cloud KMS adapter (there's no emulator). | F-2.10 (tick gate, D-36) | **Done** 2026-12-01: key ring `datasynx-ci` (global), WIF pool `github`; `kms-gcp` green, 24/24 (run 46629973405). |
| A20 | **Make the server images public** (F-9.2a, D-75), if GitHub created them private. After the first release is published, the `server-images` workflow pushes `datasynx/api`, `datasynx/workers` and `datasynx/web` to your packages. Claude checks their visibility; if any is private: github.com/JonathanFarina?tab=packages › each package › Package settings › Danger Zone › Change visibility › Public. | F-9.2a | **Done** 2026-12-02: nothing needed; the images came out public (linked to the public repository), and anonymous pulls of `api`, `workers` and `web` 0.9.7 work for amd64 and arm64. |
| A21 | *(Optional, later)* **A personal Windows code-signing certificate** (F-8.16, D-75), in Jon's own name, not WCKDRZR's. The Windows client ships unsigned until then. Options: SSL.com individual OV with eSigner cloud signing (official GitHub Actions support; recommended), or Certum Open Source Code Signing (cheapest; CI signing only through unofficial tools). Azure Artifact Signing doesn't take UK individuals. Claude gives the steps once Jon chooses. | F-8.16 (upgrade) | Optional |
| A22 | **Fix the Mac signing certificate in GitHub's secrets** (so `release.yml` can build releases on GitHub, not only `release-local.sh`). The `MACOS_CERT_P12_BASE64` secret holds an *Apple Development* certificate (and of another team than `APPLE_TEAM_ID`), which can't sign apps for download. In Keychain Access › My Certificates, export **Developer ID Application: … (642GVV48WY)** with its private key as a .p12 (set a password), then `base64 -i cert.p12 \| pbcopy` and paste it as the new `MACOS_CERT_P12_BASE64` secret; set `MACOS_CERT_PASSWORD` to that password; delete the .p12. Not urgent: local releases sign correctly. | release.yml | **Done** 2026-12-02: Jon re-exported the Developer ID certificate; `release.yml` then signed and notarised a DMG on GitHub ("source=Notarized Developer ID", run 46966967911). |

## Answered

### Explicitly answered by Jon (2026-11-05)
| Q | Jon's answer (verbatim) | Decision |
|---|---|---|
| Q1 | Edited default: *"no billing in v1 but recording the amount of data stored for billing later"* | D-19, D-31 |
| Q4 | *"Multi cloud means the deployment of the control plane can be to any cloud with storage configured via settings to any available cloud (that has been configured in the admin settings)"* | D-27 |
| Q5 | *"Yes links can be shared to files or folders. If public then openly available via the link or users of the service can share with each other with permissions"* | D-26, D-28 |
| Q6 | *"Create in a cloud agnostic way. The control plane can then be deployed to to any cloud (or run on premise)"* | D-29 |
| Q10 | *"Do option a - but don't do PRs just work directly on Main."* | D-30 |
| Q14 | *"Done"*: build tool hosts allowed (verified reachable) | — |
| Q18 | *"Done"*: credentials rotated; history purge + force-push approved | D-30 |

### Defaults accepted (2026-11-05)
| Q | Question | Answer | Decision |
|---|---|---|---|
| Q2 | Unrecoverable data if password + recovery key are lost? | Accepted. Recovery key mandatory. No escrow. | D-20 |
| Q3 | On-demand files in v1? | No. Full sync + selective sync. On-demand after v1.0 (Phase 10). | D-16 |
| Q7 | Scale targets | 10k accounts, 1M files per account, 100 TB total. | D-25 |
| Q8 | Signing identities | Apple Developer Program + Windows signing (action A3). | D-25 |
| Q9 | Minimum OS / architectures | macOS 14+ (Apple Silicon + Intel). Windows 11 and 10 22H2 (x64 + arm64). | D-25 |
| Q11 | Retention | 30 days of versions and trash, configurable per tier. | D-25 |
| Q12 | Largest file | No design limit. 50 GB nightly, 500 GB pre-release. | D-25 |
| Q13 | CI cost policy | Linux on every push. macOS/Windows when client/OS paths change, plus nightly. | D-25 |
| Q15 | Stack | C#/.NET 10 + Avalonia + small Swift Finder extension. | D-02, D-03 |
| Q16 | Postgres instead of Mongo | Yes. | D-10 |
| Q19 | Email provider | Generic **SMTP** behind `IEmailSender` (the original "home cloud's option" default no longer fits Q6). | D-29 |
| Q20 | Branding | Claude proposes a design system in F-8.1 for Jon's approval. | D-25 |
