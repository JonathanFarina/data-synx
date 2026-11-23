// File manifest v1 (encryption.md §4.3): the sealed root, and pages for very long chunk lists.
import { type Bytes, concat, equal, FormatError, Reader, strictUtf8, u32le, utf8 } from "./bytes.js";
import { aesGcmOpen, blake3Hash } from "./crypto.js";

export interface ManifestEntry {
  chunkId: Bytes;
  length: number;
}

export interface Manifest {
  fileSize: number;
  fileHash: Bytes;
  mtimeUnixMs: number;
  attributes: number;
  chunkCount: number;
  xattrs: { name: string; value: Bytes }[];
  /** The chunk list when it's inline. */
  entries: ManifestEntry[] | null;
  /** For a paged manifest: each page's entry count and the BLAKE3 of its sealed form. */
  pages: { entryCount: number; hash: Bytes }[] | null;
}

/** Most entries a page may hold on read (bounds memory against a hostile server). */
export const MaxPageEntries = 100_000;

const MaxXattrBytes = 64 * 1024;

/** Opens and checks a sealed root manifest. */
export async function openManifest(manifestKey: Uint8Array, sealedRoot: Uint8Array, nodeId: Uint8Array, versionId: Uint8Array): Promise<Manifest> {
  if (sealedRoot.length < 28) {
    throw new FormatError("Manifest too short.");
  }
  const body = await aesGcmOpen(manifestKey, sealedRoot.subarray(0, 12), sealedRoot.subarray(12), concat(utf8.encode("dsx/manifest/v1"), new Uint8Array([0]), nodeId, versionId));
  const r = new Reader(body);
  if (strictUtf8.decode(r.take(4)) !== "DSXM" || r.u8() !== 1) {
    throw new FormatError("Not a v1 manifest.");
  }
  const fileSize = r.u64();
  const fileHash = r.take(32);
  const mtimeUnixMs = r.i64();
  const attributes = r.u32();
  const chunkCount = r.u64();
  const xattrs: { name: string; value: Bytes }[] = [];
  let xattrBytes = 0;
  let previous: string | null = null;
  for (let n = r.u16(); n > 0; n--) {
    const nameBytes = r.take(r.u16());
    const value = r.take(r.u32());
    xattrBytes += nameBytes.length + value.length;
    let name: string;
    try {
      name = strictUtf8.decode(nameBytes);
    } catch {
      throw new FormatError("An xattr name isn't UTF-8.");
    }
    if (nameBytes.length < 1 || nameBytes.length > 255 || xattrBytes > MaxXattrBytes || (previous !== null && compareOrdinal(previous, nameBytes) >= 0)) {
      throw new FormatError("Bad extended attributes.");
    }
    previous = name;
    xattrs.push({ name, value });
  }
  const layout = r.u8();
  let entries: ManifestEntry[] | null = null;
  let pages: { entryCount: number; hash: Bytes }[] | null = null;
  if (layout === 0) {
    if (chunkCount * 36 !== r.remaining) {
      throw new FormatError("The chunk list doesn't match the chunk count.");
    }
    entries = readEntries(r, chunkCount);
    checkTotals(entries, fileSize);
  } else if (layout === 1) {
    pages = [];
    let total = 0;
    for (let n = r.u32(); n > 0; n--) {
      const entryCount = r.u32();
      if (entryCount < 1 || entryCount > MaxPageEntries) {
        throw new FormatError("Bad page size.");
      }
      total += entryCount;
      pages.push({ entryCount, hash: r.take(32) });
    }
    if (total !== chunkCount || pages.length === 0) {
      throw new FormatError("Pages don't add up to the chunk count.");
    }
  } else {
    throw new FormatError("Unknown manifest layout.");
  }
  r.end();
  return { fileSize, fileHash, mtimeUnixMs, attributes, chunkCount, xattrs, entries, pages };
}

/** Opens page <paramref name="index"/>: it must be the page the root lists (hash) for this version and position. */
export async function openManifestPage(manifestKey: Uint8Array, manifest: Manifest, sealedPage: Uint8Array, nodeId: Uint8Array, versionId: Uint8Array, index: number): Promise<ManifestEntry[]> {
  const meta = manifest.pages?.[index];
  if (!meta) {
    throw new FormatError("No such page.");
  }
  if (!equal(await blake3Hash(sealedPage), meta.hash)) {
    throw new FormatError("A manifest page isn't the one the manifest lists.");
  }
  if (sealedPage.length < 28) {
    throw new FormatError("Page too short.");
  }
  const body = await aesGcmOpen(manifestKey, sealedPage.subarray(0, 12), sealedPage.subarray(12), concat(utf8.encode("dsx/manifest-page/v1"), new Uint8Array([0]), nodeId, versionId, u32le(index)));
  if (body.length !== meta.entryCount * 36) {
    throw new FormatError("A page doesn't hold the entries the manifest says.");
  }
  return readEntries(new Reader(body), meta.entryCount);
}

/** Checks that a whole (paged) chunk list adds up to the file size. */
export function checkTotals(entries: ManifestEntry[], fileSize: number): void {
  if (entries.reduce((n, e) => n + e.length, 0) !== fileSize) {
    throw new FormatError("Chunk lengths don't add up to the file size.");
  }
}

function readEntries(r: Reader, count: number): ManifestEntry[] {
  const out: ManifestEntry[] = [];
  for (let i = 0; i < count; i++) {
    const chunkId = r.take(32);
    const length = r.u32();
    if (length === 0) {
      throw new FormatError("Empty chunk.");
    }
    out.push({ chunkId, length });
  }
  return out;
}

function compareOrdinal(previous: string, next: Uint8Array): number {
  const a = utf8.encode(previous);
  for (let i = 0; i < Math.min(a.length, next.length); i++) {
    if (a[i] !== next[i]) {
      return a[i]! - next[i]!;
    }
  }
  return a.length - next.length;
}
