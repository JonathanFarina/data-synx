-- 0004: second-factor login challenges (F-3.4). When an account has MFA on, a correct password yields only a short-lived
-- challenge; the device is registered and a session created once the code is checked. The challenge token is stored
-- only as SHA-256, and attempts per challenge are capped.
CREATE TABLE mfa_challenges (
    token_hash            bytea       PRIMARY KEY CHECK (octet_length(token_hash) = 32),
    account_id            uuid        NOT NULL REFERENCES accounts (id) ON DELETE CASCADE,
    device_id             uuid        NOT NULL,
    device_enc_name       bytea       NOT NULL CHECK (octet_length(device_enc_name) BETWEEN 1 AND 512),
    device_platform       smallint    NOT NULL CHECK (device_platform BETWEEN 1 AND 4),
    device_x25519_pub     bytea       NOT NULL CHECK (octet_length(device_x25519_pub) = 32),
    device_ed25519_pub    bytea       NOT NULL CHECK (octet_length(device_ed25519_pub) = 32),
    attempts              smallint    NOT NULL DEFAULT 0 CHECK (attempts >= 0),
    created_at            timestamptz NOT NULL,
    expires_at            timestamptz NOT NULL CHECK (expires_at > created_at),
    used_at               timestamptz
);
CREATE INDEX mfa_challenges_account_idx ON mfa_challenges (account_id);
