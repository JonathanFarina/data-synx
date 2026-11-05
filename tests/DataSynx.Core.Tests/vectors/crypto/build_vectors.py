#!/usr/bin/env python3
"""Builds the crypto known-answer vector files used by DataSynx.Core.Tests (PLAN F-1.4).

Inputs (fetched 2026-11-05, see SOURCE.md): RFC 5869/7748/8032 text, NIST CAVP gcmtestvectors.zip,
Wycheproof testvectors_v1 JSON. Argon2id vectors are generated with argon2-cffi, which wraps the official
Argon2 reference C implementation (independent of libsodium, which DataSynx uses).

Usage: python3 -I build_vectors.py <input-dir> <output-dir>
"""
import json, re, sys, zipfile, hashlib
from pathlib import Path

src, out = Path(sys.argv[1]), Path(sys.argv[2])

def heading(text, title):
    """Offset of a section heading (at column 0, so the indented table of contents is skipped)."""
    return re.search(r"^" + re.escape(title), text, re.M).start()

def hexjoin(lines):
    return "".join(re.sub(r"[^0-9a-fA-F]", "", l) for l in lines).lower()

# ---------- RFC 5869 (HKDF-SHA256 test cases 1-3) ----------
def rfc5869():
    text = (src / "rfc5869.txt").read_text()
    cases = []
    for m in re.finditer(r"^A\.\d\.\s+Test Case (\d+)(.*?)(?=^A\.\d\.\s+Test Case|\Z)", text, re.S | re.M):
        body = m.group(2)
        if not re.search(r"Hash = SHA-256", body):
            continue
        def field(key):
            # Value runs from "key = 0x" to its "(N octets)" marker; empty fields read "(0 octets)".
            fm = re.search(rf"^\s+{key}\s+=\s+(?:0x)?([0-9a-f\s]*?)\s*\((\d+) octets\)", body, re.S | re.M)
            value = re.sub(r"\s", "", fm.group(1))
            assert len(value) == 2 * int(fm.group(2)), (key, value, fm.group(2))
            return value
        length = int(re.search(r"^\s+L\s+=\s+(\d+)", body, re.M).group(1))
        cases.append({"case": int(m.group(1)), "ikm": field("IKM"), "salt": field("salt"), "info": field("info"),
                      "length": length, "prk": field("PRK"), "okm": field("OKM")})
    assert [c["case"] for c in cases] == [1, 2, 3], cases
    assert all(len(c["okm"]) == 2 * c["length"] for c in cases)
    return cases

# ---------- RFC 7748 (X25519 §5.2 and §6.1) ----------
def rfc7748():
    text = (src / "rfc7748.txt").read_text()
    sec52 = text[heading(text, "5.2.  Test Vectors"):heading(text, "6.  Diffie-Hellman")]
    x25519 = sec52[:sec52.index("X448:")]
    scalar_mult = []
    for m in re.finditer(r"Input scalar:\s*([0-9a-f\s]+?)\n\s*Input scalar as a number.*?Input u-coordinate:\s*([0-9a-f\s]+?)\n\s*Input u-coordinate as a number.*?Output u-coordinate:\s*([0-9a-f\s]+?)\n", x25519, re.S):
        scalar_mult.append({"scalar": hexjoin([m.group(1)]), "u": hexjoin([m.group(2)]), "output": hexjoin([m.group(3)])})
    sec61 = text[heading(text, "6.1.  Curve25519"):heading(text, "6.2.  Curve448")]
    def grab(label):
        m = re.search(label + r":\s*\n((?:\s+[0-9a-f]+\n)+)", sec61)
        return hexjoin(m.group(1).splitlines())
    dh = {"alicePrivate": grab("Alice's private key, a"), "alicePublic": grab("Alice's public key, X25519\\(a, 9\\)"),
          "bobPrivate": grab("Bob's private key, b"), "bobPublic": grab("Bob's public key, X25519\\(b, 9\\)"),
          "shared": grab("Their shared secret, K")}
    assert len(scalar_mult) == 2 and all(len(v) == 64 for v in dh.values()), (scalar_mult, dh)
    return {"scalarMult": scalar_mult, "dh": dh}

