#!/usr/bin/env python3
"""Independent reference for the DataSynx file manifest v1 (encryption.md §4.3).

Root body (plaintext, then sealed):
  "DSXM" | version u8=1 | fileSize u64 | fileHash[32] | mtimeUnixMs i64 | attributes u32 | chunkCount u64
  | xattrCount u16 | xattrCount x (nameLen u16 | name utf8 | valueLen u32 | value)
  | layout u8 (0 inline, 1 paged)
  | inline: chunkCount x (chunkId[32] | length u32)
  | paged : pageCount u32 | pageCount x (entryCount u32 | BLAKE3(sealedPage)[32])
Sealed root = nonce || AES-256-GCM(manifestKey, body, AAD = "dsx/manifest/v1\\0" | nodeId | versionId)
Page body   = entries x (chunkId[32] | length u32)
Sealed page = nonce || AES-256-GCM(manifestKey, page, AAD = "dsx/manifest-page/v1\\0" | nodeId | versionId | pageIndex u32)
All integers little-endian; IDs are RFC 4122 big-endian GUID bytes.
"""
import json, struct, uuid
from blake3 import blake3
from cryptography.hazmat.primitives.ciphers.aead import AESGCM

seq = lambda start, n: bytes((start + i * 17) % 256 for i in range(n))

def body(size, fhash, mtime, attrs, chunks, xattrs, pages):
    b = b"DSXM" + bytes([1]) + struct.pack("<Q", size) + fhash + struct.pack("<qIQ", mtime, attrs, len(chunks))
    b += struct.pack("<H", len(xattrs))
    for name, value in xattrs:
        n = name.encode()
        b += struct.pack("<H", len(n)) + n + struct.pack("<I", len(value)) + value
    if pages is None:
        b += bytes([0]) + b"".join(cid + struct.pack("<I", ln) for cid, ln in chunks)
    else:
        b += bytes([1]) + struct.pack("<I", len(pages)) + b"".join(struct.pack("<I", cnt) + h for cnt, h in pages)
    return b

def case(name, n_chunks, page_size, key_seed, nonce_seed):
    key = seq(key_seed, 32)
    node, version = uuid.UUID(int=0x018f2c1e000070008000000000000a00 + key_seed).bytes, uuid.UUID(int=0x018f2c1e000070008000000000000b00 + key_seed).bytes
    chunks = [(seq(30 + i, 32), 1000 + i * 3) for i in range(n_chunks)]
    size = sum(l for _, l in chunks)
    fhash, mtime, attrs = seq(77, 32), 1762424400123, 0o100644
    xattrs = [("com.apple.quarantine", b"0081;6533;Safari;"), ("user.tag", b"")]
    sealed_pages, page_meta = [], None
    if page_size is not None:
        page_meta = []
        for p in range(0, n_chunks, page_size):
            entries = chunks[p:p + page_size]
            idx = p // page_size
            nonce = seq(nonce_seed + 1 + idx, 12)
            aad = b"dsx/manifest-page/v1\x00" + node + version + struct.pack("<I", idx)
            sealed = nonce + AESGCM(key).encrypt(nonce, b"".join(c + struct.pack("<I", l) for c, l in entries), aad)
            sealed_pages.append(sealed.hex())
            page_meta.append((len(entries), blake3(sealed).digest()))
    root_nonce = seq(nonce_seed, 12)
    root = root_nonce + AESGCM(key).encrypt(root_nonce, body(size, fhash, mtime, attrs, chunks, xattrs, page_meta),
                                            b"dsx/manifest/v1\x00" + node + version)
    return {"name": name, "key": key.hex(), "nodeId": str(uuid.UUID(bytes=node)), "versionId": str(uuid.UUID(bytes=version)),
            "fileSize": size, "fileHash": fhash.hex(), "mtimeUnixMs": mtime, "attributes": attrs,
            "xattrs": [{"name": n, "value": v.hex()} for n, v in xattrs],
            "chunks": [{"chunkId": c.hex(), "length": l} for c, l in chunks],
            "sealedRoot": root.hex(), "sealedPages": sealed_pages}

print(json.dumps({"format": "DataSynx manifest v1", "cases": [
    case("inline-5", 5, None, 1, 10),
    case("paged-7-by-3", 7, 3, 2, 40),
]}, indent=1))
