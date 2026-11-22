#!/usr/bin/env python3
"""Independent reference for DataSynx key formats v1 (PLAN F-1.5); see docs/architecture/encryption.md §4.6–4.8.

Uses Python's `cryptography` (HKDF, AES-GCM, X25519) and argon2-cffi (Argon2 reference C implementation).
Produces keys-v1.json: expected derivations, and wrapped/sealed blobs (with fixed nonces) that the C#
implementation must reproduce or open exactly.
Run: python3 -I keys_reference.py <bip39-english.txt> > keys-v1.json
"""
import hashlib, json, sys, uuid
from argon2.low_level import hash_secret_raw, Type
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from cryptography.hazmat.primitives.kdf.hkdf import HKDF
from cryptography.hazmat.primitives.asymmetric.x25519 import X25519PrivateKey, X25519PublicKey

WORDS = open(sys.argv[1]).read().split()
assert len(WORDS) == 2048

def info(label, context=b""):
    return label.encode() + (b"\x00" + context if context else b"")

def hkdf(ikm, label, context=b"", salt=b"", length=32):
    return HKDF(algorithm=hashes.SHA256(), length=length, salt=salt or None, info=info(label, context)).derive(ikm)

def gid(s):  # GUID as RFC 4122 big-endian bytes
    return uuid.UUID(s).bytes

def h(b): return b.hex()

# Wrapped key record v1: version(1) || nonce(12) || ciphertext || tag(16)
# AAD = version || "dsx/wrap/v1" || 0x00 || purpose(1) || subjectId(16) || generation(1) || wrapperId(16)
PURPOSES = {"AmkByPassword": 1, "AmkByRecovery": 2, "IdentityAgreementByAmk": 3, "IdentitySigningByAmk": 4,
            "RootFolderByAmk": 5, "FolderByParent": 6, "FileByParent": 7}

def wrap(wrapping_key, key, purpose, subject, generation, wrapper, nonce):
    aad = bytes([1]) + b"dsx/wrap/v1\x00" + bytes([PURPOSES[purpose]]) + subject + bytes([generation]) + wrapper
    return bytes([1]) + nonce + AESGCM(wrapping_key).encrypt(nonce, key, aad)

