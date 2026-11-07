-- 0006: approving a new device from a signed-in one, without a password (F-3.6). The new device asks; a signed-in
-- device of the account approves by sealing the AMK to the new device's X25519 key (opaque to the server); the new
-- device collects the seal and a session with its poll token. Requests for unknown addresses are stored too, with no
-- account, so they behave exactly like real requests that nobody approves.
CREATE TABLE device_approvals (
    id                    uuid        PRIMARY KEY,
    poll_token_hash       bytea       NOT NULL UNIQUE CHECK (octet_length(poll_token_hash) = 32),
    account_id            uuid        REFERENCES accounts (id) ON DELETE CASCADE,
    device_id             uuid        NOT NULL,
    device_platform       smallint    NOT NULL CHECK (device_platform BETWEEN 1 AND 4),
    device_x25519_pub     bytea       NOT NULL CHECK (octet_length(device_x25519_pub) = 32),
    device_ed25519_pub    bytea       NOT NULL CHECK (octet_length(device_ed25519_pub) = 32),
    status                smallint    NOT NULL DEFAULT 1 CHECK (status BETWEEN 1 AND 4),  -- 1 pending, 2 approved, 3 denied, 4 collected
    sealed_amk            bytea       CHECK (sealed_amk IS NULL OR octet_length(sealed_amk) = 93),
    decided_by_device     uuid        REFERENCES devices (id) ON DELETE SET NULL,
    created_at            timestamptz NOT NULL,
    expires_at            timestamptz NOT NULL CHECK (expires_at > created_at),
    decided_at            timestamptz,
    collected_at          timestamptz,
    CONSTRAINT device_approvals_seal_only_while_approved CHECK ((status = 2) = (sealed_amk IS NOT NULL))
);
CREATE UNIQUE INDEX device_approvals_open_device ON device_approvals (device_id) WHERE status IN (1, 2);
CREATE INDEX device_approvals_account_pending ON device_approvals (account_id) WHERE status = 1;

ALTER TABLE devices ADD COLUMN approved_by_device uuid REFERENCES devices (id) ON DELETE SET NULL;
