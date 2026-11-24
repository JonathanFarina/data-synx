// The link viewer page (F-7.2): password prompt, folder browsing, previews and downloads. All decryption happens here;
// the server sees only LinkAuth, a link session and which ranges are fetched.
import { FormatError } from "../formats/bytes.js";
import { RpcError } from "../rpc/grpcweb.js";
import { type Entry, LinkViewer, parseLinkUrl, type PasswordNeeded } from "./link.js";
import { save } from "./save.js";
import { type ZipEntry, zipStream } from "./zip.js";

/** Previews are decrypted into memory, so only up to this size; anything larger is download-only. */
const PreviewLimit = 300 * 1024 * 1024;
const TextLimit = 2 * 1024 * 1024;

const kinds: Record<string, [string, "image" | "video" | "audio" | "pdf" | "text"]> = {
  png: ["image/png", "image"], jpg: ["image/jpeg", "image"], jpeg: ["image/jpeg", "image"], gif: ["image/gif", "image"], webp: ["image/webp", "image"], avif: ["image/avif", "image"], bmp: ["image/bmp", "image"],
  mp4: ["video/mp4", "video"], m4v: ["video/mp4", "video"], webm: ["video/webm", "video"], mov: ["video/quicktime", "video"],
  mp3: ["audio/mpeg", "audio"], m4a: ["audio/mp4", "audio"], wav: ["audio/wav", "audio"], ogg: ["audio/ogg", "audio"], flac: ["audio/flac", "audio"], opus: ["audio/ogg", "audio"],
  pdf: ["application/pdf", "pdf"],
  txt: ["text/plain", "text"], md: ["text/plain", "text"], csv: ["text/plain", "text"], json: ["text/plain", "text"], log: ["text/plain", "text"], xml: ["text/plain", "text"], yaml: ["text/plain", "text"], yml: ["text/plain", "text"],
};

export function previewKind(name: string): [string, "image" | "video" | "audio" | "pdf" | "text"] | null {
  const ext = name.toLowerCase().split(".").pop() ?? "";
  return name.includes(".") ? kinds[ext] ?? null : null;
}

export function formatSize(n: number): string {
  const units = ["bytes", "KB", "MB", "GB", "TB"];
  let i = 0;
  let v = n;
  while (v >= 1000 && i < units.length - 1) {
    v /= 1000;
    i++;
  }
  return i === 0 ? `${n} ${n === 1 ? "byte" : "bytes"}` : `${v.toFixed(v < 10 ? 1 : 0)} ${units[i]}`;
}

function el<K extends keyof HTMLElementTagNameMap>(tag: K, props: Partial<HTMLElementTagNameMap[K]> & { class?: string } = {}, ...children: (Node | string)[]): HTMLElementTagNameMap[K] {
  const e = document.createElement(tag);
  const { class: cls, ...rest } = props;
  Object.assign(e, rest);
  if (cls) {
    e.className = cls;
  }
  e.append(...children);
  return e;
}

function message(e: unknown): string {
  if (e instanceof RpcError || e instanceof FormatError) {
    return e.message;
  }
  console.error(e); // unexpected: keep the detail for whoever opens the console (it never holds keys or names)
  return "Something went wrong. Reload the page to try again.";
}

class Page {
  private readonly main = document.querySelector("main")!;
  private readonly status = document.getElementById("status")!;
  private path: Entry[] = [];
  private objectUrl: string | null = null;

  constructor(private readonly viewer: LinkViewer) {}

  show(...nodes: Node[]): void {
    if (this.objectUrl) {
      URL.revokeObjectURL(this.objectUrl);
      this.objectUrl = null;
    }
    this.main.replaceChildren(...nodes);
  }

  say(text: string, error = false): void {
    this.status.textContent = text;
    this.status.className = error ? "status error" : "status";
  }

