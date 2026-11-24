// The public link viewer's core (F-7.2), with no DOM: open a link, browse it, and stream a file's plaintext. Everything
// the server sends is checked as a client of our own formats would: names against the name rules, manifests against
// the version's manifest hash, each chunk by its AEAD tag and stated length, and the whole file against the manifest's
// BLAKE3 hash before the stream ends without error.
import { createBLAKE3 } from "hash-wasm";
import { type Bytes, equal, FormatError, guidBytes } from "../formats/bytes.js";
import { blake3Hash } from "../formats/crypto.js";
import { openChunk } from "../formats/envelope.js";
import { chunkKey, fileKeys, folderKeys, unwrapKey, WrapPurpose } from "../formats/keys.js";
import { linkKeys, openLinkedNodeKey, openLinkMetadata, parseFragment } from "../formats/links.js";
import { checkTotals, type Manifest, type ManifestEntry, openManifest, openManifestPage } from "../formats/manifest.js";
import { openName } from "../formats/names.js";
import { call, Code, RpcError } from "../rpc/grpcweb.js";
import { type Message, Writer } from "../rpc/proto.js";

const Service = "datasynx.sharing.v1.LinkService";

/** Chunks requested per ticket call, and how many ranges are fetched at once (bounds memory: ~4 × 8 MiB packs). */
const TicketBatch = 256;
const Parallel = 4;

export interface Version {
  id: Bytes;
  size: number;
  manifestHash: Bytes;
  manifestRoot: Bytes;
  manifestPages: number;
  keyGeneration: number;
}

export interface Entry {
  id: Bytes;
  name: string;
  folder: boolean;
  size: number;
  version: Version | null;
  key: Bytes;
}

export interface PasswordNeeded {
  salt: Bytes;
  memoryKiB: number;
  iterations: number;
}

/** The parts of a link URL: <c>/l/&lt;linkId&gt;#&lt;secret&gt;</c>. */
export function parseLinkUrl(path: string, hash: string): { linkId: Bytes; secret: Bytes } {
  const m = /\/l\/([0-9a-f-]{36})\/?$/i.exec(path);
  if (!m) {
    throw new FormatError("This isn't a DataSynx link.");
  }
  return { linkId: guidBytes(m[1]!.toLowerCase()), secret: parseFragment(hash) };
}

function version(m: Message | null): Version | null {
  if (!m) {
    return null;
  }
  return {
    id: m.bytes(1),
    size: m.uint(4),
    manifestHash: m.bytes(6),
    manifestRoot: m.bytes(7),
    manifestPages: m.uint(9),
    keyGeneration: m.uint(14),
  };
}

export class LinkViewer {
  private session = "";
  private sessionExpires = 0;
  private openedWith: { password: string | undefined } = { password: undefined };
  root: Entry | null = null;
  downloadOnly = false;

  constructor(private readonly api: string, readonly linkId: Bytes, private readonly secret: Bytes) {}

  /** Whether the link needs a password (and how to stretch it). */
  async info(): Promise<PasswordNeeded | null> {
    const r = await call(this.api, Service, "GetLinkInfo", new Writer().bytes(1, this.linkId).finish());
    const p = r.message(1);
    return p ? { salt: p.bytes(1), memoryKiB: p.uint(2), iterations: p.uint(3) } : null;
  }

  /**
   * Reports the link as abusive (F-7.4). Only its ID goes to the server, with the category (1 malware, 2 phishing,
   * 3 illegal, 4 copyright, 5 other) and the reporter's words; never the secret.
   */
  async report(reason: number, details: string): Promise<void> {
    await call(this.api, Service, "ReportLink", new Writer().bytes(1, this.linkId).uint(2, reason).string(3, details.trim()).finish());
  }

