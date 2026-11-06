#!/usr/bin/env python3
"""Independent reference for the DataSynx chunk envelope v1 (encryption.md §4.1), using `cryptography`.

envelope = header(8) || nonce(12) || ciphertext || tag(16)
header   = "DSXC" || version(1)=1 || algorithm(1)=1 (AES-256-GCM) || flags(1) (bit0 = zstd) || keyGeneration(1)
AAD      = header || chunkId(32)
Run: python3 -I envelope_reference.py > chunk-envelope-v1.json
"""
import json
from cryptography.hazmat.primitives.ciphers.aead import AESGCM

seq = lambda start, n: bytes((start + i * 7) % 256 for i in range(n))

def envelope(key, chunk_id, generation, compressed, payload, nonce):
    header = b"DSXC" + bytes([1, 1, 1 if compressed else 0, generation])
    return header + nonce + AESGCM(key).encrypt(nonce, payload, header + chunk_id)

cases = []
for name, generation, compressed, payload in [
    ("empty", 0, False, b""),
    ("small-plain", 0, False, b"hello, DataSynx"),
    ("compressed-flag", 0, True, seq(3, 1000)),
    ("generation-7", 7, False, seq(9, 4096)),
    ("4k-compressed-gen255", 255, True, seq(11, 4096)),
]:
    key, chunk_id, nonce = seq(len(name), 32), seq(100 + len(name), 32), seq(200 + len(name), 12)
    cases.append({"name": name, "key": key.hex(), "chunkId": chunk_id.hex(), "keyGeneration": generation,
                  "compressed": compressed, "nonce": nonce.hex(), "payload": payload.hex(),
                  "envelope": envelope(key, chunk_id, generation, compressed, payload, nonce).hex()})
print(json.dumps({"format": "DataSynx chunk envelope v1", "cases": cases}, indent=1))
