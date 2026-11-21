-- 0013: upload and download coordination (F-4.4; storage-and-multicloud.md §2, sync-and-transfer.md §2).
-- The server only coordinates: packs go straight between clients and stores with tickets. It records where each pack
-- lives and which chunks are in it, so it can hand out download tickets, count references and, later, collect garbage.

-- A pack is one object in one store (Pack v1, encryption.md §4.2). Its index is plaintext (chunk IDs are already opaque),
-- so the server reads and checks it when the pack is confirmed.
CREATE TABLE packs (
    account_id     uuid        NOT NULL REFERENCES accounts (id) ON DELETE CASCADE,
    pack_id        uuid        NOT NULL,
    upload_id      uuid        NOT NULL,                                   -- the session that planned it
    store_id       text        NOT NULL REFERENCES stores (id),            -- where its ticket sends it (the account's write store then)
    object_key     text        NOT NULL CHECK (char_length(object_key) BETWEEN 1 AND 1024),
    size_bytes     bigint      NOT NULL CHECK (size_bytes > 0),
    checksum_sha256 bytea      NOT NULL CHECK (octet_length(checksum_sha256) = 32),
    checksum_md5   bytea       NOT NULL CHECK (octet_length(checksum_md5) = 16),
    state          smallint    NOT NULL CHECK (state BETWEEN 1 AND 2),     -- 1 planned (ticket issued), 2 stored (confirmed)
    index_hash     bytea       CHECK (octet_length(index_hash) = 32),
    live_bytes     bigint      NOT NULL DEFAULT 0 CHECK (live_bytes >= 0), -- bytes of chunks this pack is the home of
    created_at     timestamptz NOT NULL DEFAULT now(),
    confirmed_at   timestamptz,
    PRIMARY KEY (account_id, pack_id),
    CHECK ((state = 2) = (confirmed_at IS NOT NULL AND index_hash IS NOT NULL))
);

-- Where a pack's bytes are. One location today; several later (migration between stores, replicas).
CREATE TABLE pack_locations (
    account_id     uuid        NOT NULL,
    pack_id        uuid        NOT NULL,
    store_id       text        NOT NULL REFERENCES stores (id),
    object_key     text        NOT NULL CHECK (char_length(object_key) BETWEEN 1 AND 1024),
    verified_at    timestamptz,                                             -- when the store last confirmed it (scrub, F-4.9)
    PRIMARY KEY (account_id, pack_id, store_id),
    FOREIGN KEY (account_id, pack_id) REFERENCES packs (account_id, pack_id) ON DELETE CASCADE
);

-- Each stored chunk once per account: its home pack and position. refcount counts the versions referencing it
-- (version_chunks), kept in the same transaction as each commit; pinned_until protects chunks an open upload relies on.
CREATE TABLE chunks (
    account_id     uuid        NOT NULL REFERENCES accounts (id) ON DELETE CASCADE,
    chunk_id       bytea       NOT NULL CHECK (octet_length(chunk_id) = 32),
    pack_id        uuid        NOT NULL,
    "offset"       bigint      NOT NULL CHECK ("offset" >= 0),
    length         integer     NOT NULL CHECK (length > 0),
    refcount       integer     NOT NULL DEFAULT 0 CHECK (refcount >= 0),
    pinned_until   timestamptz,
    created_at     timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (account_id, chunk_id),
    FOREIGN KEY (account_id, pack_id) REFERENCES packs (account_id, pack_id)
);
CREATE INDEX chunks_by_pack ON chunks (account_id, pack_id);

-- An upload session: one new version's worth of chunks and manifest pages, until it's committed or expires.
CREATE TABLE upload_sessions (
    account_id     uuid        NOT NULL REFERENCES accounts (id) ON DELETE CASCADE,
    upload_id      uuid        NOT NULL,
    node_id        uuid        NOT NULL,
    version_id     uuid        NOT NULL,
    device_id      uuid,
    created_at     timestamptz NOT NULL DEFAULT now(),
    expires_at     timestamptz NOT NULL,
    committed_at   timestamptz,
    PRIMARY KEY (account_id, upload_id),
    UNIQUE (account_id, version_id)
);
CREATE INDEX upload_sessions_expiry ON upload_sessions (expires_at) WHERE committed_at IS NULL;

-- The chunks a session's version declares (from PrepareUpload).
CREATE TABLE upload_session_chunks (
    account_id     uuid        NOT NULL,
    upload_id      uuid        NOT NULL,
    chunk_id       bytea       NOT NULL CHECK (octet_length(chunk_id) = 32),
    PRIMARY KEY (account_id, upload_id, chunk_id),
    FOREIGN KEY (account_id, upload_id) REFERENCES upload_sessions (account_id, upload_id) ON DELETE CASCADE
);

-- Pages of a paged manifest (encryption.md §4.3): objects of their own, sealed to their version.
CREATE TABLE manifest_pages (
    account_id     uuid        NOT NULL,
    version_id     uuid        NOT NULL,
    page_index     integer     NOT NULL CHECK (page_index >= 0),
    upload_id      uuid        NOT NULL,
    store_id       text        NOT NULL REFERENCES stores (id),
    object_key     text        NOT NULL CHECK (char_length(object_key) BETWEEN 1 AND 1024),
    size_bytes     bigint      NOT NULL CHECK (size_bytes > 0),
    checksum_sha256 bytea      NOT NULL CHECK (octet_length(checksum_sha256) = 32),
    checksum_md5   bytea       NOT NULL CHECK (octet_length(checksum_md5) = 16),
    verified_at    timestamptz,                                             -- the store confirmed it, before commit
    PRIMARY KEY (account_id, version_id, page_index)
);
