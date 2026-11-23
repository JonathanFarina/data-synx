// Wrapped key record v1 (encryption.md §4.6) and the keys derived from a node key (§2, §3).
import { type Bytes, concat, FormatError, utf8 } from "./bytes.js";
import { aesGcmOpen, hkdf } from "./crypto.js";

/** What a wrapped key is for (its AAD binds this, so a record can't be used as another kind). */
export enum WrapPurpose {
  AmkByPassword = 1,
  AmkByRecovery = 2,
  IdentityAgreementByAmk = 3,
  IdentitySigningByAmk = 4,
  RootFolderByAmk = 5,
  FolderByParent = 6,
  FileByParent = 7,
  NodeByLink = 8,
}

/** Opens a 61-byte key-wrap v1 record: the subject, its generation and the wrapper must be the ones it was made for. */
export async function unwrapKey(wrappingKey: Uint8Array, record: Uint8Array, purpose: WrapPurpose, subjectId: Uint8Array, generation: number, wrapperId: Uint8Array): Promise<Bytes> {
  if (record.length !== 61 || record[0] !== 1) {
    throw new FormatError("Not a key-wrap v1 record.");
  }
  if (subjectId.length !== 16 || wrapperId.length !== 16 || generation < 0 || generation > 255) {
    throw new FormatError("Bad wrap context.");
  }
  const aad = concat(new Uint8Array([1]), utf8.encode("dsx/wrap/v1"), new Uint8Array([0, purpose]), subjectId, new Uint8Array([generation]), wrapperId);
  return aesGcmOpen(wrappingKey, record.subarray(1, 13), record.subarray(13), aad);
}

/** A folder's keys for its children's names. */
export async function folderKeys(folderKey: Uint8Array): Promise<{ nameKey: Bytes; nameIndexKey: Bytes }> {
  return { nameKey: await hkdf(folderKey, "dsx/folder/name/v1"), nameIndexKey: await hkdf(folderKey, "dsx/folder/name-index/v1") };
}

/** A file's keys: content (chunk keys), chunk IDs, manifest and version MAC. */
export async function fileKeys(fileKey: Uint8Array): Promise<{ contentKey: Bytes; chunkIdKey: Bytes; manifestKey: Bytes; versionMacKey: Bytes }> {
  return {
    contentKey: await hkdf(fileKey, "dsx/file/content/v1"),
    chunkIdKey: await hkdf(fileKey, "dsx/file/chunk-id/v1"),
    manifestKey: await hkdf(fileKey, "dsx/file/manifest/v1"),
    versionMacKey: await hkdf(fileKey, "dsx/file/version-mac/v1"),
  };
}

/** The key one chunk is encrypted under: HKDF(ContentKey, "dsx/chunk/v1" ‖ 0x00 ‖ chunkId). */
export function chunkKey(contentKey: Uint8Array, chunkId: Uint8Array): Promise<Bytes> {
  if (chunkId.length !== 32) {
    throw new FormatError("A chunk ID is 32 bytes.");
  }
  return hkdf(contentKey, "dsx/chunk/v1", chunkId);
}
