#!/usr/bin/env python3
"""Independent reference implementation of DataSynx FastCDC v1 (docs: src/DataSynx.Core/Chunking).

Generates the golden vectors in fastcdc-v1.json, which the C# implementation must reproduce exactly.
Run: python3 -I fastcdc_reference.py > fastcdc-v1.json
"""
import hashlib, json

MASK64 = (1 << 64) - 1

def gear_table():
    return [int.from_bytes(hashlib.sha256(b"DataSynx/FastCDC/gear/v1" + i.to_bytes(4, "big")).digest()[:8], "little")
            for i in range(256)]

def spread_mask(bits):
    m = 0
    for i in range(bits):
        m |= 1 << (63 - (i * 48 // bits))
    return m

def test_data(seed, length):
    """xorshift64* stream, 8 little-endian bytes per step (seed must be non-zero)."""
    x, out = seed, bytearray()
    while len(out) < length:
        x ^= x >> 12; x ^= (x << 25) & MASK64; x ^= x >> 27
        out += ((x * 0x2545F4914F6CDD1D) & MASK64).to_bytes(8, "little")
    return bytes(out[:length])

def cut_point(data, start, end, p, gear):
    n = end - start
    mn, avg, mx, nc = p
    if n <= mn:
        return n
    n = min(n, mx)
    bits = avg.bit_length() - 1
    ms, ml = spread_mask(bits + nc), spread_mask(bits - nc)
    barrier = min(avg, n)
    fp, i = 0, mn
    while i < barrier:
        fp = ((fp << 1) + gear[data[start + i]]) & MASK64
        if fp & ms == 0:
            return i + 1
        i += 1
    while i < n:
        fp = ((fp << 1) + gear[data[start + i]]) & MASK64
        if fp & ml == 0:
            return i + 1
        i += 1
    return n

def chunk_lengths(data, p):
    gear, pos, out = gear_table(), 0, []
    while pos < len(data):
        c = cut_point(data, pos, len(data), p, gear)
        out.append(c); pos += c
    return out

def vector(name, p, seed, length):
    data = test_data(seed, length)
    lengths = chunk_lengths(data, p)
    return {
        "name": name, "minSize": p[0], "averageSize": p[1], "maxSize": p[2], "normalizationLevel": p[3],
        "seed": seed, "length": length,
        "dataSha256": hashlib.sha256(data).hexdigest(),
        "chunkCount": len(lengths),
        "chunkLengths": lengths,
    }

if __name__ == "__main__":
    gear = gear_table()
    print(json.dumps({
        "format": "DataSynx FastCDC v1",
        "gearTableSha256": hashlib.sha256(b"".join(g.to_bytes(8, "little") for g in gear)).hexdigest(),
        "vectors": [
            vector("small-params-nc2", (256, 1024, 4096, 2), 1, 1 << 20),
            vector("small-params-nc0", (256, 1024, 4096, 0), 7, 1 << 20),
            vector("small-params-nc3-tiny-tail", (128, 512, 2048, 3), 42, 300_001),
            vector("default-params", (512 * 1024, 2 * 1024 * 1024, 8 * 1024 * 1024, 2), 2, 24 * 1024 * 1024),
            vector("below-min", (512 * 1024, 2 * 1024 * 1024, 8 * 1024 * 1024, 2), 3, 1000),
        ],
    }, indent=1))