  /** Opens the link (deriving LinkAuth, with the password if it has one) and returns what it points at. */
  async open(password?: string, parameters?: PasswordNeeded | null): Promise<Entry> {
    const keys = await linkKeys(this.secret, this.linkId, password, parameters ?? undefined);
    let r: Message;
    try {
      r = await call(this.api, Service, "OpenLink", new Writer().bytes(1, this.linkId).bytes(2, keys.linkAuth).finish());
    } catch (e) {
      if (e instanceof RpcError && e.code === Code.NotFound) {
        throw new RpcError(Code.NotFound, password !== undefined ? "Wrong password, or the link has ended." : "This link doesn't exist or has ended.");
      }
      throw e;
    }
    this.session = r.string(1);
    this.sessionExpires = r.int(2);
    this.openedWith = { password };
    this.downloadOnly = r.bool(5);
    const node = r.message(6);
    if (!node) {
      throw new FormatError("The server sent no node.");
    }
    const nodeId = node.bytes(1);
    const meta = await openLinkMetadata(keys.metaKey, r.bytes(4), this.linkId, nodeId);
    const key = await openLinkedNodeKey(keys.linkKek, r.bytes(3), nodeId, node.uint(7), this.linkId);
    if (meta.folder !== (node.uint(3) === 1)) {
      throw new FormatError("The link's metadata and node disagree.");
    }
    const v = version(node.message(9));
    this.root = { id: nodeId, name: meta.name, folder: meta.folder, size: v?.size ?? 0, version: v, key };
    return this.root;
  }

  /** A call with the link session, opening the link again if the session has run out. */
  private async withSession(method: string, build: (w: Writer) => Writer, signal?: AbortSignal): Promise<Message> {
    if (Date.now() / 1000 > this.sessionExpires - 60) {
      await this.open(this.openedWith.password, this.openedWith.password !== undefined ? await this.info() : null);
    }
    try {
      return await call(this.api, Service, method, build(new Writer().string(1, this.session)).finish(), signal);
    } catch (e) {
      if (e instanceof RpcError && e.code === Code.Unauthenticated) {
        await this.open(this.openedWith.password, this.openedWith.password !== undefined ? await this.info() : null);
        return await call(this.api, Service, method, build(new Writer().string(1, this.session)).finish(), signal);
      }
      throw e;
    }
  }

  /** A folder's contents, names opened with its key, folders first then by name. */
  async list(folder: Entry): Promise<Entry[]> {
    const { nameKey } = await folderKeys(folder.key);
    const out: Entry[] = [];
    let token = "";
    do {
      const r = await this.withSession("ListLinkFolder", (w) => w.bytes(2, folder.id).uint(3, 1000).string(4, token));
      for (const n of r.messages(1)) {
        const id = n.bytes(1);
        const kind = n.uint(3);
        if ((kind !== 1 && kind !== 2) || !equal(n.bytes(2), folder.id)) {
          continue;
        }
        const name = await openName(nameKey, n.bytes(4), id, folder.id);
        const key = await unwrapKey(folder.key, n.bytes(6), kind === 1 ? WrapPurpose.FolderByParent : WrapPurpose.FileByParent, id, n.uint(7), folder.id);
        const v = version(n.message(9));
        out.push({ id, name, folder: kind === 1, size: v?.size ?? 0, version: v, key });
      }
      token = r.string(2);
    } while (token);
    return out.sort((a, b) => Number(b.folder) - Number(a.folder) || a.name.localeCompare(b.name));
  }

  /** The file's manifest, checked against the version and with every page read. */
  private async manifest(file: Entry, manifestKey: Bytes): Promise<{ manifest: Manifest; entries: ManifestEntry[] }> {
    const v = file.version;
    if (!v) {
      throw new FormatError("This file has no content yet.");
    }
    let root = v.manifestRoot;
    let pageTickets: Message[] = [];
    if (root.length === 0 || v.manifestPages > 0) {
      const r = await this.withSession("GetLinkDownloadTickets", (w) => {
        w.bytes(2, v.id);
        for (let i = 0; i < v.manifestPages; i++) {
          w.uint(4, i);
        }
        return w;
      });
      if (root.length === 0) {
        root = r.bytes(3);
      }
      pageTickets = r.messages(2);
    }
    if (!equal(await blake3Hash(root), v.manifestHash)) {
      throw new FormatError("The manifest isn't the one the version names.");
    }
    const manifest = await openManifest(manifestKey, root, file.id, v.id);
    if (manifest.fileSize !== v.size) {
      throw new FormatError("The manifest and version disagree on the size.");
    }
    let entries = manifest.entries ?? [];
    if (manifest.pages) {
      entries = [];
      for (let i = 0; i < manifest.pages.length; i++) {
        const t = pageTickets.find((p) => p.uint(1) === i)?.message(2);
        if (!t) {
          throw new FormatError("A manifest page ticket is missing.");
        }
        entries.push(...(await openManifestPage(manifestKey, manifest, await fetchTicket(t), file.id, v.id, i)));
      }
      checkTotals(entries, manifest.fileSize);
    }
    return { manifest, entries };
  }

