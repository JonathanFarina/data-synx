#!/usr/bin/env python3
"""Independent reference for DataSynx share grants and public links v1 (PLAN F-1.10); encryption.md §4.7, §6.2.

Uses Python's `cryptography` (Ed25519, X25519, HKDF, AES-GCM, SHA-256) and argon2-cffi.
Run: python3 -I sharing_reference.py > sharing-v1.json

Share grant v1 (121 bytes, integers little-endian, IDs RFC 4122 big-endian):
  "DSXG" | 1 | shareId | nodeId | kind (1 folder, 2 file) | nodeKeyGeneration | role (1 viewer, 2 editor)
  | canReshare (0/1) | granterAccountId | recipientAccountId | recipientFingerprint[32] | createdAt i64 ms | expiresAt i64 ms (0 none)
  signature = Ed25519(granter, "dsx/share-grant/v1\\0" || grant)
  fingerprint = SHA-256("dsx/identity-fp/v1\\0" || x25519Pub || ed25519Pub)
Sealed node key v1 (93 bytes): 1 | ephPub | nonce | AES-256-GCM(k, nodeKey, AAD) | tag
  k   = HKDF-SHA256(X25519(eph, recipientPub), salt = ephPub || recipientPub, info = "dsx/share/seal/v1" || 0 || SHA-256(grant))
  AAD = 1 || "dsx/share/seal/v1\\0" || SHA-256(grant)
Safety number v1: see safety_number() below.
Public link: S (32 bytes, URL fragment base64url); with a password S' = HKDF(S || Argon2id(pw, salt, 32), "dsx/link/password/v1" || 0 || linkId)
  LinkKEK = HKDF(S', "dsx/link/kek/v1" || 0 || linkId); LinkAuth = HKDF(S', "dsx/link/auth/v1" || 0 || linkId); verifier = SHA-256(LinkAuth)
  wrapped node key = key wrap v1 (purpose 8 NodeByLink, subject nodeId, generation, wrapper linkId)
Link metadata v1 (F-6.7): what a link points at, for the viewer (the name lives under the parent's key, outside the link).
  key = HKDF(S', "dsx/link/meta/v1" || 0 || linkId); plaintext = kind (1 folder, 2 file) || UTF-8 NFC name || 0x80 || zeros to a multiple of 32
  sealed = 1 || nonce || AES-256-GCM(key, plaintext, AAD = 1 || "dsx/link/meta/v1\0" || linkId || nodeId)
"""
import base64, hashlib, json, struct, uuid
from argon2.low_level import hash_secret_raw, Type
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from cryptography.hazmat.primitives.kdf.hkdf import HKDF
from cryptography.hazmat.primitives.asymmetric.x25519 import X25519PrivateKey, X25519PublicKey
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey

seq = lambda start, n: bytes((start + i * 13) % 256 for i in range(n))
gid = lambda s: uuid.UUID(s).bytes
raw = lambda k: k.public_key().public_bytes(serialization.Encoding.Raw, serialization.PublicFormat.Raw)
info = lambda label, ctx=b"": label.encode() + (b"\x00" + ctx if ctx else b"")
hkdf = lambda ikm, label, ctx=b"", salt=None: HKDF(algorithm=hashes.SHA256(), length=32, salt=salt, info=info(label, ctx)).derive(ikm)

def wrap(kek, key, purpose, subject, generation, wrapper, nonce):
    aad = bytes([1]) + b"dsx/wrap/v1\x00" + bytes([purpose]) + gid(subject) + bytes([generation]) + gid(wrapper)
    return bytes([1]) + nonce + AESGCM(kek).encrypt(nonce, key, aad)

# Accounts (fixed keys)
granter_sign = Ed25519PrivateKey.from_private_bytes(seq(1, 32))
recip_agree = X25519PrivateKey.from_private_bytes(seq(2, 32))
recip_sign = Ed25519PrivateKey.from_private_bytes(seq(3, 32))
fp = hashlib.sha256(b"dsx/identity-fp/v1\x00" + raw(recip_agree) + raw(recip_sign)).digest()

def grant_bytes(g):
    return (b"DSXG" + bytes([1]) + gid(g["shareId"]) + gid(g["nodeId"]) + bytes([1 if g["folder"] else 2, g["generation"], g["role"], int(g["canReshare"])])
            + gid(g["granter"]) + gid(g["recipient"]) + fp + struct.pack("<qq", g["createdAt"], g["expiresAt"] or 0))

