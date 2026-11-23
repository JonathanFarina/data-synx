// The golden vectors (produced by the independent Python references in tests/*/golden) run against the web formats.
// The same suite runs under Node and in every browser (scripts/browser-golden.mjs), so a browser whose WebCrypto or
// WebAssembly differs is caught (F-7.1).
import { equal, fromBase64Url, fromHex, guidBytes, toBase64Url, toHex } from "../src/formats/bytes.js";
import { hkdf } from "../src/formats/crypto.js";
import { openEnvelope } from "../src/formats/envelope.js";
import { chunkKey, fileKeys, folderKeys, unwrapKey, WrapPurpose } from "../src/formats/keys.js";
import { linkKeys, linkVerifier, openLinkedNodeKey, openLinkMetadata, parseFragment } from "../src/formats/links.js";
import { openManifest, openManifestPage } from "../src/formats/manifest.js";
import { openName } from "../src/formats/names.js";

/* eslint-disable @typescript-eslint/no-explicit-any */
export interface Vectors {
  keys: any;
  sharing: any;
  names: any;
  manifest: any;
  envelope: any;
}

export interface Result {
  name: string;
  ok: boolean;
  error?: string;
  ms: number;
}

function check(condition: boolean, what: string): void {
  if (!condition) {
    throw new Error(what);
  }
}

async function rejects(p: () => Promise<unknown>, what: string): Promise<void> {
  try {
    await p();
  } catch {
    return;
  }
  throw new Error(`${what} should have been refused`);
}

const purposes: Record<string, WrapPurpose> = {
  AmkByPassword: WrapPurpose.AmkByPassword,
  AmkByRecovery: WrapPurpose.AmkByRecovery,
  IdentityAgreementByAmk: WrapPurpose.IdentityAgreementByAmk,
  RootFolderByAmk: WrapPurpose.RootFolderByAmk,
  FolderByParent: WrapPurpose.FolderByParent,
  FileByParent: WrapPurpose.FileByParent,
};

