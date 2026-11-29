DataSynx for Linux
==================

Run ./datasynx in this folder. The first time, it adds DataSynx to your desktop's menus and makes it the handler for
datasynx: links; if you move the folder, the next start updates both. Signing in and choosing a folder happen in the
app. Its background service is agent/datasynx-agent (`agent/datasynx-agent --help` lists its commands).

Needs a desktop Linux that .NET 10 supports (glibc, not musl), with libicu and fontconfig, and X11 or XWayland. The
tray icon needs a StatusNotifierItem host; on GNOME, that's the AppIndicator extension (Ubuntu ships it).

To remove DataSynx: quit it, delete this folder, and delete ~/.local/share/applications/com.datasynx.app.desktop and
~/.config/autostart/com.datasynx.*.desktop. Your synced files and the agent's data (~/.local/share/DataSynx) stay.