# ---------- RFC 8032 (Ed25519 §7.1) ----------
def rfc8032():
    text = (src / "rfc8032.txt").read_text()
    sec = text[heading(text, "7.1.  Test Vectors for Ed25519"):heading(text, "7.2.  Test Vectors for Ed25519ctx")]
    # Remove page footers/headers so multi-page hex blocks are contiguous.
    sec = re.sub(r"\n+[^\n]*\[Page \d+\]\n\f\nRFC 8032[^\n]*\n+", "\n", sec)
    tests = []
    for m in re.finditer(r"-----(TEST [^\n]+?)\n(.*?)(?=-----TEST|\Z)", sec, re.S):
        lines = [l.strip() for l in m.group(2).splitlines()]
        fields, current = {}, None
        for line in lines:
            label = re.match(r"^(SECRET KEY|PUBLIC KEY|MESSAGE|SIGNATURE|ALGORITHM)\b.*:$", line)
            if label:
                current = label.group(1)
                fields[current] = ""
            elif current and re.fullmatch(r"[0-9a-f]+", line):
                fields[current] += line
            elif line:
                current = None
        tests.append({"name": m.group(1).strip(), "secretKey": fields["SECRET KEY"], "publicKey": fields["PUBLIC KEY"],
                      "message": fields.get("MESSAGE", ""), "signature": fields["SIGNATURE"]})
    assert len(tests) == 5 and all(len(t["signature"]) == 128 and len(t["secretKey"]) == 64 for t in tests), tests
    msg_lens = [len(t["message"]) // 2 for t in tests]
    assert msg_lens == [0, 1, 2, 1023, 64], msg_lens
    return tests

# ---------- NIST CAVP AES-256-GCM (IV 96 bits, tag 128 bits) ----------
def nist_gcm():
    z = zipfile.ZipFile(src / "gcm.zip")
    result = {}
    for name, kind in [("gcmEncryptExtIV256.rsp", "encrypt"), ("gcmDecrypt256.rsp", "decrypt")]:
        params, cases, case = {}, [], None
        for line in z.read(name).decode().splitlines():
            line = line.strip()
            if line.startswith("["):
                k, v = line.strip("[]").split(" = ")
                params[k] = int(v)
            elif line == "FAIL":
                case["fail"] = True
            elif " = " in line:
                k, _, v = line.partition(" = ")
                if k == "Count":
                    case = {"_iv": params["IVlen"], "_tag": params["Taglen"], "_key": params["Keylen"]}
                    cases.append(case)
                else:
                    case[k] = v
        keep = [c for c in cases if c["_iv"] == 96 and c["_tag"] == 128 and c["_key"] == 256]
        result[kind] = [{"key": c["Key"], "iv": c["IV"], "pt": c.get("PT", ""), "aad": c.get("AAD", ""), "ct": c.get("CT", ""),
                         "tag": c["Tag"], "fail": c.get("fail", False)} for c in keep]
    assert result["encrypt"] and result["decrypt"] and any(c["fail"] for c in result["decrypt"])
    return result

# ---------- Wycheproof (filtered to what DataSynx uses) ----------
def wycheproof():
    gcm = json.loads((src / "aes_gcm_test.json").read_text())
    gcm_cases = [dict(t, keySize=g["keySize"]) for g in gcm["testGroups"] if g["keySize"] == 256 and g["ivSize"] == 96 and g["tagSize"] == 128 for t in g["tests"]]
    x = json.loads((src / "x25519_test.json").read_text())
    x_cases = [t for g in x["testGroups"] if g.get("curve") == "curve25519" for t in g["tests"]]
    ed = json.loads((src / "ed25519_test.json").read_text())
    ed_cases = [dict(t, publicKey=g["publicKey"]["pk"]) for g in ed["testGroups"] for t in g["tests"]]
    hk = json.loads((src / "hkdf_sha256_test.json").read_text())
    hk_cases = [t for g in hk["testGroups"] for t in g["tests"]]
    return {"aesGcm": gcm_cases, "x25519": x_cases, "ed25519": ed_cases, "hkdfSha256": hk_cases}

# ---------- Argon2id KATs from the reference implementation (argon2-cffi) ----------
def argon2():
    from argon2.low_level import hash_secret_raw, Type
    sets = [
        ("small", b"password", bytes(range(16)), 8, 1, 32, 1),
        ("unicode-password", "pässwörd 🔑".encode(), bytes(range(16, 32)), 64, 2, 32, 1),
        ("datasynx-shape", b"correct horse battery staple", bytes(range(100, 116)), 16 * 1024, 3, 64, 1),
        ("long-output", b"x" * 100, b"\x00" * 16, 1024, 1, 128, 1),
    ]
    out_cases = []
    for name, pw, salt, m, t, length, p in sets:
        h = hash_secret_raw(secret=pw, salt=salt, time_cost=t, memory_cost=m, parallelism=p, hash_len=length, type=Type.ID, version=19)
        out_cases.append({"name": name, "password": pw.hex(), "salt": salt.hex(), "memoryKiB": m, "iterations": t,
                          "parallelism": p, "length": length, "output": h.hex()})
    return out_cases

out.mkdir(parents=True, exist_ok=True)
def write(name, obj):
    (out / name).write_text(json.dumps(obj, indent=1) + "\n")
write("rfc5869-hkdf-sha256.json", rfc5869())
write("rfc7748-x25519.json", rfc7748())
write("rfc8032-ed25519.json", rfc8032())
write("nist-aes256gcm.json", nist_gcm())
for k, v in wycheproof().items():
    write(f"wycheproof-{k}.json", v)
write("argon2id-reference.json", argon2())
for f in sorted(out.glob("*.json")):
    d = json.loads(f.read_text())
    n = sum(len(v) for v in d.values()) if isinstance(d, dict) else len(d)
    print(f"{f.name}: {n} cases, {f.stat().st_size // 1024} KiB")
