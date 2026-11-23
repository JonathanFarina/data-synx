// Primitives. AES-GCM, HKDF, HMAC and SHA-256 come from WebCrypto (the browser's own, constant-time implementations);
// BLAKE3 and Argon2id, which WebCrypto lacks, from hash-wasm (WebAssembly builds of the reference C code).
import { argon2id, blake3 } from "hash-wasm";
import { type Bytes, concat, FormatError, fromHex, own, utf8 } from "./bytes.js";

const subtle = globalThis.crypto.subtle;

/** HKDF info as the formats build it: the label, then 0x00 and the context if there is one. */
export function info(label: string, context?: Uint8Array): Bytes {
  return context && context.length > 0 ? concat(utf8.encode(label), new Uint8Array([0]), context) : own(utf8.encode(label));
}

/** HKDF-SHA256 to 32 bytes (or <paramref name="length"/>). An empty salt is the RFC's default (zeros). */
export async function hkdf(ikm: Uint8Array, label: string, context?: Uint8Array, salt?: Uint8Array, length = 32): Promise<Bytes> {
  const key = await subtle.importKey("raw", own(ikm), "HKDF", false, ["deriveBits"]);
  const bits = await subtle.deriveBits({ name: "HKDF", hash: "SHA-256", salt: own(salt ?? new Uint8Array(0)), info: info(label, context) }, key, length * 8);
  return new Uint8Array(bits);
}

/** AES-256-GCM decryption of ciphertext ‖ tag. A wrong key, AAD or tampered data is a FormatError. */
export async function aesGcmOpen(key: Uint8Array, nonce: Uint8Array, sealed: Uint8Array, aad: Uint8Array): Promise<Bytes> {
  if (key.length !== 32 || nonce.length !== 12 || sealed.length < 16) {
    throw new FormatError("Bad AES-GCM input.");
  }
  const k = await subtle.importKey("raw", own(key), "AES-GCM", false, ["decrypt"]);
  try {
    return new Uint8Array(await subtle.decrypt({ name: "AES-GCM", iv: own(nonce), additionalData: own(aad), tagLength: 128 }, k, own(sealed)));
  } catch {
    throw new FormatError("Authentication failed: wrong key, or the data was changed.");
  }
}

/** AES-256-GCM encryption (tests and link creation only). */
export async function aesGcmSeal(key: Uint8Array, nonce: Uint8Array, plaintext: Uint8Array, aad: Uint8Array): Promise<Bytes> {
  const k = await subtle.importKey("raw", own(key), "AES-GCM", false, ["encrypt"]);
  return new Uint8Array(await subtle.encrypt({ name: "AES-GCM", iv: own(nonce), additionalData: own(aad), tagLength: 128 }, k, own(plaintext)));
}

export async function sha256(data: Uint8Array): Promise<Bytes> {
  return new Uint8Array(await subtle.digest("SHA-256", own(data)));
}

export async function hmacSha256(key: Uint8Array, data: Uint8Array): Promise<Bytes> {
  const k = await subtle.importKey("raw", own(key), { name: "HMAC", hash: "SHA-256" }, false, ["sign"]);
  return new Uint8Array(await subtle.sign("HMAC", k, own(data)));
}

export async function blake3Hash(data: Uint8Array): Promise<Bytes> {
  return fromHex(await blake3(data));
}

/** Argon2id with one lane (the formats' parameters), version 0x13. */
export async function argon2(password: Uint8Array, salt: Uint8Array, memoryKiB: number, iterations: number, length: number): Promise<Bytes> {
  const out = await argon2id({ password, salt, parallelism: 1, iterations, memorySize: memoryKiB, hashLength: length, outputType: "binary" });
  return own(out);
}
