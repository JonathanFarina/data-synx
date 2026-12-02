# Desktop Clients (macOS & Windows)

## 1. Process model

```mermaid
flowchart LR
  UI["DataSynx.app (SwiftUI, macOS, D-66)<br/>DataSynx.Desktop (Avalonia, Linux/Windows)"] <-- "gRPC over Unix domain socket<br/>(macOS, Linux) / named pipe (Windows)" --> AG["DataSynx.Agent<br/>(headless sync process)"]
  EXT["Finder Sync ext (Swift) /<br/>Explorer integration"] <-- "badges file / datasynx: links (D-64)" --> AG
```

- **The agent is headless and owns all state.** It runs per user and starts at login: `SMAppService` login item / LaunchAgent on macOS, a per-user startup entry on Windows. The UI can crash, restart or close without affecting sync.
- The local IPC endpoint is accessible **only to the same OS user**. That means socket file permissions `0600` on macOS and a pipe ACL for the current SID on Windows. It is also authenticated with a per-start random token in a 0600 file in the agent's 0700 data folder (D-61; the keychain held it until Phase 8).
- **As built (F-5.12):**
  - **Contract:** `datasynx.agent.v1.AgentService` (in `DataSynx.Protocol`).
  - **Server:** `IpcEndpoint` in the agent: Kestrel on `agent.sock` in the agent's data folder (folder 0700, socket 0600) or the pipe `datasynx-agent-<SID>` (ACL for that SID only).
  - **Token:** in `x-dsx-agent-token`, a fresh 32 random bytes at each start, written to `agent-ipc-token` (0600) beside the socket and deleted at stop (D-61).
  - **`AgentControl`:** what the API shows; the sync engine publishes to it and asks it for the mass-delete decision. It holds the state-database lock the engine shares.
- **As built (F-5.14), the headless agent:** `datasynx-agent signin | run | status | signout`.
  - **Sign-in:** password and MFA code come from the terminal. The password is stretched on the device, a new device key pair is registered with a signed proof, the account keys are unlocked, the device name is sealed (D-50), and the session is saved by `SessionStore`.
  - **Run:** loads the session, unlocks the keys from the OS secret store, and refreshes the access token ahead of expiry with a device-signed proof, saving each new single-use refresh token at once. It runs the sync engine on the folder with the local API beside it. A refused refresh means signed out.
  - **Data folder:** the user's application-data folder (`~/Library/Application Support/DataSynx`, `%LOCALAPPDATA%\DataSynx`) holds `session.json`, `state-<account>.db` and the socket.
  - **Platforms:** device secrets are kept only where the OS protects them (G1.6): the macOS Keychain, Windows DPAPI, or on Linux the Secret Service keyring through libsecret (F-5.16, D-53). A Linux machine without a Secret Service can't sign in.
- **As built (F-8.2), the background agent (D-61):** `datasynx-agent serve`, started at login, one per data folder (an exclusive lock on `agent.lock`).
  - **Signed out:** the local API is up and serves the onboarding calls: `SignUp` (the recovery key returned once and kept until `ConfirmRecoveryKey` checks three of its words), `VerifyEmail`, `SignIn` (with MFA, it returns `mfa_required` and waits up to five minutes for `CompleteSignIn`), `ChooseFolder` and `SignOut`. Sync calls answer `FAILED_PRECONDITION`; the status is `SIGNED_OUT`.
  - **Settings:** `settings.json` in the data folder keeps the server, the folder and whether the first selective sync was made. Nothing secret.
  - **First run:** once signed in with a folder, the session starts but holds off syncing: `ListRemoteFolders` (fetched fresh) and `SetExcluded` make the first selection, then `StartSync` begins.
  - **`AgentSupervisor`:** what the API serves at each moment. `WatchStatus` follows the session across sign-in and sign-out. If the session can't start (the folder is missing, the server can't be reached), the status is `ERROR` with the reason, and it tries again every 30 seconds or at the next change.
  - **Signing out:** ends the session on the server (a fresh access token is fetched if not syncing), forgets it here, stops syncing and goes back to waiting. The folder's files stay.
