# Open Questions

New questions go under *Open*, each with a recommended default. Once answered, they move to *Answered* with the date and the resulting decision (D-xx in [DECISIONS.md](DECISIONS.md)).

## Open
*(none)*

## Actions waiting on Jon

These aren't decisions. They're things only Jon can do, listed with the PLAN item each one unblocks.

| # | Action | Unblocks | Status |
|---|---|---|---|
| A1 | Rotate/revoke the leaked AWS access key, Azure storage account keys and the `azureuser@51.143.220.178` SSH key, then tell Claude it's done | F-0.1 history purge + force-push (already approved via Q18) → everything after it | **Waiting** |
| A2 | Azure subscription for hosting, plus AWS and GCP accounts with a test bucket each | Nightly real-cloud runs in F-2.3–F-2.5, F-8.1 | Needed by Phase 2 nightly / Phase 8 |
| A3 | Apple Developer Program membership and Azure Trusted Signing set-up | F-6.11 | Needed by Phase 6 |
| A4 | Arrange an external crypto review and pen-test | F-8.4 | Needed by Phase 8 |

## Answered

On **2026-11-05** Jon said: *"assume the defaults for all unless they have been explicitly answered."* None had been explicitly answered, so every default below is accepted.

| Q | Question | Answer | Decision |
|---|---|---|---|
| Q1 | Personal or commercial? | Commercial-grade multi-tenant service. No billing in v1. Open sign-up behind a feature flag (invite-only possible). | D-19 |
| Q2 | Unrecoverable data if password + recovery key are lost? | Accepted. Recovery key mandatory at sign-up. No escrow. | D-20 |
| Q3 | On-demand files in v1? | No. Full sync + selective sync in v1. On-demand (Phase 7) after v1.0. | D-16 |
| Q4 | Meaning of multi-cloud | (c): per-deployment choice + per-account placement + optional cross-cloud replication with read failover. AWS S3/S3-compatible, Azure Blob and GCS all in v1. | D-21 |
| Q5 | Sharing or web client in v1? | No. Single-user multi-device. Keys designed for sharing later. | D-22 |
| Q6 | Control-plane hosting | Azure UK South: Container Apps + Azure Database for PostgreSQL Flexible Server. | D-23 |
| Q7 | Scale targets | Design and load-test for 10k accounts, 1M files per account, 100 TB total. | D-25 |
| Q8 | Signing identities | Yes to both: Apple Developer Program + Azure Trusted Signing (action A3). | D-25 |
| Q9 | Minimum OS / architectures | macOS 14+ (Apple Silicon + Intel). Windows 11 and Windows 10 22H2 (x64 + arm64). Checked against .NET 10 support in F-0.3. | D-25 |
| Q10 | How Claude works | On GitHub: branches + PRs to `JonathanFarina/data-synx`, CI builds macOS and Windows, Jon merges. | D-24 |
| Q11 | Retention | 30 days of version history and trash, configurable per tier. | D-25 |
| Q12 | Largest file | No design limit. 50 GB tested nightly, 500 GB tested before each release. | D-25 |
| Q13 | CI cost policy | macOS/Windows jobs on PRs touching client or OS-specific code, plus nightly. Linux on everything. | D-25 |
| Q14 | Build tool access | Resolved: NuGet, .NET downloads, MCR and Docker Hub are reachable from Claude's workspace (checked 2026-11-05). | — |
| Q15 | Stack | C#/.NET 10 + Avalonia + small Swift Finder extension. | D-02, D-03 |
| Q16 | Postgres instead of Mongo | Yes. | D-10 |
| Q18 | History rewrite after rotation | Yes, once Jon confirms rotation (action A1). | D-24 |
| Q19 | Email provider | Azure Communication Services, behind `IEmailSender`. | D-23 |
| Q20 | Branding | Claude proposes a design system in F-6.1 for Jon's approval. | D-25 |
