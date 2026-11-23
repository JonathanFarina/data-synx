// Chunk envelope v1 (encryption.md §4.1).
import { decompress } from "fzstd";
import { type Bytes, concat, FormatError } from "./bytes.js";
import { aesGcmOpen } from "./crypto.js";

/** The most a chunk may decompress to (chunks are at most 8 MiB; this bounds a hostile one). */
export const MaxChunkBytes = 16 * 1024 * 1024;

export interface OpenedEnvelope {
  keyGeneration: number;
  compressed: boolean;
  /** The payload as sealed (still zstd-compressed if <see cref="compressed"/>). */
  payload: Bytes;
}

/** Opens an envelope with the chunk's key. The header and chunk ID are authenticated. */
export async function openEnvelope(chunkKey: Uint8Array, chunkId: Uint8Array, envelope: Uint8Array): Promise<OpenedEnvelope> {
  if (envelope.length < 36 || envelope[0] !== 0x44 || envelope[1] !== 0x53 || envelope[2] !== 0x58 || envelope[3] !== 0x43 || envelope[4] !== 1 || envelope[5] !== 1) {
    throw new FormatError("Not a v1 chunk envelope.");
  }
  const flags = envelope[6]!;
  if ((flags & ~1) !== 0 || chunkId.length !== 32) {
    throw new FormatError("Unknown envelope flags.");
  }
  const payload = await aesGcmOpen(chunkKey, envelope.subarray(8, 20), envelope.subarray(20), concat(envelope.subarray(0, 8), chunkId));
  return { keyGeneration: envelope[7]!, compressed: (flags & 1) === 1, payload };
}

/** A chunk's plaintext: opened, then decompressed if it was compressed. Its length must be the one the manifest states. */
export async function openChunk(chunkKey: Uint8Array, chunkId: Uint8Array, envelope: Uint8Array, expectedLength: number): Promise<Uint8Array> {
  const opened = await openEnvelope(chunkKey, chunkId, envelope);
  if (expectedLength > MaxChunkBytes) {
    throw new FormatError("Chunk too large.");
  }
  let plain: Uint8Array;
  try {
    plain = opened.compressed ? decompress(opened.payload, new Uint8Array(expectedLength)) : opened.payload;
  } catch {
    throw new FormatError("A chunk doesn't decompress.");
  }
  if (plain.length !== expectedLength) {
    throw new FormatError("A chunk isn't the length its manifest states.");
  }
  return plain;
}