- **As built (F-8.1–F-8.3), the app (`DataSynx.Desktop`):** references only `DataSynx.Protocol` (G3.5).
  - **Connection:** `AgentConnection` dials `agent.sock` in the agent's data folder and sends the token from `agent-ipc-token`, read again for each call so an agent restart is picked up. If the agent doesn't answer, `AgentLauncher` starts `datasynx-agent serve` (from `DATASYNX_AGENT`, or beside the app).
  - **Screens:** MVVM (CommunityToolkit.Mvvm). Onboarding until syncing has started, then the status page (state, transfers with speed and time left, notices, recent activity, open folder, pause, sign out). Signing out anywhere returns to onboarding.
  - **Tray / menu bar:** `TrayMenu` builds the menu from the same view models, and the icon follows the state (ok, busy, paused, offline, attention).
  - **Design system:** `Styles/Theme.axaml`, with light and dark colour tokens, type sizes, spacing and a few control classes. Screens use the tokens, never raw colours.
  - **Tests:** `DataSynx.Desktop.Tests` runs the real views headless against a fake agent through the real gRPC client, with a wire test against the agent's real local API.
- **As built (F-8.4), preferences:** kept by the background agent in `settings.json` and set from the app as a whole.
  - **Applied at once:** bandwidth limits; pausing on battery or a metered connection (checked every 30 seconds; the status carries the reason, and the user's own pause is kept apart from it).
  - **Applied by restarting the session:** ignore patterns (on top of the built-in ones) and the proxy (`system`, `none`, or `manual` with an http(s) address).
  - **Start at login:** `~/Library/LaunchAgents/com.datasynx.agent.plist` and `com.datasynx.app.plist` on macOS, `~/.config/autostart/com.datasynx.*.desktop` on Linux. The app starts with `--background`. Run at load, not kept alive, so quitting is respected.
  - **Moving the folder:** syncing stops, the folder is renamed into place (the same disk only, so file identities and the state database stay valid), then syncing restarts there.
  - **Devices:** names are opened and sealed on the device (D-50). This device can't revoke itself; it signs out.
- **As built (F-8.5), history and trash:**
  - **Restoring a version:** the agent downloads it (checked against its sealed manifest like any download) into a temporary file in the same folder. It then replaces the file if the file still matches both its last scan and what last synced; otherwise it goes beside it as `name (restored YYYY-MM-DD HHmm).ext`. The upload that follows reuses the stored chunks.
  - **The account's trash:** listed with names opened under each parent folder's key. Restored with `Undelete` under the old folder and name; a taken name or a deleted folder is reported, not worked around. Deleting for good uses `PurgeFromTrash`.
- **As built (F-8.6), security:**
  - **Password and recovery key:** both are changed on the device. The agent derives the current keys from the password (checked by the server against the current auth key), re-wraps the account key, and sends only the new wraps with the key-material version it saw; another device's change in between is refused, not overwritten.
  - **Approving a device:** the new device shows a phrase from its own keys; the approving device computes the same phrase from the request and seals the account key to that device's X25519 key only after the user says they match. The new device polls with a signed proof and opens the sealed key itself.
  - **Contacts:** the safety number is computed from both accounts' pinned identity keys; "they match" is recorded only on this device.
- **As built (F-8.7), links and sharing in the app:**
  - **Link secrets on the device:** the agent makes each link's secret and keeps its URL fragment in the OS secret store (`link-<id>`), with the IDs in `links.json` beside the session so signing out removes them all. The address is `<open_address>/l/<id>#<secret>`, where the server names its web host. Links made on another device are listed without an address.
  - **App links:** `datasynx:` URLs name a page (`shares`, `share`, `link`, `history`, with a `path`). Anything else is ignored. A link that arrives before setup is finished waits for the status page.
- **As built (F-6.5), shares in the agent (D-57):** `datasynx-agent shares | accept --share <id> [--name <folder>] | decline --share <id> | trust-keys --share <id>`, through the local API of the running agent.
  - **Accepting:** the granter's keys are checked against this device's pins and the grant against those keys. Then the share is placed in `Shared with me` (its name sealed under that folder's keys like any other) through the server's `AcceptShare`.
  - **Syncing (`ShareMounts`):** one more engine per mount, through the share, with its state in `shares/<share>.db` in the data folder. They are checked after every round of the user's own engine and every 30 seconds. A share that ended, changed role or moved stops or restarts its engine, and the user sees a notice in `status`.
  - **Viewer mounts:** files are read-only on disk. Edits and new files are copied to `<mount> (my changes)` in the user's own tree, and the share's version comes back.
  - **Authors (`GrantAuthors`):** every version by another account, in the user's own tree or a share, must be signed by its author's pinned key and covered by a chain of verified Editor grants from the owner (`EditRights`).
  - **Invites (`InviteCompleter`):** the owner's agent seals and completes an invite once its recipient has signed up.
- **About 95% of the code is shared .NET.** Platform-specific code sits behind small interfaces: `IFileSystemWatcher`, `IFileIdentity`, `ISecretStore`, `IPowerAndNetworkState`, `ILoginItem`, `IShellIntegration`.

- **As built (F-8.18, D-66), the native macOS app (`native/macos`):** SwiftUI, macOS 15 or later. It replaces the Avalonia app on macOS and talks to the same local API in the same way, so the agent didn't change. The only exception is that it now stops on SIGTERM.
  - **`DataSynxKit`** (a Swift package) has two parts. `DataSynxAgentAPI` is the generated Swift for `datasynx.agent.v1`: `generate-protos.sh`, committed, with a `--check` in CI. `DataSynxKit` holds `AgentConnection` (grpc-swift 2 over `agent.sock`, the token re-read for every call, `:authority` sent as `localhost` like the Avalonia client), `AgentLauncher`, and screen models with no SwiftUI in them: `AppModel`, `StatusModel`, `OnboardingModel`, `SharingModel`, `ProblemsModel`, `HistoryModel`, `SecurityModel` and `SettingsModel`.
  - **The app** is `DataSynx.xcodeproj`, made from `project.yml` by XcodeGen; both are committed. It has three parts:
    - a `MenuBarExtra` panel;
    - the main window: onboarding until syncing has started, then a sidebar with Overview, Sharing, Problems, History & Trash and Security, and segmented tabs in the toolbar inside each section;
    - a `Settings` scene with General, Account, Devices, Sync and Network tabs, whose changes apply at once.
  - **Links and login:** `datasynx:` links arrive through the app delegate, so they work with no window open. `--background` suppresses the window at login. The app sets `app_path` so the agent's LaunchAgent starts it.
  - **The Finder extension** is a target in the same project.
  - **Crash reports (F-8.14):** macOS's own crash reports for the app (`~/Library/Logs/DiagnosticReports/DataSynx-*.ips`) become reports in the agent's format, with type names and code locations only. That catches Swift traps too.
  - **Running from Xcode:** the scheme builds the agent into `artifacts/dev-agent` and points `DATASYNX_AGENT` at it. `DATASYNX_DATA` points the app at a scratch agent instead of your own. Debug builds with `DATASYNX_SNAPSHOTS=<folder>` picture every screen as PNGs and then quit.
  - **Tests (`native/macos/test.sh`):**
    - model tests against a fake agent served on a real Unix socket, which checks the token as the agent does;
    - wire tests against the real `datasynx-agent serve`;
    - an end-to-end first run against `make server` (sign-up, recovery key, email from Mailpit, folder, sync, history, link, trash, settings), which runs when `DATASYNX_E2E_SERVER` is set;
    - the badge rules and a Release build.

- **As built (F-8.20, D-66), the Avalonia app on Linux (and Windows, later)** has the macOS app's layout, to the approved Linux & Windows mockup:
  - **Main window:** a sidebar (Overview, Sharing, Problems, History & trash, Security) with badges (`ShellViewModel`), and the selected section beside it. Each section has an underlined tab strip under its title. Problems and History & trash are two views over one `ProblemsViewModel`.
  - **Dialogs:** Share folder, New link, Change password and New recovery key are centred dialogs over the section. A new recovery key can't be dismissed until the user confirms writing it down.
  - **Settings** have their own window (`SettingsWindow`) with General, Account, Devices, Sync and Network tabs. Changes apply as they're made: switches and choices at once, text boxes when the user leaves them or presses Enter. Speed limits are in MB/s, as on the Mac. A change the agent refuses puts the controls back as the agent has them. Signing out asks twice.
  - **Tray:** what the Mac panel shows, as a native menu, because the platforms' tray hosts only take menus. That is the status, the transfers, what needs the user (opening that section), recent files, Open folder, Pause or resume, Open DataSynx, Settings and Quit.
  - **Look:** neutral styling in `Styles/Theme.axaml` (Inter, falling back to Segoe UI, Noto Sans or Cantarell; light and dark tokens). On Windows the app draws its title row, keeping the system caption buttons; Linux keeps the desktop's own title bar.
  - **Tests:** the headless view tests drive the new structure. With `DATASYNX_SNAPSHOTS=<folder>`, `SnapshotTests` render every screen to PNG through Skia.

## 2. UI scope (the native macOS app, and the Avalonia app on Linux and Windows)

| Area | Features |
|---|---|
| Onboarding | Create account, log in (+ MFA), **recovery key display and confirmation** (must re-enter 3 random words), choose sync folder location, selective sync on first run; signing in to an account waiting to be deleted offers **Keep My Account** or Continue Deleting (F-3.9) |
| Tray / menu bar | Status (up to date, syncing *n* files, paused, offline, error), current transfers with speed and ETA, pause/resume, open folder, recent activity |
| Preferences | Account and devices (rename, revoke), **delete the account** (what happens and a box to tick, then the password and code; 7 days to change your mind, F-3.9), sync folder move, selective sync, bandwidth limits, metered/battery pausing, start at login, ignore patterns, proxy settings |
| Problems | Conflicts list, "can't sync" items (illegal names, permissions, symlinks) with explanations |
| Sharing | Share dialog (invite by email, Viewer/Editor, can re-share, expiry), create and manage public links (expiry, password, download-only, access log), incoming invitations, *Shared with me* (a folder whose owner is deleting their account shows as paused, with the date it ends), contact key fingerprints and key-change warnings, open DataSynx links natively |
| History | Per-file version history and restore; Trash browser and restore |
| Security | Change password, view/regenerate recovery key (requires password), approve new device |

The design language follows each OS's conventions (menu-bar extra on macOS, notification-area icon on Windows) with light and dark themes.

## 3. macOS specifics

- **Targets:** Apple Silicon and Intel (separate arm64/x64 builds). Minimum **macOS 15 Sequoia** (D-66, which amends D-25's macOS 14).
- **Sync folder:** `~/DataSynx` by default (user-movable). No Full Disk Access is needed.
- **Keychain** stores the AMK, device private keys and refresh token, using `ThisDeviceOnly` accessibility.
- **Finder Sync extension** (Swift, built with Xcode): status badges (synced / syncing / error / excluded) and a context menu (Share…, Copy link, View version history, Show in DataSynx, Exclude from sync). It talks to the agent over local IPC.
- **As built (F-8.9, D-64):** no IPC. The agent writes `badges.json` (its state, plus the paths syncing and the paths needing the user) into `~/Library/Application Support/DataSynx/Finder/` (D-67; the app group's container is refused to the agent by macOS), which the sandboxed extension can read. Badges are up to date, syncing, needs attention, and not syncing right now. A folder takes the badge of anything inside it, and a share mount takes its mount's state. The menu items (Share with DataSynx…, Make a DataSynx link…, Version history…) open `datasynx:` links in the app. The extension is built with `swiftc` by make-app.sh (no Xcode project), sandboxed with only the app group; the agent is signed into the same group.
- **Share extension (F-8.21):** DataSynx in Finder's Share sheet for one file or folder. It opens `datasynx://share?path=…` in the app and closes, so the sharing happens in the app as with the Finder menu. Sandboxed with no other entitlement.
- **Packaging:** `.app` bundle → signed with a Developer ID → **notarised** → DMG. Auto-update via **Sparkle** (D-68; Velopack on Windows and Linux): each release carries `appcast-arm64.xml` and `appcast-x64.xml`, EdDSA-signed, and the app reads the copy on the latest published GitHub release. After an update, the app restarts the older agent it finds running (`Shutdown`). The update window shows that version's notes from `CHANGELOG.md`, carried in the feed as HTML (`packaging/release-notes.py`); the same text is the GitHub release's notes, and a release can't be built without it.
- **As built (F-8.8):** `packaging/macos/make-app.sh` puts the app and the agent (both self-contained) in `Contents/MacOS`, the agent as `datasynx-agent`. `LSUIElement` keeps it in the menu bar, and `CFBundleURLTypes` registers `datasynx:`. Metered connections come from Network.framework's path monitor (expensive or constrained), read through its C API with a hand-built global block, so no Swift helper ships.
- Requires an **Apple Developer Program** membership for signing and notarisation. Jon is getting this before F-8.12 (D-25).

## 4. Windows specifics

- **Targets:** Windows 11 and Windows 10 22H2, x64 and arm64 (D-25).
- **Sync folder:** `%USERPROFILE%\DataSynx` by default. Pinned to the Explorer navigation pane.
- **Secrets:** DPAPI (CurrentUser scope) + Windows Credential Manager.
- **Explorer integration (F-8.11, D-76):** the sync folder pinned in Explorer's navigation pane (a shell folder targeting it) and right-click items inside it (Share…, Copy link, Version history) through per-user registry verbs, under "Show more options" on Windows 11 while the app is unsigned. **No per-file status icons on Windows** (Jon): they'd need the Cloud Files API's placeholders, converting every synced file. Status shows in the app and the notification-area icon.
- **Long paths** enabled in the app manifest. `\\?\` prefixes are used internally.
- **Packaging (F-8.16, D-75):** Velopack `Setup.exe` (per-user install into `%LOCALAPPDATA%\DataSynxClient`, never `...\DataSynx`, the agent's data folder; no admin) and a portable zip, for x64 and arm64, built and checked on GitHub's Windows runners (`packaging/windows/make-windows.sh`, `check-windows.ps1`: install, the agent answers, links registered, uninstall cleans up but keeps the data). **Unsigned for now** (Jon): signing with a personal certificate (A21) is a later upgrade. Uninstalling removes the login items and the link handler, never the sync folder or the agent's data.

## 4a. Linux packages (F-8.17, D-71)

- **Two downloads per architecture (x64, arm64), unsigned:** `DataSynx-<v>-linux-<x86_64|aarch64>.AppImage` and `DataSynx-<v>-linux-<x64|arm64>.tar.gz`. Both hold the same folder: the Avalonia app (`datasynx`), its icon, a README, and the self-contained agent in `agent/` (two of its .NET libraries differ from the app's, so they can't share a folder). Built by `packaging/linux/make-linux.sh`; appimagetool and the AppImage runtime are pinned by version and SHA-256.
- **The tarball runs in place.** The first start adds the menu entry and the `datasynx:` handler (F-8.15); moving the folder is followed at the next start.
- **The AppImage** mounts itself at a new temporary folder each run and unmounts it when the app quits, so nothing lasting points inside it: the menu entry and the app's login item run the `.AppImage` file, and the agent is started (by the app, and at login) as `DataSynx.AppImage agent serve …`, which `AppRun` routes to the agent. The agent thus has a mount of its own and outlives the app. The menu entry's icon is a copy in `~/.local/share/icons/hicolor/256x256/apps/`.
- **Open files stay with the app:** before it starts another program (the agent, `xdg-open`) the app marks its descriptors close-on-exec. Otherwise the agent inherited, among others, the AppImage runtime's keep-alive pipe and kept the app's mount alive for as long as it ran.
- **Needs** a distribution .NET 10 supports (glibc), libicu, fontconfig, X11 or XWayland, FUSE for the AppImage, and a Secret Service (F-5.16). No auto-update yet (Velopack, F-8.22).
- **Proof:** `packaging/linux/check-linux.sh` runs the packages on their own architecture as a desktop would (FUSE, Xvfb, a throwaway keyring, no .NET installed): the app starts the agent through the AppImage, both entries point at the `.AppImage` file, and the agent still answers once the app has quit and its mount is gone. It runs in CI (x64), in `release.yml` (x64 and arm64 on native runners), and from a Mac in Docker (`packaging/linux/in-docker.sh`, which `release-local.sh` calls).

## 5. Updates, crash reporting, telemetry
- Velopack update channels: `stable` and `beta`. Delta updates. Signature verification before applying.
- Crash reports and telemetry are **opt-in** and contain **no file names, paths or content**. Only counts, timings, error codes and versions. They go through the same OpenTelemetry pipeline.
- **As built (F-8.14, D-63):** the agent sends them to the API's anonymous `DiagnosticsService`, which allow-lists every field and passes them into the server's telemetry. Crash reports are exception type names and `Namespace.Type.Method` frames only.

## 6. Build reality check
- macOS client builds, the Finder extension, signing and notarisation **need macOS + Xcode**. The Windows client and Explorer integration need **Windows**.
- Plan: **GitHub Actions** `macos-latest` and `windows-latest` runners build, test and package on pushes to `main` that touch client or OS-specific code, and nightly. Signing runs only on release tags, with secrets in GitHub encrypted secrets. Linux runs on everything (D-25).
- Day-to-day, core, server and agent logic is built and tested on Linux. It's the same .NET code, and the OS-specific parts are behind interfaces with real implementations tested on the matching runner.
