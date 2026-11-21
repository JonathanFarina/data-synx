-- 0012: the commit protocol (F-4.3): each version's chunk set, and idempotency keys.

-- Which chunks a version references (the refcount source for garbage collection, F-4.4/F-4.7). A version also records
-- the size and BLAKE3 digest of its set (sorted chunk IDs, concatenated), so a restore or copy can be checked against it.
CREATE TABLE version_chunks (
    account_id    uuid    NOT NULL,
    version_id    uuid    NOT NULL,
    chunk_id      bytea   NOT NULL CHECK (octet_length(chunk_id) = 32),
    PRIMARY KEY (account_id, version_id, chunk_id),
    FOREIGN KEY (account_id, version_id) REFERENCES versions (account_id, version_id) ON DELETE CASCADE
);
ALTER TABLE versions
    ADD COLUMN chunk_count       bigint  NOT NULL DEFAULT 0 CHECK (chunk_count >= 0),
    -- Default: the digest of the empty set, BLAKE3("").
    ADD COLUMN chunk_set_digest  bytea   NOT NULL DEFAULT '\xaf1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adc112b7cc9a93cae41f3262'::bytea
                                         CHECK (octet_length(chunk_set_digest) = 32);

-- A commit's idempotency key, the hash of its request and its reply, so a retry (a lost reply, a reconnect) gets the
-- original result instead of applying twice. Only successful commits are kept: a conflict applied nothing, so retrying
-- it simply evaluates again. Old keys are removed by the janitor (F-4.7).
CREATE TABLE commit_requests (
    account_id        uuid        NOT NULL REFERENCES accounts (id) ON DELETE CASCADE,
    idempotency_key   bytea       NOT NULL CHECK (octet_length(idempotency_key) = 16),
    request_hash      bytea       NOT NULL CHECK (octet_length(request_hash) = 32),
    response          bytea       NOT NULL,
    created_at        timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (account_id, idempotency_key)
);
CREATE INDEX commit_requests_age ON commit_requests (created_at);
