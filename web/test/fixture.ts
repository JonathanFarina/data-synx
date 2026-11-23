// Test-only sealing: the mirror image of the readers, to build encrypted trees for the viewer to open. The readers are
// held to the golden vectors, so anything they open was sealed in the real formats.
import { type Bytes, concat, own, utf8 } from "../src/formats/bytes.js";
import { aesGcmSeal, blake3Hash } from "../src/formats/crypto.js";
import { chunkKey, fileKeys, folderKeys, WrapPurpose } from "../src/formats/keys.js";
import { linkKeys, linkVerifier } from "../src/formats/links.js";

export function random(n: number): Bytes {
  const b = new Uint8Array(new ArrayBuffer(n));
  for (let i = 0; i < n; i += 65536) {
    globalThis.crypto.getRandomValues(b.subarray(i, Math.min(n, i + 65536)));
  }
  return b;
}

/** A random version-7-shaped GUID's 16 bytes (the formats only need uniqueness). */
export const newId = (): Bytes => random(16);

async function seal(key: Uint8Array, plain: Uint8Array, aad: Uint8Array): Promise<Bytes> {
  const nonce = random(12);
  return concat(nonce, await aesGcmSeal(key, nonce, plain, aad));
}

export async function wrapKey(wrapping: Uint8Array, key: Uint8Array, purpose: WrapPurpose, subject: Uint8Array, generation: number, wrapper: Uint8Array): Promise<Bytes> {
  const aad = concat(new Uint8Array([1]), utf8.encode("dsx/wrap/v1"), new Uint8Array([0, purpose]), subject, new Uint8Array([generation]), wrapper);
  return concat(new Uint8Array([1]), await seal(wrapping, key, aad));
}

function pad(body: Uint8Array): Bytes {
  const out = new Uint8Array(new ArrayBuffer(Math.ceil((body.length + 1) / 32) * 32));
  out.set(body);
  out[body.length] = 0x80;
  return out;
}

export async function sealName(nameKey: Uint8Array, name: string, nodeId: Uint8Array, parentId: Uint8Array): Promise<Bytes> {
  const aad = concat(utf8.encode("dsx/name/v1"), new Uint8Array([0, 1]), nodeId, parentId);
  return concat(new Uint8Array([1]), await seal(nameKey, pad(utf8.encode(name.normalize("NFC"))), aad));
}

export async function sealLinkMetadata(metaKey: Uint8Array, folder: boolean, name: string, linkId: Uint8Array, nodeId: Uint8Array): Promise<Bytes> {
  const aad = concat(new Uint8Array([1]), utf8.encode("dsx/link/meta/v1"), new Uint8Array([0]), linkId, nodeId);
  return concat(new Uint8Array([1]), await seal(metaKey, pad(concat(new Uint8Array([folder ? 1 : 2]), utf8.encode(name))), aad));
}

export async function sealEnvelope(key: Uint8Array, chunkId: Uint8Array, plain: Uint8Array): Promise<Bytes> {
  const header = new Uint8Array([0x44, 0x53, 0x58, 0x43, 1, 1, 0, 0]);
  return concat(header, await seal(key, plain, concat(header, chunkId)));
}

export async function sealManifest(manifestKey: Uint8Array, nodeId: Uint8Array, versionId: Uint8Array, size: number, fileHash: Uint8Array, entries: { chunkId: Uint8Array; length: number }[]): Promise<Bytes> {
  const head = new Uint8Array(4 + 1 + 8 + 32 + 8 + 4 + 8 + 2 + 1);
  const v = new DataView(head.buffer);
  head.set(utf8.encode("DSXM"), 0);
  head[4] = 1;
  v.setBigUint64(5, BigInt(size), true);
  head.set(fileHash, 13);
  v.setBigInt64(45, BigInt(Date.UTC(2026, 0, 2)), true);
  v.setUint32(53, 0, true);
  v.setBigUint64(57, BigInt(entries.length), true);
  v.setUint16(65, 0, true);
  head[67] = 0;
  const list = new Uint8Array(entries.length * 36);
  const lv = new DataView(list.buffer);
  entries.forEach((e, i) => {
    list.set(e.chunkId, i * 36);
    lv.setUint32(i * 36 + 32, e.length, true);
  });
  return seal(manifestKey, concat(head, list), concat(utf8.encode("dsx/manifest/v1"), new Uint8Array([0]), nodeId, versionId));
}

