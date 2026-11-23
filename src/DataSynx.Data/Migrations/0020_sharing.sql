-- 0020: shares between accounts (F-6.2). A share is a signed grant (Share grant v1, encryption.md §4.7) plus the node key
-- sealed to the recipient's identity key; the server checks the signature and the fields it can see but can't open the
-- key. An invite to an address with no account has no grant until the owner's client completes it.

CREATE TABLE shares (
    share_id              uuid        PRIMARY KEY,                       -- client-chosen; inside the grant
    owner_account_id      uuid        NOT NULL REFERENCES accounts (id) ON DELETE CASCADE,
    node_id               uuid        NOT NULL,                          -- in the owner's namespace
    granter_account_id    uuid        NOT NULL REFERENCES accounts (id) ON DELETE CASCADE,   -- the owner, or a re-sharer
    via_share_id          uuid        REFERENCES shares (share_id) ON DELETE CASCADE,        -- a re-share: granted through this share
    recipient_account_id  uuid        REFERENCES accounts (id) ON DELETE CASCADE,            -- NULL while an invite has no account
    recipient_email       text        NOT NULL CHECK (recipient_email = lower(recipient_email) AND char_length(recipient_email) BETWEEN 3 AND 320),
    role                  smallint    NOT NULL CHECK (role IN (1, 2)),   -- 1 viewer, 2 editor
    can_reshare           boolean     NOT NULL,
    status                smallint    NOT NULL CHECK (status BETWEEN 1 AND 5),   -- 1 invited, 2 pending, 3 active, 4 declined, 5 revoked (expiry is computed)
    grant_bytes           bytea       CHECK (grant_bytes IS NULL OR octet_length(grant_bytes) = 121),
    grant_signature       bytea       CHECK (grant_signature IS NULL OR octet_length(grant_signature) = 64),
    sealed_node_key       bytea       CHECK (sealed_node_key IS NULL OR octet_length(sealed_node_key) = 93),
    mount_node_id         uuid,                                          -- where the recipient mounted it (accepted)
    created_at            timestamptz NOT NULL,
    expires_at            timestamptz,
    updated_at            timestamptz NOT NULL,
    FOREIGN KEY (owner_account_id, node_id) REFERENCES nodes (account_id, node_id) ON DELETE CASCADE,
    -- An invite has no grant; every other share has the whole of one.
    CHECK ((status = 1) = (grant_bytes IS NULL)),
    CHECK ((grant_bytes IS NULL) = (grant_signature IS NULL) AND (grant_bytes IS NULL) = (sealed_node_key IS NULL)),
    CHECK ((status = 1) OR recipient_account_id IS NOT NULL),
    CHECK (recipient_account_id IS NULL OR recipient_account_id <> owner_account_id),
    CHECK (mount_node_id IS NULL OR status = 3)
);

-- At most one live share of a node per recipient address.
CREATE UNIQUE INDEX shares_live_recipient ON shares (owner_account_id, node_id, recipient_email) WHERE status IN (1, 2, 3);
CREATE INDEX shares_received ON shares (recipient_account_id, created_at DESC) WHERE recipient_account_id IS NOT NULL;
CREATE INDEX shares_invites ON shares (recipient_email) WHERE status = 1;
CREATE INDEX shares_owned ON shares (owner_account_id, node_id);
CREATE INDEX shares_granted ON shares (granter_account_id, created_at DESC);
