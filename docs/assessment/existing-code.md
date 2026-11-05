# Assessment of the Existing Code Base (2020–2022)

Reviewed 2026-11-04 on branch `init` (HEAD `004f258`), plus `origin/master`.

## TL;DR
**Recommendation: start a clean implementation and preserve the old code only in git history (branch `legacy-2022`).** Around 5,600 lines of C# across server prototypes and a Xamarin.Mac client. The *concepts* carry forward: journal + blocks, account tiers, cloud adapters, the `DataSynx.Protocol` naming. The *code* doesn't meet the security, performance or reliability bar for this plan, and several parts don't compile.

## 🔴 Urgent: committed credentials (action needed by Jon)

The following secrets are in **pushed** git history on GitHub (`JonathanFarina/data-synx`). The repo looks private (unauthenticated access returns 404), but they must be treated as compromised and **rotated regardless**. Removing them from the files does not remove them from history.

| Secret | Where | Branches | Action |
|---|---|---|---|
| AWS IAM access key + secret (hard-coded) | `src/Other/server/Data/CloudStorage/AmazonCloudStorage.cs` (and `DataSynx_Server/...` on master) | `origin/master` (since first commit, 2020), `origin/init` | **Deactivate and delete the key in IAM**; check CloudTrail for use |
| Azure Storage account key (connection string) | `Old/DataSynx_Server/appsettings.json`, `DataSynx_Server/appsettings.json` | `origin/init`, `origin/master` | **Rotate both storage account keys** in the Azure portal |
| OpenSSH private key for `azureuser@51.143.220.178` | `src/azureuser@51.143.220.178` | `origin/init` | Remove the public key from the VM's `authorized_keys` (or decommission the VM) |
| MongoDB root credentials (placeholder-looking) | `docker-compose.yml` | both | Replace with env/secret in the new stack |

Then (F-0.1): rewrite history to purge them (`git filter-repo`), force-push, and add gitleaks scanning to CI and a pre-commit hook.

**✅ Done 2026-11-05.** Jon rotated the credentials. The history of all branches was rewritten to remove the SSH key, `chromedriver`, all `bin/`/`obj/`/`.vs/`/`packages/`/`xcuserdata/` build output and `.DS_Store`, and to redact the AWS and Azure secrets (57 MB → 0.6 MB). A gitleaks scan of every commit on every branch is clean. **Caveat:** GitHub keeps a read-only `refs/pull/1/head` for closed PR #1 that still references pre-purge commits. Only GitHub Support can remove it (action A6). Low risk, since the keys are rotated.

A macOS `chromedriver` binary and `.vs`/`bin`/`obj` folders are also committed. They'll be removed.

## Component-by-component

| Area | What exists | Verdict |
|---|---|---|
| `DataSynx.Common/Cryptography/Crypto.cs` | TripleDES in **ECB mode**, key = SHA-256 of a salt (32 bytes, which is invalid for 3DES, so it throws at runtime), ciphertext round-tripped through a UTF-8 string (lossy, corrupts data). A non-cryptographic `System.Random` is used to generate "facts". | ❌ Insecure and broken. Replace entirely (see encryption.md). |
| `DataSynx.Auth` | Token cache and "fact" scheme. `AuthService.cs` contains incomplete statements (`storage.`) and **doesn't compile**. Password "decryption" on the server contradicts zero-knowledge. | ❌ Replace. |
| `DataSynx.JournalServer/JournalEngine.cs` | Per-file journal of **fixed-position** 4 MB blocks; conflicts resolved by *newest timestamp wins*; an "our version is newer" branch silently ignores the client. `Authorise` returns `true`. | ❌ The concept (journal + block hashes) is sound and evolves into the namespace/journal design. The logic loses data under clock skew, and fixed blocks defeat de-dup after inserts. |
| `DataSynx.BlockServer` | Template only (`BlockEngine` is 48 lines). The connection handler is duplicated from the Journal server. | ❌ Superseded by direct-to-cloud transfer tickets. |
| `DataSynx.Common/Communication` + `Protocol.V1` | Custom TCP socket protocol, 1 KB buffers, JSON-serialised commands, a hand-rolled handshake. No framing or versioning strategy evident. | ❌ Replace with gRPC/HTTP/2. Keep the `DataSynx.Protocol` name. |
| `src/Other/server` (ASP.NET) | `ICloudStorage` with AWS / Azure / GCS adapters, SignalR notification hub. | 🟡 Useful as a reference for the SDK calls. The interface is too thin (no tickets, ranges, checksums) and the adapters hard-code credentials. Rewritten as `IBlobStore` providers. |
| `src/client/DataSynx - Mac` | **Xamarin.Mac** (end of support: May 2024), FSEvents watcher, a 4 MB fixed chunker that buffers whole chunks per file in a dictionary, no upload path. | ❌ Platform is dead. FSEvents usage informs the new watcher. |
| `Old/` | Earlier Xamarin client and Finder Sync extension (C#). Untracked in places. | ❌ Archive. Badge icons may be reused as design input. |
| Models (`Account`, `AccountTier`, `AccountType`) | Simple POCOs | ✅ Tier concept carries into quotas. |
| Build (`make.py`, `docker-compose.yml`, `dockerImages/mongo`) | Paths don't match the folder layout (`src/Wckdrzr.DataSynx.JournalServer/JournalSerer`). Namespaces are inconsistent (`DataSynx.*` vs `Wckdrzr.DataSynx.*`). | ❌ Replace with a fresh compose + CI. |
| Target frameworks | net5.0 / net6.0 (both out of support), Xamarin.Mac v2.0 | ❌ Move to .NET 10 LTS. |
| Tests | None | ❌ |

## What carries forward
- Product name, `DataSynx.*` project naming, with the `Wckdrzr` company name kept in assembly metadata and bundle IDs, not namespaces (D-17).
- The journal + content-hash concept (evolved into the namespace/journal and content-defined chunks).
- Account tiers → quotas.
- The multi-cloud intent (AWS / Azure / GCS) → `IBlobStore` providers.
- Status badge artwork from `Old/DataSynx_FinderExtension/Resources` (as a design reference).

## Handling of the old code (F-0.2)
1. ✅ Branch `legacy-2022` points at the purged `init` HEAD. Tags can't be pushed from Claude's environment (D-32); Jon may convert it to a tag.
2. ✅ New `main` with fresh history containing only `/docs`, `CLAUDE.md`, `.gitignore`, `.editorconfig` and secret scanning. The new solution follows in F-0.3.
3. ✅ None of the legacy files are on `main`. They remain reachable on `legacy-2022` (and on `init`/`master` until Jon decides whether to delete those, action A7).