  /**
   * The file's plaintext as a stream, in order, a few ranges at a time (memory stays bounded however large the file).
   * The stream errors if anything fails to check, including the whole-file hash at the end.
   */
  async stream(file: Entry, signal?: AbortSignal): Promise<ReadableStream<Uint8Array>> {
    const keys = await fileKeys(file.key);
    const { manifest, entries } = await this.manifest(file, keys.manifestKey);
    const hasher = await createBLAKE3();
    hasher.init();
    const versionId = file.version!.id;
    let next = 0; // next manifest entry to plan
    const ready: Promise<Uint8Array[]>[] = [];
    const viewer = this;

    // Plans a batch of entries: tickets for its unique chunks, then the ranges fetched and the chunks opened.
    async function batch(from: number, to: number): Promise<Uint8Array[]> {
      const wanted = entries.slice(from, to);
      const unique = [...new Map(wanted.map((e) => [hexKey(e.chunkId), e.chunkId])).values()];
      const r = await viewer.withSession("GetLinkDownloadTickets", (w) => {
        w.bytes(2, versionId);
        for (const id of unique) {
          w.bytes(3, id);
        }
        return w;
      }, signal);
      const plain = new Map<string, Uint8Array>();
      for (const range of r.messages(1)) {
        const t = range.message(2);
        if (!t) {
          throw new FormatError("A download ticket is missing.");
        }
        const body = await fetchTicket(t, signal);
        for (const c of range.messages(4)) {
          const id = c.bytes(1);
          const at = c.uint(2);
          const n = c.uint(3);
          const entry = wanted.find((e) => equal(e.chunkId, id));
          if (!entry || at + n > body.length) {
            throw new FormatError("A download range doesn't hold what it says.");
          }
          plain.set(hexKey(id), await openChunk(await chunkKey(keys.contentKey, id), id, body.subarray(at, at + n), entry.length));
        }
      }
      return wanted.map((e) => {
        const p = plain.get(hexKey(e.chunkId));
        if (!p) {
          throw new FormatError("The server didn't send every chunk.");
        }
        return p;
      });
    }

    function plan(): void {
      while (ready.length < Parallel && next < entries.length) {
        const to = Math.min(next + Math.max(1, Math.floor(TicketBatch / Parallel)), entries.length);
        ready.push(batch(next, to));
        next = to;
      }
    }

    let written = 0;
    return new ReadableStream<Uint8Array>({
      async pull(controller) {
        plan();
        const head = ready.shift();
        if (!head) {
          if (written !== manifest.fileSize || !equal(await finishHash(hasher), manifest.fileHash)) {
            controller.error(new FormatError("The downloaded file doesn't match its hash."));
            return;
          }
          controller.close();
          return;
        }
        try {
          for (const chunk of await head) {
            hasher.update(chunk);
            written += chunk.length;
            controller.enqueue(chunk);
          }
        } catch (e) {
          controller.error(e);
        }
      },
      cancel() {
        ready.length = 0;
      },
    }, { highWaterMark: 1 });
  }
}

async function finishHash(h: Awaited<ReturnType<typeof createBLAKE3>>): Promise<Bytes> {
  const hex = h.digest("hex");
  const out = new Uint8Array(new ArrayBuffer(32));
  for (let i = 0; i < 32; i++) {
    out[i] = parseInt(hex.slice(i * 2, i * 2 + 2), 16);
  }
  return out;
}

function hexKey(b: Uint8Array): string {
  return Array.from(b, (x) => x.toString(16).padStart(2, "0")).join("");
}

/** Fetches a storage ticket's object (a GET of exactly one range or page). */
export async function fetchTicket(t: Message, signal?: AbortSignal): Promise<Uint8Array> {
  const headers: Record<string, string> = {};
  // map<string,string> headers = 3: entries with key 1, value 2.
  for (const h of t.messages(3)) {
    headers[h.string(1)] = h.string(2);
  }
  let response: Response;
  try {
    response = await fetch(t.string(2), { method: t.string(1) || "GET", headers, credentials: "omit", referrerPolicy: "no-referrer", ...(signal ? { signal } : {}) });
  } catch {
    throw new RpcError(Code.Unavailable, "Can't reach the storage. Check your connection and try again.");
  }
  if (!response.ok) {
    throw new RpcError(Code.Unavailable, `Storage refused the download (${response.status}).`);
  }
  return new Uint8Array(await response.arrayBuffer());
}
