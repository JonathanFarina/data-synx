-- 0005: account recovery with the recovery key (F-3.5). StartRecovery issues a one-time challenge (stored as SHA-256,
-- 15 minutes, 5 attempts). If the account has two-factor on and the user has lost their phone and backup codes, an
-- emailed code (stored as SHA-256 bound to the challenge) can stand in for the second factor.
CREATE TABLE recovery_challenges (
    token_hash            bytea       PRIMARY KEY CHECK (octet_length(token_hash) = 32),
    account_id            uuid        NOT NULL REFERENCES accounts (id) ON DELETE CASCADE,
    email_code_hash       bytea       CHECK (email_code_hash IS NULL OR octet_length(email_code_hash) = 32),
    attempts              smallint    NOT NULL DEFAULT 0 CHECK (attempts >= 0),
    created_at            timestamptz NOT NULL,
    expires_at            timestamptz NOT NULL CHECK (expires_at > created_at),
    used_at               timestamptz
);
CREATE INDEX recovery_challenges_account_idx ON recovery_challenges (account_id);
