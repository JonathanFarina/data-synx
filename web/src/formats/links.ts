// Public links (encryption.md §6.2): the secret S lives only in the URL fragment. LinkAuth proves knowledge of S (or of
// S and the password) to the server; LinkKEK opens the linked node's key. Neither can be derived without S.
import { type Bytes, concat, FormatError, fromBase64Url, own, utf8 } from "./bytes.js";
import { argon2, hkdf, sha256 } from "./crypto.js";
import { unwrapKey, WrapPurpose } from "./keys.js";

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
  return { linkAuth: await hkdf(root, "dsx/link/auth/v1", linkId), linkKek: await hkdf(root, "dsx/link/kek/v1", linkId) };
}

/** What the server stores for a link: SHA-256(LinkAuth). */
export function linkVerifier(linkAuth: Uint8Array): Promise<Bytes> {
  return sha256(linkAuth);
}

/** Opens the linked node's key (key-wrap v1, purpose NodeByLink, wrapper = link ID). */
export function openLinkedNodeKey(linkKek: Uint8Array, wrapped: Uint8Array, nodeId: Uint8Array, generation: number, linkId: Uint8Array): Promise<Bytes> {
  return unwrapKey(linkKek, wrapped, WrapPurpose.NodeByLink, nodeId, generation, linkId);
}
