// Throughput of the primitives the link viewer leans on, in this browser (F-7.1's third criterion).
import { aesGcmOpen, aesGcmSeal, argon2, blake3Hash } from "../src/formats/crypto.js";

const mib = 1024 * 1024;
const data = new Uint8Array(16 * mib);
for (let i = 0; i < data.length; i += 65536) {
  globalThis.crypto.getRandomValues(data.subarray(i, i + 65536));
}
const key = new Uint8Array(32).fill(7), nonce = new Uint8Array(12).fill(9), aad = new Uint8Array(40);

async function rate(label: string, bytes: number, f: () => Promise<unknown>): Promise<[string, number]> {
  await f();
  const start = performance.now();
  await f();
  return [label, Math.round((bytes / mib) / ((performance.now() - start) / 1000))];
}

const sealed = await aesGcmSeal(key, nonce, data, aad);
const results = [
  await rate("aes-gcm-open MiB/s", data.length, () => aesGcmOpen(key, nonce, sealed, aad)),
  await rate("blake3 MiB/s", data.length, () => blake3Hash(data)),
  ["argon2id 64MiBx2 ms", await (async () => {
    const start = performance.now();
    await argon2(new Uint8Array(8), new Uint8Array(16), 64 * 1024, 2, 32);
    return Math.round(performance.now() - start);
  })()],
];
(globalThis as unknown as { benchResults: unknown }).benchResults = Object.fromEntries(results);
document.body.textContent = JSON.stringify(Object.fromEntries(results));
