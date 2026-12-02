#!/usr/bin/env python3
"""Writes DataSynx-Server-<version>.tar.gz (D-75): the server's install files for one release, so installing needs no
clone or build. It holds datasynx-server-<version>/compose (deploy/compose, with VERSION naming the release's images on
ghcr.io) and datasynx-server-<version>/helm/datasynx (the chart, with that version as its default image tag). Local
state (.env, secrets.env, storage/, backups/) and compose.build.yaml (it builds from a checkout) are left out.

    python3 -I packaging/server/make-server-bundle.py <version> <output folder>
"""
import io
import os
import re
import sys
import tarfile

LEFT_OUT = {".env", "secrets.env", "storage", "backups", "compose.build.yaml", ".DS_Store"}


def main() -> None:
    if len(sys.argv) != 3 or not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", sys.argv[1]):
        sys.exit("usage: make-server-bundle.py <version like 1.2.3> <output folder>")
    version, out = sys.argv[1], sys.argv[2]
    root = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
    top = f"datasynx-server-{version}"
    os.makedirs(out, exist_ok=True)
    path = os.path.join(out, f"DataSynx-Server-{version}.tar.gz")

    with tarfile.open(path, "w:gz", format=tarfile.PAX_FORMAT) as tar:
        def add_bytes(name: str, data: bytes, mode: int) -> None:
            info = tarfile.TarInfo(f"{top}/{name}")
            info.size, info.mode, info.mtime = len(data), mode, 0
            tar.addfile(info, io.BytesIO(data))

        def add_tree(source: str, into: str, transform=None) -> None:
            for dirpath, dirnames, filenames in os.walk(source):
                dirnames[:] = sorted(d for d in dirnames if d not in LEFT_OUT and not d.startswith("."))
                for f in sorted(filenames):
                    if f in LEFT_OUT or f.endswith(".bak"):
                        continue
                    full = os.path.join(dirpath, f)
                    rel = os.path.relpath(full, source).replace(os.sep, "/")
                    with open(full, "rb") as fh:
                        data = fh.read()
                    if transform:
                        data = transform(rel, data)
                    add_bytes(f"{into}/{rel}", data, 0o755 if os.access(full, os.X_OK) else 0o644)

        add_tree(os.path.join(root, "deploy", "compose"), "compose")
        add_bytes("compose/VERSION", f"{version}\n".encode(), 0o644)

        def chart(rel: str, data: bytes) -> bytes:
            if rel != "Chart.yaml":
                return data
            text = data.decode()
            text, n1 = re.subn(r"(?m)^version: .*$", f"version: {version}", text)
            text, n2 = re.subn(r"(?m)^appVersion: .*$", f'appVersion: "{version}"', text)
            if n1 != 1 or n2 != 1:
                sys.exit("Chart.yaml has no single version/appVersion line")
            return text.encode()

        add_tree(os.path.join(root, "deploy", "helm", "datasynx"), "helm/datasynx", chart)
    print(path)


if __name__ == "__main__":
    main()
