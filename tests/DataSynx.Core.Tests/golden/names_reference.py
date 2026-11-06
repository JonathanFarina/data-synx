#!/usr/bin/env python3
"""Independent reference for DataSynx encrypted names v1 and version integrity v1 (encryption.md §4.4–4.5).

Encrypted name:
  plaintext = UTF-8(NFC(name)) || 0x80 || 0x00* (padded to a multiple of 32 bytes)
  sealed    = 0x01 || nonce(12) || AES-256-GCM(NameKey, plaintext, AAD) (ciphertext || tag)
  AAD       = "dsx/name/v1\\0" || 0x01 || nodeId || parentId      (IDs: RFC 4122 big-endian bytes)
Name index:
  HMAC-SHA256(NameIndexKey, UTF-8(NFC(fold(NFC(name)))))
  fold = Unicode full case folding (C+F; Python's str.casefold) plus one extra mapping, dotless i (U+0131) -> i,
  because it upper-cases to I and some file systems (NTFS) compare names by upper-casing. Checked exhaustively:
  it is the only character whose simple upper-case matches another's while their full folds differ.
Version integrity:
  fields = nodeId || versionId || manifestHash(32) || baseVersionId (zeros if none) || authorAccountId
  mac    = HMAC-SHA256(VersionMacKey, "dsx/version-mac/v1\\0" || fields)
  sig    = Ed25519(authorKey, "dsx/version-sig/v1\\0" || fields)

The vectors only use characters whose folding Python's Unicode data (15.1) and the C# table (Unicode 18.0,
scripts/gen-casefold-table.py) agree on: Unicode never changes an existing fold, it only adds new ones.
"""
import hashlib, hmac, json, os, unicodedata, uuid
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
from cryptography.hazmat.primitives import serialization

seq = lambda start, n: bytes((start + i * 29) % 256 for i in range(n))
nfc = lambda s: unicodedata.normalize("NFC", s)
uid = lambda s: uuid.UUID(s).bytes

def seal_name(key, node, parent, name, nonce):
    u = nfc(name).encode()
    padded = u + b"\x80" + b"\x00" * ((32 - (len(u) + 1) % 32) % 32)
    aad = b"dsx/name/v1\x00" + b"\x01" + uid(node) + uid(parent)
    return b"\x01" + nonce + AESGCM(key).encrypt(nonce, padded, aad)

EXTRA = {0x0131: "i"}

def fold_char(c):
    return EXTRA.get(ord(c), c.casefold())

def index_form(name):
    return nfc("".join(fold_char(c) for c in nfc(name)))

def name_index(key, name):
    return hmac.new(key, index_form(name).encode(), hashlib.sha256).digest()

NAME_KEY = seq(3, 32)
INDEX_KEY = seq(5, 32)
PARENT = "018f2c1e-0000-7000-8000-00000000f001"
NAMES = [
    ("ascii", "report.pdf"),
    ("nfd-input", "Café.txt"),                 # macOS-style NFD; stored as NFC "Café.txt"
    ("turkish-dotted-capital", "İstanbul.md"),   # İ
    ("turkish-dotless", "ısık"),             # ı
    ("sharp-s", "Straße"),
    ("capital-sharp-s", "STRAẞE"),
    ("emoji-zwj", "\U0001F468‍\U0001F469‍\U0001F467 family"),
    ("cjk", "文件夹"),
    ("31-bytes", "a" * 31),
    ("32-bytes", "b" * 32),
    ("255-bytes", "é" * 127 + "x"),            # 254 + 1 bytes
]
cases = []
for i, (label, name) in enumerate(NAMES):
    node = "018f2c1e-0000-7000-8000-%012x" % (0xa000 + i)
    nonce = seq(40 + i, 12)
    cases.append({
        "label": label, "name": name, "nfc": nfc(name), "nodeId": node, "parentId": PARENT,
        "nonce": nonce.hex(), "sealed": seal_name(NAME_KEY, node, PARENT, name, nonce).hex(),
        "indexForm": index_form(name), "index": name_index(INDEX_KEY, name).hex(),
    })

PAIRS = [
    ("Report.PDF", "report.pdf"), ("Café", "cafÉ"), ("Straße", "STRASSE"), ("Straße", "STRAẞE"),
    ("İstanbul", "istanbul"), ("İstanbul", "i̇stanbul"), ("ı", "I"), ("ı", "i"),
    ("ΣΑΣ", "σας"), ("K", "k"), ("ﬁle", "FILE"), ("\U0001F600", "\U0001F601"),
    ("\U00010400", "\U00010428"),  # Deseret capital/small (astral)
]
pairs = [{"a": a, "b": b, "same": index_form(a) == index_form(b)} for a, b in PAIRS]

MAC_KEY = seq(7, 32)
author = Ed25519PrivateKey.from_private_bytes(seq(9, 32))
author_pub = author.public_key().public_bytes(serialization.Encoding.Raw, serialization.PublicFormat.Raw)
versions = []
for label, base in [("first", None), ("edit", "018f2c1e-0000-7000-8000-00000000c001")]:
    f = dict(nodeId="018f2c1e-0000-7000-8000-00000000a0f0", versionId="018f2c1e-0000-7000-8000-00000000c00%d" % (1 if base is None else 2),
             manifestHash=seq(11, 32).hex(), baseVersionId=base, authorAccountId="018f2c1e-0000-7000-8000-00000000d001")
    body = uid(f["nodeId"]) + uid(f["versionId"]) + bytes.fromhex(f["manifestHash"]) + (uid(base) if base else bytes(16)) + uid(f["authorAccountId"])
    f["mac"] = hmac.new(MAC_KEY, b"dsx/version-mac/v1\x00" + body, hashlib.sha256).hexdigest()
    f["signature"] = author.sign(b"dsx/version-sig/v1\x00" + body).hex()
    f["label"] = label
    versions.append(f)

out = {
    "format": "names-v1 + version-integrity-v1", "unicode": unicodedata.unidata_version,
    "nameKey": NAME_KEY.hex(), "nameIndexKey": INDEX_KEY.hex(), "names": cases, "indexPairs": pairs,
    "versionMacKey": MAC_KEY.hex(), "authorPrivateKey": seq(9, 32).hex(), "authorPublicKey": author_pub.hex(), "versions": versions,
}
json.dump(out, open(os.path.join(os.path.dirname(__file__), "names-v1.json"), "w"), indent=1, ensure_ascii=False)
print("wrote names-v1.json:", len(cases), "names,", len(pairs), "pairs,", len(versions), "versions")
for p in pairs: print(" ", p)
