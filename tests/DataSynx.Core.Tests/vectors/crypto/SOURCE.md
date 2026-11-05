# Crypto test vectors (PLAN F-1.4)

Built by `build_vectors.py` from these sources (retrieved 2026-11-05). Every extracted RFC vector was also cross-checked against Python's `cryptography` / `hmac` libraries before being committed.

| File | Source | Filter |
|---|---|---|
| `rfc5869-hkdf-sha256.json` | RFC 5869 Appendix A, test cases 1–3 (SHA-256) | — |
| `rfc7748-x25519.json` | RFC 7748 §5.2 (X25519 scalar multiplication) and §6.1 (Diffie-Hellman) | X25519 only |
| `rfc8032-ed25519.json` | RFC 8032 §7.1 (Ed25519 TEST 1, 2, 3, 1024, SHA(abc)) | — |
| `nist-aes256gcm.json` | NIST CAVP `gcmtestvectors.zip`: `gcmEncryptExtIV256.rsp`, `gcmDecrypt256.rsp` | 256-bit key, 96-bit IV, 128-bit tag |
| `wycheproof-aesGcm.json` | C2SP/wycheproof `testvectors_v1/aes_gcm_test.json` (Apache-2.0) | 256-bit key, 96-bit IV, 128-bit tag |
| `wycheproof-hkdfSha256.json` | C2SP/wycheproof `testvectors_v1/hkdf_sha256_test.json` | — |
| `wycheproof-x25519.json` | C2SP/wycheproof `testvectors_v1/x25519_test.json` | curve25519 |
| `wycheproof-ed25519.json` | C2SP/wycheproof `testvectors_v1/ed25519_test.json` | — |
| `argon2id-reference.json` | Generated with argon2-cffi 25.1.0, which wraps the official Argon2 reference C implementation (phc-winner-argon2), independent of libsodium | parallelism 1, version 0x13 |

**Why not the RFC 9106 Argon2id vector:** RFC 9106 §5.3 uses parallelism 4 plus a secret and associated data. libsodium's Argon2id (which DataSynx uses) supports parallelism 1 only and has no secret/AD inputs, so that vector can't be run. Known-answer vectors from the reference implementation at parallelism 1 cover the same algorithm (decision D-34).