export interface FakeFile {
  kind: "file";
  id: Bytes;
  name: string;
  key: Bytes;
  versionId: Bytes;
  size: number;
  /** The plaintext of chunk i (generated on demand, so a 5 GB file needs no memory). */
  chunk: (i: number) => Bytes;
  chunkIds: Bytes[];
  chunkLengths: number[];
  sealedRoot: Bytes;
  manifestHash: Bytes;
  contentKey: Bytes;
}

export interface FakeFolder {
  kind: "folder";
  id: Bytes;
  name: string;
  key: Bytes;
  children: (FakeFile | FakeFolder)[];
}

export async function fakeFile(name: string, size: number, chunkSize: number, chunk: (i: number) => Bytes, hash?: Bytes): Promise<FakeFile> {
  const id = newId();
  const key = random(32);
  const versionId = newId();
  const keys = await fileKeys(key);
  const n = Math.max(1, Math.ceil(size / chunkSize));
  const chunkLengths = Array.from({ length: size === 0 ? 0 : n }, (_, i) => Math.min(chunkSize, size - i * chunkSize));
  const chunkIds = chunkLengths.map(() => random(32));
  let fileHash = hash;
  if (!fileHash) {
    const { createBLAKE3 } = await import("hash-wasm");
    const h = await createBLAKE3();
    h.init();
    for (let i = 0; i < chunkLengths.length; i++) {
      h.update(chunk(i));
    }
    fileHash = own(h.digest("binary"));
  }
  const sealedRoot = await sealManifest(keys.manifestKey, id, versionId, size, fileHash, chunkIds.map((c, i) => ({ chunkId: c, length: chunkLengths[i]! })));
  return { kind: "file", id, name, key, versionId, size, chunk, chunkIds, chunkLengths, sealedRoot, manifestHash: await blake3Hash(sealedRoot), contentKey: keys.contentKey };
}

export function fakeFolder(name: string, children: (FakeFile | FakeFolder)[]): FakeFolder {
  return { kind: "folder", id: newId(), name, key: random(32), children };
}

export async function envelopeFor(f: FakeFile, i: number): Promise<Bytes> {
  return sealEnvelope(await chunkKey(f.contentKey, f.chunkIds[i]!), f.chunkIds[i]!, f.chunk(i));
}

/** A link to <paramref name="target"/>: the server's record and the URL fragment's secret. */
export async function makeLink(target: FakeFile | FakeFolder, password?: string, memoryKiB = 65536) {
  const linkId = newId();
  const secret = random(32);
  const params = password === undefined ? undefined : { salt: random(16), memoryKiB, iterations: 2 };
  const keys = await linkKeys(secret, linkId, password, params);
  return {
    linkId,
    secret,
    params,
    authHash: await linkVerifier(keys.linkAuth),
    wrappedNodeKey: await wrapKey(keys.linkKek, target.key, WrapPurpose.NodeByLink, target.id, 0, linkId),
    sealedMetadata: await sealLinkMetadata(keys.metaKey, target.kind === "folder", target.name, linkId, target.id),
  };
}

/** A child as the server stores it under its parent folder: name and key sealed under the parent's keys. */
export async function childRecord(parent: FakeFolder, child: FakeFile | FakeFolder): Promise<{ encName: Bytes; wrappedKey: Bytes }> {
  const { nameKey } = await folderKeys(parent.key);
  return {
    encName: await sealName(nameKey, child.name, child.id, parent.id),
    wrappedKey: await wrapKey(parent.key, child.key, child.kind === "folder" ? WrapPurpose.FolderByParent : WrapPurpose.FileByParent, child.id, 0, parent.id),
  };
}
