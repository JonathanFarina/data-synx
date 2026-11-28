#!/usr/bin/env python3
"""One version's release notes from CHANGELOG.md (F-8.13): what the update window shows and the GitHub release says.

    packaging/release-notes.py <version>          the section's Markdown (for `gh release create --notes-file`)
    packaging/release-notes.py <version> --html   the same as a small HTML page (the appcast's <description>)

The section is the one headed `## <version>` (optionally `## v<version>`, and anything after it, such as a date), up to
the next `## ` heading. DSX_RELEASE_NOTES names another Markdown file to use whole instead (the update test's notes).
A version without notes is an error: every release says what changed.

The Markdown is the small part of it a changelog needs: `### ` headings, `- ` lists (continued by indented lines),
paragraphs, **bold**, *italic*, `code` and [links](https://…). Everything else is escaped as text.
"""
import html
import os
import re
import sys


def section(changelog: str, version: str) -> str:
    heading = re.compile(r"^## v?" + re.escape(version) + r"(?![0-9.])")
    lines, inside = [], False
    for line in changelog.splitlines():
        if line.startswith("## "):
            if inside:
                break
            inside = bool(heading.match(line))
            continue
        if inside:
            lines.append(line)
    return "\n".join(lines).strip()


def inline(text: str) -> str:
    out, pos = [], 0
    # Code first, so nothing inside it is read as Markdown.
    for match in re.finditer(r"`([^`]+)`", text):
        out.append(spans(text[pos:match.start()]))
        out.append("<code>" + html.escape(match.group(1)) + "</code>")
        pos = match.end()
    out.append(spans(text[pos:]))
    return "".join(out)


def spans(text: str) -> str:
    text = html.escape(text, quote=True)
    text = re.sub(r"\[([^\]]+)\]\((https?://[^)\s]+)\)", r'<a href="\2">\1</a>', text)
    text = re.sub(r"\*\*(.+?)\*\*", r"<strong>\1</strong>", text)
    text = re.sub(r"(?<![\w*])\*(?!\s)(.+?)(?<!\s)\*(?![\w*])", r"<em>\1</em>", text)
    return text


def to_html(markdown: str) -> str:
    body, paragraph, items = [], [], []

    def flush():
        if paragraph:
            body.append("<p>" + inline(" ".join(paragraph)) + "</p>")
            paragraph.clear()
        if items:
            body.append("<ul>" + "".join("<li>" + inline(" ".join(i)) + "</li>" for i in items) + "</ul>")
            items.clear()

    for raw in markdown.splitlines():
        line = raw.rstrip()
        if not line.strip():
            flush()
        elif m := re.match(r"^#{3,6} +(.*)$", line):
            flush()
            body.append("<h3>" + inline(m.group(1)) + "</h3>")
        elif m := re.match(r"^[-*] +(.*)$", line):
            if paragraph:
                flush()
            items.append([m.group(1).strip()])
        elif items and raw[:1] in (" ", "\t"):
            items[-1].append(line.strip())
        else:
            if items:
                flush()
            paragraph.append(line.strip())
    flush()
    style = (
        ":root{color-scheme:light dark}"
        "body{font:13px -apple-system,system-ui,sans-serif;line-height:1.45;margin:0 4px}"
        "h3{font-size:13px;margin:12px 0 4px}ul{margin:4px 0;padding-left:18px}li{margin:2px 0}"
        "p{margin:6px 0}code{font:12px ui-monospace,SFMono-Regular,Menlo,monospace}a{color:-apple-system-control-accent}"
    )
    return '<!doctype html><meta charset="utf-8"><style>' + style + "</style>" + "".join(body)


def main() -> int:
    args = sys.argv[1:]
    as_html = "--html" in args
    args = [a for a in args if a != "--html"]
    if len(args) != 1 or not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", args[0]):
        print("usage: release-notes.py <version, e.g. 1.2.3> [--html]", file=sys.stderr)
        return 2
    version = args[0]
    override = os.environ.get("DSX_RELEASE_NOTES")
    if override:
        with open(override, encoding="utf-8") as f:
            notes = f.read().strip()
        source = override
    else:
        source = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "CHANGELOG.md")
        with open(source, encoding="utf-8") as f:
            notes = section(f.read(), version)
    if not notes:
        print(f"No release notes for {version}: add a '## {version}' section to CHANGELOG.md.", file=sys.stderr)
        return 1
    if as_html:
        page = to_html(notes)
        if "]]>" in page:  # it goes inside CDATA in the appcast
            print(f"The notes in {source} contain ']]>', which can't go in the update feed.", file=sys.stderr)
            return 1
        print(page)
    else:
        print(notes)
    return 0


if __name__ == "__main__":
    sys.exit(main())