grants = []
for i, (label, folder, role, reshare, expires) in enumerate([("folder-editor-reshare", True, 2, True, None), ("file-viewer-expiring", False, 1, False, 1767225600000)]):
    g = dict(label=label, shareId="018f2c1e-0000-7000-8000-0000000051%02x" % i, nodeId="018f2c1e-0000-7000-8000-0000000052%02x" % i,
             folder=folder, generation=3 if folder else 0, role=role, canReshare=reshare,
             granter="018f2c1e-0000-7000-8000-00000000a001", recipient="018f2c1e-0000-7000-8000-00000000b001",
             createdAt=1762424400000, expiresAt=expires)
    gb = grant_bytes(g)
    node_key = seq(0x40 + i, 32)
    eph = X25519PrivateKey.from_private_bytes(seq(0x60 + i, 32))
    nonce = seq(0x70 + i, 12)
    gh = hashlib.sha256(gb).digest()
    k = hkdf(eph.exchange(X25519PublicKey.from_public_bytes(raw(recip_agree))), "dsx/share/seal/v1", gh, salt=raw(eph) + raw(recip_agree))
    sealed = bytes([1]) + raw(eph) + nonce + AESGCM(k).encrypt(nonce, node_key, bytes([1]) + b"dsx/share/seal/v1\x00" + gh)
    g.update(grant=gb.hex(), signature=granter_sign.sign(b"dsx/share-grant/v1\x00" + gb).hex(), nodeKey=node_key.hex(),
             sealedNodeKey=sealed.hex(), grantHash=gh.hex())
    grants.append(g)

links = []
for i, (label, password) in enumerate([("no-password", None), ("password", "correct horse ⚡ staple")]):
    S = seq(0x80 + i, 32)
    link_id = "018f2c1e-0000-7000-8000-0000000053%02x" % i
    node_id = "018f2c1e-0000-7000-8000-0000000054%02x" % i
    lid = gid(link_id)
    salt = seq(0x90 + i, 16) if password else None
    if password:
        stretched = hash_secret_raw(password.encode(), salt, time_cost=2, memory_cost=64 * 1024, parallelism=1, hash_len=32, type=Type.ID)
        root = hkdf(S + stretched, "dsx/link/password/v1", lid)
    else:
        root = S
    kek = hkdf(root, "dsx/link/kek/v1", lid)
    auth = hkdf(root, "dsx/link/auth/v1", lid)
    node_key = seq(0xa0 + i, 32)
    meta_name, meta_kind = ["Holiday photos", "Report \u00e9t\u00e9.pdf"][i], [1, 2][i]
    name_bytes = meta_name.encode()
    meta_plain = bytes([meta_kind]) + name_bytes + b"\x80" + bytes((32 - (len(name_bytes) + 2) % 32) % 32)
    meta_nonce = seq(0xc0 + i, 12)
    meta_aad = bytes([1]) + b"dsx/link/meta/v1\x00" + lid + gid(node_id)
    sealed_meta = bytes([1]) + meta_nonce + AESGCM(hkdf(root, "dsx/link/meta/v1", lid)).encrypt(meta_nonce, meta_plain, meta_aad)
    links.append(dict(metadataName=meta_name, metadataKind=meta_kind, sealedMetadata=sealed_meta.hex(), label=label, secret=S.hex(), fragment=base64.urlsafe_b64encode(S).rstrip(b"=").decode(), linkId=link_id,
                      nodeId=node_id, generation=1, password=password, salt=salt.hex() if salt else None,
                      memoryKiB=64 * 1024 if password else None, iterations=2 if password else None,
                      linkAuth=auth.hex(), verifier=hashlib.sha256(auth).hexdigest(), nodeKey=node_key.hex(),
                      wrappedNodeKey=wrap(kek, node_key, 8, node_id, 1, link_id, seq(0xb0 + i, 12)).hex()))

# Safety number v1 (F-6.1): per side SHA-256("dsx/safety-number/v1\0" || accountId || fingerprint); first 30 bytes as six
# 5-byte big-endian integers mod 100000, 5 digits each; the lower account ID's 30 digits first; 12 groups of 5.
def side(account, fingerprint):
    h = hashlib.sha256(b"dsx/safety-number/v1\x00" + gid(account) + fingerprint).digest()
    return "".join("%05d" % (int.from_bytes(h[i * 5:i * 5 + 5], "big") % 100000) for i in range(6))
def safety_number(a, fa, b, fb):
    digits = side(a, fa) + side(b, fb) if gid(a) <= gid(b) else side(b, fb) + side(a, fa)
    return " ".join(digits[i:i + 5] for i in range(0, 60, 5))
granter_x = X25519PrivateKey.from_private_bytes(seq(4, 32))
granter_fp = hashlib.sha256(b"dsx/identity-fp/v1\x00" + raw(granter_x) + raw(granter_sign)).digest()
granter_account, recipient_account = "018f2c1e-0000-7000-8000-00000000aa01", "018f2c1e-0000-7000-8000-00000000aa02"
safety = dict(accountA=recipient_account, fingerprintA=fp.hex(), accountB=granter_account, fingerprintB=granter_fp.hex(),
              number=safety_number(recipient_account, fp, granter_account, granter_fp))

print(json.dumps({"format": "sharing-v1", "safetyNumber": safety, "granterSigningPrivate": seq(1, 32).hex(), "granterSigningPublic": raw(granter_sign).hex(),
                  "recipientAgreementPrivate": seq(2, 32).hex(), "recipientAgreementPublic": raw(recip_agree).hex(),
                  "recipientSigningPrivate": seq(3, 32).hex(), "recipientSigningPublic": raw(recip_sign).hex(),
                  "recipientFingerprint": fp.hex(), "grants": grants, "links": links}, indent=1, ensure_ascii=False))