  /** The "Report this link" form under the page (F-7.4): open whether or not the link opens for this person. */
  reportForm(): void {
    const footer = document.querySelector("footer");
    if (!footer) {
      return;
    }
    const reason = el("select", { id: "report-reason", required: true },
      el("option", { value: "" }, "Choose…"),
      ...([[1, "Malware or a virus"], [2, "Phishing or a scam"], [3, "Illegal content"], [4, "Copyright infringement"], [5, "Something else"]] as const)
        .map(([v, t]) => el("option", { value: String(v) }, t)));
    const details = el("textarea", { id: "report-details", maxLength: 1000, rows: 3 });
    const outcome = el("p", { class: "muted", role: "status" });
    const form = el("form", { class: "report", hidden: true },
      el("label", { htmlFor: "report-reason" }, "What's wrong with it?"), reason,
      el("label", { htmlFor: "report-details" }, "Details (optional). Don't paste the link's address: its secret opens the files."), details,
      el("button", { type: "submit" }, "Send report"), outcome);
    const toggle = el("button", { type: "button", class: "link" }, "Report this link");
    toggle.addEventListener("click", () => {
      form.hidden = !form.hidden;
    });
    form.addEventListener("submit", (ev) => {
      ev.preventDefault();
      void (async () => {
        try {
          await this.viewer.report(Number(reason.value), details.value);
          form.replaceChildren(el("p", { role: "status" }, "Thank you. The report was sent to the people who run this service."));
        } catch (e) {
          outcome.textContent = message(e);
        }
      })();
    });
    footer.append(toggle, form);
  }

  async start(): Promise<void> {
    this.reportForm();
    this.say("Opening the link…");
    let info: PasswordNeeded | null;
    try {
      info = await this.viewer.info();
    } catch (e) {
      this.say(message(e), true);
      return;
    }
    if (info) {
      this.askPassword(info);
      return;
    }
    await this.open();
  }

  private askPassword(info: PasswordNeeded, failed = false): void {
    this.say(failed ? "That password didn't open the link." : "", failed);
    const input = el("input", { type: "password", id: "password", autocomplete: "off", required: true });
    const form = el("form", { class: "password" },
      el("h1", {}, "This link has a password"),
      el("label", { htmlFor: "password" }, "Password"),
      input,
      el("button", { type: "submit" }, "Open"));
    form.addEventListener("submit", (e) => {
      e.preventDefault();
      const password = input.value;
      this.say("Checking the password…");
      void this.open(password, info).catch((err: unknown) => {
        if (err instanceof RpcError && err.code === 5) {
          this.askPassword(info, true);
        } else {
          this.say(message(err), true);
        }
      });
    });
    this.show(form);
    input.focus();
  }

  private async open(password?: string, info?: PasswordNeeded): Promise<void> {
    const root = await this.viewer.open(password, info ?? null).catch((e: unknown) => {
      if (password !== undefined) {
        throw e;
      }
      this.say(message(e), true);
      return null;
    });
    if (!root) {
      return;
    }
    document.title = `${root.name} · DataSynx`;
    this.path = [root];
    await (root.folder ? this.folder() : this.file(root));
  }

  private crumbs(): HTMLElement {
    const nav = el("nav", { class: "crumbs", ariaLabel: "Folder path" });
    this.path.forEach((entry, i) => {
      if (i > 0) {
        nav.append(el("span", { class: "sep" }, "/"));
      }
      if (i === this.path.length - 1) {
        nav.append(el("span", { ariaCurrent: "page" }, entry.name));
      } else {
        const b = el("button", { type: "button", class: "link" }, entry.name);
        b.addEventListener("click", () => {
          this.path = this.path.slice(0, i + 1);
          void this.folder();
        });
        nav.append(b);
      }
    });
    return nav;
  }

  private async folder(): Promise<void> {
    const here = this.path[this.path.length - 1]!;
    this.say("Loading…");
    let entries: Entry[];
    try {
      entries = await this.viewer.list(here);
    } catch (e) {
      this.say(message(e), true);
      return;
    }
    this.say("");
    const zip = el("button", { type: "button" }, "Download all (.zip)");
    zip.addEventListener("click", () => void this.downloadFolder(here));
    const list = el("ul", { class: "entries" });
    for (const entry of entries) {
      const open = el("button", { type: "button", class: `entry ${entry.folder ? "folder" : "file"}` }, el("span", { class: "name" }, entry.name), el("span", { class: "size" }, entry.folder ? "Folder" : formatSize(entry.size)));
      open.addEventListener("click", () => {
        this.path.push(entry);
        void (entry.folder ? this.folder() : this.file(entry));
      });
      list.append(el("li", {}, open));
    }
    this.show(this.crumbs(), el("div", { class: "actions" }, zip), entries.length ? list : el("p", { class: "empty" }, "This folder is empty."));
  }