def bip39(entropy):
    bits = "".join(f"{b:08b}" for b in entropy) + f"{hashlib.sha256(entropy).digest()[0]:08b}"[: len(entropy) * 8 // 32]
    return " ".join(WORDS[int(bits[i:i + 11], 2)] for i in range(0, len(bits), 11))

account = "018f2c1e-7a3b-7c4d-8e5f-0123456789ab"
acct = gid(account)
seq = lambda start, n: bytes((start + i) % 256 for i in range(n))

# --- Password: Argon2id(64) -> HKDF auth / kek (minimum production parameters) ---
password, salt, m, t = "correct horse battery staple", seq(16, 16), 64 * 1024, 2
stretched = hash_secret_raw(password.encode(), salt, time_cost=t, memory_cost=m, parallelism=1, hash_len=64, type=Type.ID, version=19)
auth_key, password_kek = hkdf(stretched, "dsx/auth/v1"), hkdf(stretched, "dsx/kek/v1")

# --- Recovery key ---
entropy = seq(0xA0, 32)
recovery_kek = hkdf(entropy, "dsx/rkek/v1", acct)

# --- Fixed key material ---
amk, root, folder, file_key = seq(1, 32), seq(40, 32), seq(80, 32), seq(120, 32)
folder_id, file_id = gid("018f2c1e-0000-7000-8000-00000000f01d"), gid("018f2c1e-0000-7000-8000-0000000f11e0")
root_id = gid("018f2c1e-0000-7000-8000-000000000001")
ident_x = X25519PrivateKey.from_private_bytes(seq(160, 32))
ident_x_pub = ident_x.public_key().public_bytes(serialization.Encoding.Raw, serialization.PublicFormat.Raw)

wraps = []
def add(name, wrapping_key, key, purpose, subject, generation, wrapper, nonce):
    wraps.append({"name": name, "purpose": purpose, "subjectId": str(uuid.UUID(bytes=subject)), "generation": generation,
                  "wrapperId": str(uuid.UUID(bytes=wrapper)), "wrappingKey": h(wrapping_key), "key": h(key),
                  "blob": h(wrap(wrapping_key, key, purpose, subject, generation, wrapper, nonce))})
add("amk-by-password", password_kek, amk, "AmkByPassword", acct, 0, acct, seq(200, 12))
add("amk-by-recovery", recovery_kek, amk, "AmkByRecovery", acct, 0, acct, seq(210, 12))
add("identity-agreement-by-amk", amk, seq(160, 32), "IdentityAgreementByAmk", acct, 0, acct, seq(220, 12))
add("root-by-amk", amk, root, "RootFolderByAmk", root_id, 0, acct, seq(230, 12))
add("folder-by-root", root, folder, "FolderByParent", folder_id, 0, root_id, seq(240, 12))
add("file-by-folder-gen3", folder, file_key, "FileByParent", file_id, 3, folder_id, seq(250, 12))

# --- Node derivations ---
chunk_id = seq(0x55, 32)
content = hkdf(file_key, "dsx/file/content/v1")
nodes = {"folderKey": h(folder), "nameKey": h(hkdf(folder, "dsx/folder/name/v1")),
         "nameIndexKey": h(hkdf(folder, "dsx/folder/name-index/v1")),
         "fileKey": h(file_key), "contentKey": h(content), "chunkIdKey": h(hkdf(file_key, "dsx/file/chunk-id/v1")),
         "manifestKey": h(hkdf(file_key, "dsx/file/manifest/v1")), "versionMacKey": h(hkdf(file_key, "dsx/file/version-mac/v1")),
         "chunkId": h(chunk_id), "chunkKey": h(hkdf(content, "dsx/chunk/v1", chunk_id))}

# --- Device approval: version(1) || ephemeralPub(32) || nonce(12) || ct || tag
# key = HKDF(X25519(eph, devicePub), salt = ephPub || devicePub, "dsx/device/approval/v1", context = accountId)
# AAD = version || "dsx/device/approval/v1" || 0x00 || accountId || devicePub
device = X25519PrivateKey.from_private_bytes(seq(0x30, 32))
device_pub = device.public_key().public_bytes(serialization.Encoding.Raw, serialization.PublicFormat.Raw)
eph = X25519PrivateKey.from_private_bytes(seq(0x70, 32))
eph_pub = eph.public_key().public_bytes(serialization.Encoding.Raw, serialization.PublicFormat.Raw)
k = hkdf(eph.exchange(X25519PublicKey.from_public_bytes(device_pub)), "dsx/device/approval/v1", acct, salt=eph_pub + device_pub)
aad = bytes([1]) + b"dsx/device/approval/v1\x00" + acct + device_pub
nonce = seq(0x90, 12)
sealed = bytes([1]) + eph_pub + nonce + AESGCM(k).encrypt(nonce, amk, aad)

# --- Device name seal v1: version(1) || nonce(12) || ct || tag; key = HKDF(AMK, "dsx/device/name/v1", context = accountId)
# plaintext = UTF-8 NFC name || 0x80 || zeros to a multiple of 32; AAD = version || "dsx/device/name/v1" || 0x00 || accountId || deviceId
device_id = gid("018f2c1e-7a3b-7c4d-8e5f-0123456789cd")
device_name = "Jon\u2019s MacBook Pro \u00e9"
name_bytes = device_name.encode("utf-8")
padded = name_bytes + b"\x80" + bytes((len(name_bytes) // 32 + 1) * 32 - len(name_bytes) - 1)
name_nonce = seq(0xA0, 12)
name_aad = bytes([1]) + b"dsx/device/name/v1\x00" + acct + device_id
sealed_name = bytes([1]) + name_nonce + AESGCM(hkdf(amk, "dsx/device/name/v1", acct)).encrypt(name_nonce, padded, name_aad)

print(json.dumps({
    "format": "DataSynx keys v1",
    "accountId": account,
    "password": {"password": password, "salt": h(salt), "memoryKiB": m, "iterations": t, "authKey": h(auth_key), "passwordKek": h(password_kek)},
    "recovery": {"entropy": h(entropy), "words": bip39(entropy), "recoveryKek": h(recovery_kek)},
    "amk": h(amk),
    "identityAgreementPrivate": h(seq(160, 32)), "identityAgreementPublic": h(ident_x_pub),
    "wraps": wraps,
    "nodes": nodes,
    "deviceApproval": {"devicePrivate": h(seq(0x30, 32)), "devicePublic": h(device_pub), "sealed": h(sealed), "amk": h(amk)},
    "deviceName": {"deviceId": str(uuid.UUID(bytes=device_id)), "name": device_name, "sealed": h(sealed_name)},
}, indent=1))