export function cases(v: Vectors): [string, () => Promise<void>][] {
  const list: [string, () => Promise<void>][] = [];

  for (const w of v.keys.wraps) {
    list.push([`key-wrap ${w.name}`, async () => {
      const subject = guidBytes(w.subjectId), wrapper = guidBytes(w.wrapperId), purpose = purposes[w.purpose]!;
      const key = await unwrapKey(fromHex(w.wrappingKey), fromHex(w.blob), purpose, subject, w.generation, wrapper);
      check(toHex(key) === w.key, "unwrapped key");
      await rejects(() => unwrapKey(fromHex(w.wrappingKey), fromHex(w.blob), purpose, subject, (w.generation + 1) % 256, wrapper), "another generation");
      await rejects(() => unwrapKey(fromHex(w.wrappingKey), fromHex(w.blob), purpose === WrapPurpose.FileByParent ? WrapPurpose.FolderByParent : WrapPurpose.FileByParent, subject, w.generation, wrapper), "another purpose");
      if (w.subjectId !== w.wrapperId) {
        await rejects(() => unwrapKey(fromHex(w.wrappingKey), fromHex(w.blob), purpose, wrapper, w.generation, subject), "swapped IDs");
      }
    }]);
  }

  list.push(["node key derivations", async () => {
    const n = v.keys.nodes;
    const folder = await folderKeys(fromHex(n.folderKey));
    check(toHex(folder.nameKey) === n.nameKey && toHex(folder.nameIndexKey) === n.nameIndexKey, "folder keys");
    const file = await fileKeys(fromHex(n.fileKey));
    check(toHex(file.contentKey) === n.contentKey && toHex(file.chunkIdKey) === n.chunkIdKey && toHex(file.manifestKey) === n.manifestKey && toHex(file.versionMacKey) === n.versionMacKey, "file keys");
    check(toHex(await chunkKey(file.contentKey, fromHex(n.chunkId))) === n.chunkKey, "chunk key");
  }]);

  list.push(["HKDF with context and salt (device approval key schedule)", async () => {
    // Cross-checked by the C# suite too; here only the info/salt plumbing matters.
    const a = await hkdf(fromHex("00".repeat(32)), "dsx/x", fromHex("01"), fromHex("02"));
    const b = await hkdf(fromHex("00".repeat(32)), "dsx/x", fromHex("01"));
    check(a.length === 32 && !equal(a, b), "salt changes the key");
  }]);

  for (const c of v.names.names) {
    list.push([`name ${c.label}`, async () => {
      const node = guidBytes(c.nodeId), parent = guidBytes(c.parentId), sealed = fromHex(c.sealed);
      check((await openName(fromHex(v.names.nameKey), sealed, node, parent)) === c.nfc, "opened name");
      await rejects(() => openName(fromHex(v.names.nameKey), sealed, parent, node), "a name moved to another node");
      const tampered = sealed.slice();
      tampered[20] = tampered[20]! ^ 1;
      await rejects(() => openName(fromHex(v.names.nameKey), tampered, node, parent), "a tampered name");
    }]);
  }

  for (const c of v.manifest.cases) {
    list.push([`manifest ${c.name}`, async () => {
      const key = fromHex(c.key), node = guidBytes(c.nodeId), version = guidBytes(c.versionId);
      const m = await openManifest(key, fromHex(c.sealedRoot), node, version);
      check(m.fileSize === c.fileSize && toHex(m.fileHash) === c.fileHash && m.mtimeUnixMs === c.mtimeUnixMs && m.attributes === c.attributes, "header");
      check(JSON.stringify(m.xattrs.map((x) => [x.name, toHex(x.value)])) === JSON.stringify(c.xattrs.map((x: any) => [x.name, x.value])), "xattrs");
      let entries = m.entries;
      if (m.pages) {
        check(m.pages.length === c.sealedPages.length, "page count");
        entries = [];
        for (let i = 0; i < m.pages.length; i++) {
          entries.push(...(await openManifestPage(key, m, fromHex(c.sealedPages[i]), node, version, i)));
        }
        if (m.pages.length > 1) {
          await rejects(() => openManifestPage(key, m, fromHex(c.sealedPages[1]), node, version, 0), "a page in the wrong place");
        }
      }
      check(JSON.stringify(entries!.map((e) => [toHex(e.chunkId), e.length])) === JSON.stringify(c.chunks.map((x: any) => [x.chunkId, x.length])), "chunk list");
      await rejects(() => openManifest(key, fromHex(c.sealedRoot), version, node), "a manifest for another version");
    }]);
  }

  for (const c of v.envelope.cases) {
    list.push([`chunk envelope ${c.name}`, async () => {
      const opened = await openEnvelope(fromHex(c.key), fromHex(c.chunkId), fromHex(c.envelope));
      check(toHex(opened.payload) === c.payload && opened.compressed === c.compressed && opened.keyGeneration === c.keyGeneration, "opened envelope");
      const otherChunk = fromHex(c.chunkId);
      otherChunk[0] = otherChunk[0]! ^ 1;
      await rejects(() => openEnvelope(fromHex(c.key), otherChunk, fromHex(c.envelope)), "an envelope for another chunk");
    }]);
  }

  for (const l of v.sharing.links) {
    list.push([`public link ${l.label}`, async () => {
      const secret = parseFragment("#" + l.fragment);
      check(toHex(secret) === l.secret && toBase64Url(secret) === l.fragment, "fragment");
      const id = guidBytes(l.linkId);
      const params = l.password ? { salt: fromHex(l.salt), memoryKiB: l.memoryKiB, iterations: l.iterations } : undefined;
      const keys = await linkKeys(secret, id, l.password ?? undefined, params);
      check(toHex(keys.linkAuth) === l.linkAuth && toHex(await linkVerifier(keys.linkAuth)) === l.verifier, "LinkAuth and verifier");
      check(toHex(await openLinkedNodeKey(keys.linkKek, fromHex(l.wrappedNodeKey), guidBytes(l.nodeId), l.generation, id)) === l.nodeKey, "node key");
      const meta = await openLinkMetadata(keys.metaKey, fromHex(l.sealedMetadata), id, guidBytes(l.nodeId));
      check(meta.name === l.metadataName && meta.folder === (l.metadataKind === 1), "metadata");
      await rejects(() => openLinkMetadata(keys.metaKey, fromHex(l.sealedMetadata), id, id), "metadata for another node");
      if (l.password) {
        const wrong = await linkKeys(secret, id, l.password + "!", params);
        await rejects(() => openLinkedNodeKey(wrong.linkKek, fromHex(l.wrappedNodeKey), guidBytes(l.nodeId), l.generation, id), "a wrong password");
      }
    }]);
  }

  list.push(["link fragments are canonical", async () => {
    await rejects(async () => parseFragment(v.sharing.links[0].fragment.slice(0, 42)), "a short fragment");
    await rejects(async () => parseFragment(v.sharing.links[0].fragment.slice(0, 42) + "="), "a padded fragment");
    await rejects(async () => fromBase64Url(v.sharing.links[0].fragment.slice(0, 42) + "B"), "non-canonical trailing bits");
  }]);

  return list;
}

export async function run(v: Vectors): Promise<Result[]> {
  const results: Result[] = [];
  for (const [name, test] of cases(v)) {
    const start = performance.now();
    try {
      await test();
      results.push({ name, ok: true, ms: performance.now() - start });
    } catch (e) {
      results.push({ name, ok: false, error: String(e instanceof Error ? e.message : e), ms: performance.now() - start });
    }
  }
  return results;
}
