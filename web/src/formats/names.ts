// Encrypted names v1 (encryption.md §4.4): opened and checked against the name rules, so only names a correct client
// could have written are shown.
import { concat, FormatError, strictUtf8, utf8 } from "./bytes.js";
import { aesGcmOpen } from "./crypto.js";

/** Whether a name follows the rules: NFC, 1–255 UTF-8 bytes, not "." or "..", no "/" or NUL. */
export function isValidName(name: string): boolean {
  const bytes = utf8.encode(name).length;
  return bytes >= 1 && bytes <= 255 && name.normalize("NFC") === name && name !== "." && name !== ".." && !/[/\u0000]/.test(name) && name.isWellFormed();
}

/** Opens a node's name with its parent's NameKey. */
export async function openName(nameKey: Uint8Array, sealed: Uint8Array, nodeId: Uint8Array, parentId: Uint8Array): Promise<string> {
  if (sealed.length < 61 || sealed.length > 285 || (sealed.length - 29) % 32 !== 0 || sealed[0] !== 1) {
    throw new FormatError("Not an EncryptedName v1.");
  }
  const aad = concat(utf8.encode("dsx/name/v1"), new Uint8Array([0, 1]), nodeId, parentId);
  const padded = await aesGcmOpen(nameKey, sealed.subarray(1, 13), sealed.subarray(13), aad);
  let end = padded.length - 1;
  while (end >= 0 && padded[end] === 0) {
    end--;
  }
  // Exactly one 0x80 then zeros, and no more padding than needed to reach the next multiple of 32.
  if (end < 1 || padded[end] !== 0x80 || padded.length - end > 32) {
    throw new FormatError("Bad name padding.");
  }
  let name: string;
  try {
    name = strictUtf8.decode(padded.subarray(0, end));
  } catch {
    throw new FormatError("A name isn't UTF-8.");
  }
  if (!isValidName(name)) {
    throw new FormatError("A name breaks the name rules.");
  }
  return name;
}
