-- 0001: accounts, identity keys, devices, sessions, MFA and the security audit log (F-3.1).
-- Zero knowledge: the server stores only what encryption.md §2 and §5 allow. That is a peppered verifier of the
-- AuthKey, wrapped keys it can't open, and public keys. Byte lengths are enforced here, so a buggy or hostile client
-- can't store malformed key material.

CREATE TABLE accounts (
    id                        uuid        PRIMARY KEY,                    -- client-generated UUIDv7, bound into key-wrap contexts
    email                     text        NOT NULL CHECK (char_length(email) BETWEEN 3 AND 320),
    email_normalized          text        NOT NULL UNIQUE                  -- lower-cased by the API; uniqueness is case-insensitive
                                          CHECK (email_normalized = lower(email_normalized) AND char_length(email_normalized) BETWEEN 3 AND 320),
    email_verified_at         timestamptz,
    kdf_algorithm             smallint    NOT NULL DEFAULT 1 CHECK (kdf_algorithm = 1),  -- 1 = Argon2id
    kdf_salt                  bytea       NOT NULL CHECK (octet_length(kdf_salt) = 16),
    kdf_memory_kib            integer     NOT NULL CHECK (kdf_memory_kib BETWEEN 65536 AND 1048576),  -- D-34 floor and cap
    kdf_iterations            integer     NOT NULL CHECK (kdf_iterations BETWEEN 2 AND 10),
    auth_verifier             bytea       NOT NULL CHECK (octet_length(auth_verifier) = 32),         -- HMAC-SHA256(pepper, AuthKey)
    auth_pepper_id            text        NOT NULL CHECK (char_length(auth_pepper_id) BETWEEN 1 AND 64),
    wrapped_amk_password      bytea       NOT NULL CHECK (octet_length(wrapped_amk_password) BETWEEN 32 AND 512),
    wrapped_amk_recovery      bytea       NOT NULL CHECK (octet_length(wrapped_amk_recovery) BETWEEN 32 AND 512),
    identity_x25519_pub       bytea       NOT NULL CHECK (octet_length(identity_x25519_pub) = 32),
    identity_ed25519_pub      bytea       NOT NULL CHECK (octet_length(identity_ed25519_pub) = 32),
    wrapped_identity_x25519   bytea       NOT NULL CHECK (octet_length(wrapped_identity_x25519) BETWEEN 32 AND 512),
    wrapped_identity_ed25519  bytea       NOT NULL CHECK (octet_length(wrapped_identity_ed25519) BETWEEN 32 AND 512),
    root_folder_id            uuid        NOT NULL UNIQUE,
    root_folder_generation    smallint    NOT NULL CHECK (root_folder_generation BETWEEN 0 AND 255),
    wrapped_root_folder_key   bytea       NOT NULL CHECK (octet_length(wrapped_root_folder_key) BETWEEN 32 AND 512),
    key_material_version      integer     NOT NULL DEFAULT 1 CHECK (key_material_version >= 1),  -- optimistic concurrency for password change / recovery
    quota_bytes_override      bigint      CHECK (quota_bytes_override >= 0),
    suspended_at              timestamptz,
    deletion_requested_at     timestamptz,
    created_at                timestamptz NOT NULL DEFAULT now(),
    updated_at                timestamptz NOT NULL DEFAULT now()
);

-- Every identity key pair an account has published, so old grants and version signatures stay verifiable.
CREATE TABLE identity_key_history (
    account_id            uuid        NOT NULL REFERENCES accounts (id) ON DELETE CASCADE,
    x25519_pub            bytea       NOT NULL CHECK (octet_length(x25519_pub) = 32),
    ed25519_pub           bytea       NOT NULL CHECK (octet_length(ed25519_pub) = 32),
    valid_from            timestamptz NOT NULL DEFAULT now(),
    valid_to              timestamptz CHECK (valid_to IS NULL OR valid_to > valid_from),
    PRIMARY KEY (account_id, valid_from)
);

CREATE TABLE devices (
    id                    uuid        PRIMARY KEY,
    account_id            uuid        NOT NULL REFERENCES accounts (id) ON DELETE CASCADE,
    enc_name              bytea       NOT NULL CHECK (octet_length(enc_name) BETWEEN 1 AND 512),  -- sealed on the client: the server never sees device names
    platform              smallint    NOT NULL CHECK (platform BETWEEN 1 AND 4),                   -- 1 macOS, 2 Windows, 3 web, 4 CLI
    x25519_pub            bytea       NOT NULL CHECK (octet_length(x25519_pub) = 32),
    ed25519_pub           bytea       NOT NULL CHECK (octet_length(ed25519_pub) = 32),
    approved_at           timestamptz,
    created_at            timestamptz NOT NULL DEFAULT now(),
    last_seen_at          timestamptz,
    revoked_at            timestamptz
);
CREATE INDEX devices_account_idx ON devices (account_id);

-- Refresh-token sessions: tokens are stored hashed, rotated on every use, with reuse detection per family (F-3.3).
CREATE TABLE sessions (
    id                    uuid        PRIMARY KEY,
    account_id            uuid        NOT NULL REFERENCES accounts (id) ON DELETE CASCADE,
    device_id             uuid        NOT NULL REFERENCES devices (id) ON DELETE CASCADE,
    family_id             uuid        NOT NULL,
    refresh_hash          bytea       NOT NULL UNIQUE CHECK (octet_length(refresh_hash) = 32),
    created_at            timestamptz NOT NULL DEFAULT now(),
    expires_at            timestamptz NOT NULL,
    replaced_at           timestamptz,
    revoked_at            timestamptz,
    revoke_reason         smallint    CHECK (revoke_reason BETWEEN 1 AND 10),
    CHECK (expires_at > created_at)
);
CREATE INDEX sessions_account_idx ON sessions (account_id);
CREATE INDEX sessions_family_idx ON sessions (family_id);

CREATE TABLE mfa_totp (
    account_id            uuid        PRIMARY KEY REFERENCES accounts (id) ON DELETE CASCADE,
    secret_enc            bytea       NOT NULL CHECK (octet_length(secret_enc) BETWEEN 32 AND 1024),  -- server-secret envelope (F-2.6)
    confirmed_at          timestamptz,
    last_used_step        bigint,                                                                  -- replay protection
    created_at            timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE mfa_backup_codes (
    account_id            uuid        NOT NULL REFERENCES accounts (id) ON DELETE CASCADE,
    code_hash             bytea       NOT NULL CHECK (octet_length(code_hash) = 32),
    used_at               timestamptz,
    PRIMARY KEY (account_id, code_hash)
);

-- Security events shown to the user (login, new device, MFA or password change, recovery, revocations, shares, links).
CREATE TABLE audit_log (
    id                    bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    account_id            uuid        NOT NULL REFERENCES accounts (id) ON DELETE CASCADE,
    device_id             uuid,
    event                 smallint    NOT NULL CHECK (event BETWEEN 1 AND 1000),
    ip_prefix             cidr,                                                                     -- truncated (/24, /48), never a full address
    details               jsonb,
    at                    timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX audit_log_account_at_idx ON audit_log (account_id, at DESC);
