-- 0023: public links (F-6.7, encryption.md §6.2). The server keeps SHA-256(LinkAuth), the node key wrapped under LinkKEK
-- and the client-sealed metadata: it can open none of them, because each needs the secret in the URL fragment.
CREATE TABLE links (
    link_id               uuid        PRIMARY KEY,                       -- client-chosen; the HKDF context of every link key
    owner_account_id      uuid        NOT NULL REFERENCES accounts (id) ON DELETE CASCADE,
    node_id               uuid        NOT NULL,
    created_by            uuid        NOT NULL REFERENCES accounts (id) ON DELETE CASCADE,   -- the owner, or a re-sharer
    via_share_id          uuid        REFERENCES shares (share_id) ON DELETE CASCADE,        -- a link made through a share
    wrapped_node_key      bytea       NOT NULL CHECK (octet_length(wrapped_node_key) = 61),
    key_generation        smallint    NOT NULL CHECK (key_generation BETWEEN 0 AND 255),
    auth_hash             bytea       NOT NULL CHECK (octet_length(auth_hash) = 32),
    password_salt         bytea       CHECK (password_salt IS NULL OR octet_length(password_salt) = 16),
    password_memory_kib   integer,
    password_iterations   integer,
    download_only         boolean     NOT NULL,
    sealed_metadata       bytea       NOT NULL CHECK (octet_length(sealed_metadata) BETWEEN 61 AND 1024),
    created_at            timestamptz NOT NULL,
    expires_at            timestamptz,
    revoked_at            timestamptz,
    taken_down_at         timestamptz,
    opens                 bigint      NOT NULL DEFAULT 0,
    FOREIGN KEY (owner_account_id, node_id) REFERENCES nodes (account_id, node_id) ON DELETE CASCADE,
    CHECK ((password_salt IS NULL) = (password_memory_kib IS NULL) AND (password_salt IS NULL) = (password_iterations IS NULL)),
    CHECK (password_memory_kib IS NULL OR password_memory_kib BETWEEN 65536 AND 1048576),
    CHECK (password_iterations IS NULL OR password_iterations BETWEEN 2 AND 10)
);
CREATE INDEX links_owned ON links (owner_account_id, created_at DESC);
CREATE INDEX links_created ON links (created_by, created_at DESC);

-- What an opened link is allowed for a while: a bearer token, stored only as its hash.
CREATE TABLE link_sessions (
    token_hash   bytea       PRIMARY KEY CHECK (octet_length(token_hash) = 32),
    link_id      uuid        NOT NULL REFERENCES links (link_id) ON DELETE CASCADE,
    access_id    bigint      NOT NULL,
    expires_at   timestamptz NOT NULL
);
CREATE INDEX link_sessions_expiry ON link_sessions (expires_at);

-- When a link was opened, from roughly where (a /24 or /48 network, never an address), and how much it downloaded.
CREATE TABLE link_access_log (
    id                bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    link_id           uuid        NOT NULL REFERENCES links (link_id) ON DELETE CASCADE,
    at                timestamptz NOT NULL,
    ip_prefix         text,
    user_agent_class  text        NOT NULL,
    bytes             bigint      NOT NULL DEFAULT 0
);
CREATE INDEX link_access_by_link ON link_access_log (link_id, at DESC, id DESC);
