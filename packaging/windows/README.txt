DataSynx for Windows
====================

End-to-end encrypted file sync: your files are encrypted on this computer before they leave it.

Installing: run DataSynx-Client-<version>-windows-<arch>-Setup.exe. It installs for you alone (no administrator
rights) and adds DataSynx to the Start menu. This build isn't code-signed yet, so Windows may show "Windows protected
your PC": choose "More info", then "Run anyway". Where Smart App Control is on, unsigned apps can't run at all.

The zip runs without installing: unpack it and run DataSynx.exe.

DataSynx keeps a small background program, agent\datasynx-agent.exe, which does the syncing and keeps going when the
window is closed. Uninstalling (Settings > Apps) removes DataSynx and what it registered, but never your DataSynx
folder or your account's data on this computer.

Help and source: https://github.com/JonathanFarina/data-synx
