-- dsx:contract (follows the F-7.5 release, schema 25): replaces object_deletions' reason CHECK with a looser one. Nothing
-- the previous release writes is refused by it.
-- 0026: account deletion (F-3.9, D-69). Asking to delete an account sets accounts.deletion_requested_at (0001) and signs
-- every device out; its shares and links are paused, not ended, so signing in within the grace period (7 days) and
-- choosing to keep the account puts everything back. After the grace period a worker ends its shares, queues every
-- stored object it owns for deletion, deletes its rows, and then checks that nothing is left.

-- Day 6: the reminder email went out.
ALTER TABLE accounts ADD COLUMN deletion_reminded_at timestamptz;
CREATE INDEX accounts_deletion_due ON accounts (deletion_requested_at) WHERE deletion_requested_at IS NOT NULL;

-- Signing in to an account that's waiting to be deleted: once the password (and second factor) check out, the client
-- gets this single-use token instead of a session. Keeping the account with it cancels the deletion and starts the
-- session for the device below. Stored only as SHA-256, short-lived.
CREATE TABLE account_keep_tokens (
    token_hash            bytea       PRIMARY KEY CHECK (octet_length(token_hash) = 32),
    account_id            uuid        NOT NULL REFERENCES accounts (id) ON DELETE CASCADE,
    device_id             uuid        NOT NULL,
    device_enc_name       bytea       NOT NULL CHECK (octet_length(device_enc_name) BETWEEN 1 AND 512),
    device_platform       smallint    NOT NULL CHECK (device_platform BETWEEN 1 AND 4),
    device_x25519_pub     bytea       NOT NULL CHECK (octet_length(device_x25519_pub) = 32),
    device_ed25519_pub    bytea       NOT NULL CHECK (octet_length(device_ed25519_pub) = 32),
    backup_codes_remaining smallint   CHECK (backup_codes_remaining >= 0),
    created_at            timestamptz NOT NULL,
    expires_at            timestamptz NOT NULL CHECK (expires_at > created_at),
    used_at               timestamptz
);
CREATE INDEX account_keep_tokens_account_idx ON account_keep_tokens (account_id);

-- Deleted accounts, from the purge until the check that nothing is left. No foreign key: the account's row is gone.
-- The address is kept only to send the last email, and cleared then.
CREATE TABLE account_deletions (
    account_id            uuid        PRIMARY KEY,
    email                 text        CHECK (email IS NULL OR char_length(email) BETWEEN 3 AND 320),
    requested_at          timestamptz NOT NULL,
    purged_at             timestamptz NOT NULL,
    ended_shares          uuid[]      NOT NULL DEFAULT '{}',   -- recipients' mounts still to send to their trash
    verified_at           timestamptz,                         -- nothing of the account left in the database or any store
    last_check_problem    text        CHECK (char_length(last_check_problem) <= 200)
);
CREATE INDEX account_deletions_unverified ON account_deletions (purged_at) WHERE verified_at IS NULL;

-- 5: an object of a deleted account.
ALTER TABLE object_deletions DROP CONSTRAINT object_deletions_reason_check;
ALTER TABLE object_deletions ADD CONSTRAINT object_deletions_reason_check CHECK (reason BETWEEN 1 AND 5);
