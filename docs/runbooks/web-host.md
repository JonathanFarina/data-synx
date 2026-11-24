# Runbook: the web host (link viewer and admin console)

`DataSynx.Web` serves two pages: the public link viewer at `/l/<id>` and the admin console at `/admin`. Their script and stylesheet are in `wwwroot`. It holds no secrets and talks to nothing. Browsers call the API directly over gRPC-Web.

## Settings
| Setting | What it is |
|---|---|
| `Web:ApiUrl` | The API's https URL (loopback http only for tests). Becomes `connect-src` and `/config.json`. |
| `Web:StorageOrigins` | The origins download tickets point at (each store's public URL), for `connect-src`. |
| API `Web:Origins` | On the **API**: the web host's origins, allowed by CORS for the link and admin services. |

## Building and publishing the files (F-7.4, D-60)
1. `cd web && npm ci && npm test`. This builds `src/DataSynx.Web/wwwroot`, adds Subresource Integrity to both pages, and writes `wwwroot/asset-hashes.json` with the SHA-256 of every file. The build is deterministic: the same commit and lockfile give the same hashes.
2. Publish `asset-hashes.json` with the release (release notes, and alongside the container image). Anyone can then compare it with `https://<web host>/asset-hashes.json` and with the files served.
3. **At startup** the host checks `wwwroot` against the manifest and refuses to start if a file is missing, changed or unlisted. To change a file, rebuild; never edit `wwwroot` by hand.

**To check a running site from a workstation:**
```sh
curl -s https://web.example.com/asset-hashes.json > served.json
diff <(jq -S . served.json) <(jq -S . published.json)
for f in $(jq -r '.files | keys[]' published.json); do
  echo "$(curl -s "https://web.example.com/$f" | sha256sum | cut -d' ' -f1)  $f"
done
```
Compare each hash with the published one. HTML pages are served at `/l/<id>` and `/admin` as well as by file name.

## Headers on every response
- **Content Security Policy:** only this origin's scripts and styles (plus `'wasm-unsafe-eval'`), calls only to the API and the stores, no framing, no forms, no base URI.
- **Other headers:** `Referrer-Policy: no-referrer`, `X-Content-Type-Options: nosniff`, `Cross-Origin-Opener-Policy` and `Cross-Origin-Resource-Policy: same-origin`, and `Strict-Transport-Security` over https.
- **TLS:** terminate it in front of the host and pass the scheme on, so HSTS is sent.

## Abuse reports on links
- **Reporting:** the viewer's "Report this link" sends the link's ID, a category and the reporter's words (`LinkService.ReportLink`), never the secret. It's limited to 10 an hour per network and 50 an hour per link.
- **Handling:** reports appear under **Links** in the admin console. An operator either takes the link down (it stops opening at once and its sessions end) or dismisses the reports. Either way it's audited, and it resolves every open report on that link. A takedown by URL or ID resolves them too.
- **What admins can't see:** the content. If a report needs it judged, ask the reporter for the link through a channel you trust, and open it in an isolated browser.
