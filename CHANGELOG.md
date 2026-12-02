# What's new in DataSynx

Each release has a section here, headed `## <version> — <date>`. It's what the update window shows and what the
GitHub release says (`packaging/release-notes.py`); a release can't be built without one. Write it for the people who
use DataSynx: what they'll notice, not how it was done.

## 0.9.8 — 2026-12-02

### Windows
- DataSynx for Windows: an installer (no administrator rights needed) and a zip, for x64 and ARM computers. It isn't
  code-signed yet, so Windows asks you to confirm before the first run.
- It starts at login if you choose, opens `datasynx:` links, and pauses on battery or on a metered connection if you
  ask it to, like the Mac and Linux apps.

## 0.9.7 — 2026-12-02

### New look
- A new app icon: a cloud with sync arrows, on deep blue.

### Downloads
- The desktop apps are now named `DataSynx-Client-…`, and Linux has them too: an AppImage and a tarball for x64 and
  arm64.
- Running your own server no longer means building it: each release has the server's install files
  (`DataSynx-Server-…`), and its ready-made images are on GitHub's container registry.

## 0.9.6 — 2026-11-28

Nothing new beyond 0.9.5: this release is the first one DataSynx installs by itself, to check that updating works.

## 0.9.5 — 2026-11-28

### Updates
- DataSynx now keeps itself up to date. It checks once a day, or whenever you choose **Check for Updates…** in its
  menu, and installs a new version when you quit or when you say so.
- Settings › General has an **Updates** section: check automatically, download and install automatically, and when it
  last checked.
- Only updates signed by DataSynx are installed.
- After an update, the background sync process restarts on the new version by itself.