  private async file(entry: Entry): Promise<void> {
    const download = el("button", { type: "button" }, `Download (${formatSize(entry.size)})`);
    download.addEventListener("click", () => void this.downloadFile(entry));
    const back = el("button", { type: "button", class: "link" }, "Back to the folder");
    back.addEventListener("click", () => {
      this.path.pop();
      void this.folder();
    });
    const preview = el("div", { class: "preview" });
    this.show(...(this.path.length > 1 ? [this.crumbs()] : [el("h1", {}, entry.name)]), el("div", { class: "actions" }, download, ...(this.path.length > 1 ? [back] : [])), preview);
    this.say("");
    const kind = previewKind(entry.name);
    if (this.viewer.downloadOnly || !kind || entry.size > PreviewLimit || !entry.version) {
      preview.append(el("p", { class: "empty" }, this.viewer.downloadOnly ? "The owner allows downloads only." : "No preview for this file."));
      return;
    }
    this.say("Decrypting a preview…");
    try {
      const parts: Uint8Array[] = [];
      const reader = (await this.viewer.stream(entry)).getReader();
      for (let r = await reader.read(); !r.done; r = await reader.read()) {
        parts.push(r.value);
      }
      const blob = new Blob(parts as BlobPart[], { type: kind[0] });
      this.say("");
      if (kind[1] === "text") {
        const text = await blob.slice(0, TextLimit).text();
        preview.append(el("pre", { class: "text" }, text + (blob.size > TextLimit ? "\n…" : "")));
        return;
      }
      const url = (this.objectUrl = URL.createObjectURL(blob));
      if (kind[1] === "image") {
        preview.append(el("img", { src: url, alt: entry.name }));
      } else if (kind[1] === "video") {
        preview.append(el("video", { src: url, controls: true }));
      } else if (kind[1] === "audio") {
        preview.append(el("audio", { src: url, controls: true }));
      } else {
        preview.append(el("iframe", { src: url, title: entry.name }));
      }
    } catch (e) {
      this.say(message(e), true);
    }
  }

  private async downloadFile(entry: Entry): Promise<void> {
    this.say(`Downloading ${entry.name}…`);
    try {
      await save(await this.viewer.stream(entry), entry.name, entry.size, (n) => this.say(`Downloading ${entry.name}… ${formatSize(n)} of ${formatSize(entry.size)}`));
      this.say(`Downloaded ${entry.name}.`);
    } catch (e) {
      this.say(message(e), true);
    }
  }

  private async downloadFolder(folder: Entry): Promise<void> {
    const viewer = this.viewer;
    async function* walk(dir: Entry, prefix: string): AsyncGenerator<ZipEntry> {
      const items = await viewer.list(dir);
      if (items.length === 0) {
        yield { path: `${prefix}/` };
      }
      for (const item of items) {
        const path = `${prefix}/${item.name}`;
        if (item.folder) {
          yield* walk(item, path);
        } else if (item.version) {
          yield { path, open: () => viewer.stream(item) };
        }
      }
    }
    this.say(`Preparing ${folder.name}.zip…`);
    try {
      await save(zipStream(walk(folder, folder.name)), `${folder.name}.zip`, null, (n) => this.say(`Downloading ${folder.name}.zip… ${formatSize(n)}`));
      this.say(`Downloaded ${folder.name}.zip.`);
    } catch (e) {
      this.say(message(e), true);
    }
  }
}

async function boot(): Promise<void> {
  const status = document.getElementById("status")!;
  try {
    const config = (await (await fetch("/config.json", { cache: "no-store" })).json()) as { api: string };
    if ("serviceWorker" in navigator) {
      await navigator.serviceWorker.register("/sw.js", { scope: "/" });
      await navigator.serviceWorker.ready;
      if (!navigator.serviceWorker.controller) {
        await new Promise<void>((ok) => {
          navigator.serviceWorker.addEventListener("controllerchange", () => ok(), { once: true });
          setTimeout(ok, 3000);
        });
      }
    }
    const { linkId, secret } = parseLinkUrl(location.pathname, location.hash);
    await new Page(new LinkViewer(config.api, linkId, secret)).start();
  } catch (e) {
    status.textContent = message(e);
    status.className = "status error";
  }
}

if (typeof document !== "undefined" && document.querySelector("main")) {
  void boot();
}
