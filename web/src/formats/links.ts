// Public links (encryption.md §6.2): the secret S lives only in the URL fragment. LinkAuth proves knowledge of S (or of
// S and the password) to the server; LinkKEK opens the linked node's key. Neither can be derived without S.
import { type Bytes, concat, FormatError, fromBase64Url, own, strictUtf8, utf8 } from "./bytes.js";
import { aesGcmOpen, argon2, hkdf, sha256 } from "./crypto.js";
import { unwrapKey, WrapPurpose } from "./keys.js";
import { isValidName } from "./names.js";

/** The lowest Argon2id cost a link may ask a browser for, and the most. */
export const MinLinkMemoryKiB = 64 * 1024;
export const MaxLinkMemoryKiB = 1024 * 1024;

/** The link secret from a URL fragment: exactly 32 bytes, canonical unpadded base64url (43 characters). */
export function parseFragment(fragment: string): Bytes {
  const s = fragment.startsWith("#") ? fragment.slice(1) : fragment;
  if (s.length !== 43) {
    throw new FormatError("This link is incomplete: its secret part is missing or cut short.");
  }
  return fromBase64Url(s);
}

export interface PasswordParameters {
  salt: Uint8Array;
  memoryKiB: number;
  iterations: number;
}

export interface LinkKeys {
  /** Sent to the server to open the link. */
  linkAuth: Bytes;
  /** Opens the wrapped node key; never leaves the browser. */
  linkKek: Bytes;
  /** Opens the link's sealed metadata (the linked item's name and kind). */
  metaKey: Bytes;
}

/** Derives a link's keys from its secret, and its password if it has one. */
export async function linkKeys(secret: Uint8Array, linkId: Uint8Array, password?: string, parameters?: PasswordParameters): Promise<LinkKeys> {
  if (secret.length !== 32 || linkId.length !== 16) {
    throw new FormatError("Bad link secret or ID.");
  }
  let root: Bytes = own(secret);
  if (password !== undefined) {
    if (!parameters || parameters.salt.length !== 16 || parameters.memoryKiB < MinLinkMemoryKiB || parameters.memoryKiB > MaxLinkMemoryKiB || parameters.iterations < 1 || parameters.iterations > 10) {
      throw new FormatError("Bad password parameters.");
    }
    const stretched = await argon2(utf8.encode(password.normalize("NFC")), parameters.salt, parameters.memoryKiB, parameters.iterations, 32);
    root = await hkdf(concat(secret, stretched), "dsx/link/password/v1", linkId);
  }
  return { linkAuth: await hkdf(root, "dsx/link/auth/v1", linkId), linkKek: await hkdf(root, "dsx/link/kek/v1", linkId), metaKey: await hkdf(root, "dsx/link/meta/v1", linkId) };
}

/** What the server stores for a link: SHA-256(LinkAuth). */
export function linkVerifier(linkAuth: Uint8Array): Promise<Bytes> {
  return sha256(linkAuth);
}

/** Opens the linked node's key (key-wrap v1, purpose NodeByLink, wrapper = link ID). */
export function openLinkedNodeKey(linkKek: Uint8Array, wrapped: Uint8Array, nodeId: Uint8Array, generation: number, linkId: Uint8Array): Promise<Bytes> {
  return unwrapKey(linkKek, wrapped, WrapPurpose.NodeByLink, nodeId, generation, linkId);
}

export interface LinkMetadata {
  folder: boolean;
  name: string;
}

/** Opens link metadata v1: kind and name of the linked item, sealed by the link's creator. */
export async function openLinkMetadata(metaKey: Uint8Array, sealed: Uint8Array, linkId: Uint8Array, nodeId: Uint8Array): Promise<LinkMetadata> {
  if (sealed.length < 61 || sealed.length > 1024 || (sealed.length - 29) % 32 !== 0 || sealed[0] !== 1) {
    throw new FormatError("Not link metadata v1.");
  }
  const aad = concat(new Uint8Array([1]), utf8.encode("dsx/link/meta/v1"), new Uint8Array([0]), linkId, nodeId);
  const plain = await aesGcmOpen(metaKey, sealed.subarray(1, 13), sealed.subarray(13), aad);
  let end = plain.length - 1;
  while (end > 0 && plain[end] === 0) {
    end--;
  }
  if (end < 2 || plain[end] !== 0x80 || plain.length - end > 32 || (plain[0] !== 1 && plain[0] !== 2)) {
    throw new FormatError("Bad link metadata.");
  }
  let name: string;
  try {
    name = strictUtf8.decode(plain.subarray(1, end));
  } catch {
    throw new FormatError("Link metadata isn't UTF-8.");
  }
  if (!isValidName(name)) {
    throw new FormatError("Link metadata breaks the name rules.");
  }
  return { folder: plain[0] === 1, name };
}
