#!/usr/bin/env python3
"""Independent reference for the DataSynx pack format v1 (encryption.md §4.2), using the official blake3 binding.

pack    = envelope_0 || ... || envelope_{n-1} || index || trailer
index   = n x ( chunkId(32) || offset(u64 LE) || length(u32 LE) )      44 bytes per entry, in offset order
trailer = entryCount(u32 LE) || BLAKE3(index)(32) || version(1)=1 || "DSXP"   41 bytes
Run: python3 -I pack_reference.py > pack-v1.json
"""
import json, struct
from blake3 import blake3

seq = lambda start, n: bytes((start + i * 13) % 256 for i in range(n))

def fake_envelope(payload_len, gen, seed):
    # Structurally valid v1 envelope header; the encrypted body is opaque to the pack layer.
    return b"DSXC" + bytes([1, 1, 0, gen]) + seq(seed, 12 + payload_len + 16)

def pack(entries):
    data, index, offset = b"", b"", 0
    for chunk_id, env in entries:
        data += env
        index += chunk_id + struct.pack("<QI", offset, len(env))
        offset += len(env)
    trailer = struct.pack("<I", len(entries)) + blake3(index).digest() + bytes([1]) + b"DSXP"
    return data + index + trailer

cases = []
for name, specs in [("single", [(0, 0)]), ("three", [(10, 0), (0, 1), (300, 2)]), ("many", [(i * 5, i % 3) for i in range(20)])]:
    entries = [(seq(50 + i, 32), fake_envelope(plen, gen, 90 + i)) for i, (plen, gen) in enumerate(specs)]
    cases.append({"name": name,
                  "entries": [{"chunkId": cid.hex(), "envelope": env.hex()} for cid, env in entries],
                  "pack": pack(entries).hex()})
print(json.dumps({"format": "DataSynx pack v1", "cases": cases}, indent=1))
