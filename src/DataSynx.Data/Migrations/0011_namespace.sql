-- 0011: the namespace: nodes, versions and the journal (F-4.2; sync-and-transfer.md §1.1, server-and-ops.md §2).
-- Zero knowledge: the server stores the tree's shape, sizes and times, never names or keys. Names are EncryptedName v1,
-- keys are key-wrap v1 records and manifests are sealed (encryption.md §4); lengths are enforced here.

-- Each account's journal head. Every change takes the next position inside its own transaction by updating this row,
-- which locks it until commit: positions are gap-free (a rollback undoes the increment) and become visible in order
-- (a later position can't commit before an earlier one), so a reader's cursor never skips a change.
CREATE TABLE namespace_heads (
    account_id    uuid    PRIMARY KEY REFERENCES accounts (id) ON DELETE CASCADE,
    seq           bigint  NOT NULL DEFAULT 0 CHECK (seq >= 0),                       -- last position handed out
    floor_seq     bigint  NOT NULL DEFAULT 0 CHECK (floor_seq >= 0 AND floor_seq <= seq) -- older cursors must re-snapshot
);

CREATE TABLE nodes (
    account_id          uuid        NOT NULL REFERENCES accounts (id) ON DELETE CASCADE,
    node_id             uuid        NOT NULL,
    parent_id           uuid,                                                     -- NULL only for the root
    kind                smallint    NOT NULL CHECK (kind BETWEEN 1 AND 3),        -- 1 folder, 2 file, 3 mount
    enc_name            bytea       CHECK (octet_length(enc_name) BETWEEN 61 AND 285),   -- EncryptedName v1
    name_index          bytea       CHECK (octet_length(name_index) = 32),               -- HMAC-SHA256 under the parent's NameIndexKey
    wrapped_key         bytea       CHECK (octet_length(wrapped_key) = 61),              -- key-wrap v1 under the parent's key
    key_generation      smallint    NOT NULL DEFAULT 0 CHECK (key_generation BETWEEN 0 AND 255),
    current_version_id  uuid,                                                     -- files only
    mount_share_id      uuid,                                                     -- mounts only
    seq                 bigint      NOT NULL CHECK (seq >= 0),                    -- journal position of the latest change
    deleted_at          timestamptz,                                              -- in trash (with its whole subtree)
    trashed_by          uuid,                                                     -- the top-level deleted node this one went to trash with
    created_at          timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (account_id, node_id),
    FOREIGN KEY (account_id, parent_id) REFERENCES nodes (account_id, node_id) ON DELETE CASCADE,
    -- The root has no parent, name or wrapped key (its key is accounts.wrapped_root_folder_key); every other node has all
    -- three, except that a mount's key comes from its share's sealed grant.
    CHECK ((parent_id IS NULL) = (enc_name IS NULL) AND (parent_id IS NULL) = (name_index IS NULL)),
    CHECK ((wrapped_key IS NULL) = (parent_id IS NULL OR kind = 3)),
    CHECK ((parent_id IS NOT NULL) OR kind = 1),
    CHECK ((kind = 2) = (current_version_id IS NOT NULL)),
    CHECK ((kind = 3) = (mount_share_id IS NOT NULL)),
    CHECK ((deleted_at IS NULL) = (trashed_by IS NULL)),
    CHECK (parent_id IS NULL OR parent_id <> node_id)
);
-- Names are unique (case-insensitively, via name_index) among a folder's children outside trash.
CREATE UNIQUE INDEX nodes_live_name ON nodes (account_id, parent_id, name_index) WHERE deleted_at IS NULL;
-- One root per account.
CREATE UNIQUE INDEX nodes_single_root ON nodes (account_id) WHERE parent_id IS NULL;
-- The change feed reads nodes in journal order.
CREATE INDEX nodes_changes ON nodes (account_id, seq);
CREATE INDEX nodes_children ON nodes (account_id, parent_id);

CREATE TABLE versions (
    account_id          uuid        NOT NULL,
    version_id          uuid        NOT NULL,
    node_id             uuid        NOT NULL,
    base_version_id     uuid,                                                    -- NULL for a file's first version
    size_bytes          bigint      NOT NULL CHECK (size_bytes >= 0),
    stored_bytes        bigint      NOT NULL DEFAULT 0 CHECK (stored_bytes >= 0),
    manifest_hash       bytea       NOT NULL CHECK (octet_length(manifest_hash) = 32),
    manifest_root       bytea       NOT NULL CHECK (octet_length(manifest_root) BETWEEN 1 AND 2097152),
    manifest_pages      integer     NOT NULL DEFAULT 0 CHECK (manifest_pages >= 0),
    version_mac         bytea       NOT NULL CHECK (octet_length(version_mac) = 32),
    author_account_id   uuid        NOT NULL,
    author_sig          bytea       NOT NULL CHECK (octet_length(author_sig) = 64),
    device_id           uuid,
    key_generation      smallint    NOT NULL DEFAULT 0 CHECK (key_generation BETWEEN 0 AND 255),
    created_at          timestamptz NOT NULL DEFAULT now(),
    expires_at          timestamptz,                                             -- set when superseded: leaves history then
    PRIMARY KEY (account_id, version_id),
    FOREIGN KEY (account_id, node_id) REFERENCES nodes (account_id, node_id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED
);
CREATE INDEX versions_by_node ON versions (account_id, node_id, created_at DESC);
ALTER TABLE nodes ADD FOREIGN KEY (account_id, current_version_id) REFERENCES versions (account_id, version_id) DEFERRABLE INITIALLY DEFERRED;

-- What happened at each position: for history, attribution and support. The change feed itself reads nodes.
CREATE TABLE journal (
    account_id    uuid        NOT NULL REFERENCES accounts (id) ON DELETE CASCADE,
    seq           bigint      NOT NULL CHECK (seq >= 1),
    op            smallint    NOT NULL CHECK (op BETWEEN 1 AND 15),   -- see DataSynx.Data.Nodes.JournalOp
    node_id       uuid        NOT NULL,
    version_id    uuid,
    device_id     uuid,
    at            timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (account_id, seq)
);

-- Every account has a head and a root folder from the start: new ones through this trigger (in the registration
-- transaction), existing ones below.
CREATE FUNCTION create_namespace() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    INSERT INTO namespace_heads (account_id) VALUES (NEW.id);
    INSERT INTO nodes (account_id, node_id, kind, key_generation, seq) VALUES (NEW.id, NEW.root_folder_id, 1, NEW.root_folder_generation, 0);
    RETURN NULL;
END;
$$;
CREATE TRIGGER accounts_create_namespace AFTER INSERT ON accounts FOR EACH ROW EXECUTE FUNCTION create_namespace();

INSERT INTO namespace_heads (account_id) SELECT id FROM accounts;
INSERT INTO nodes (account_id, node_id, kind, key_generation, seq) SELECT id, root_folder_id, 1, root_folder_generation, 0 FROM accounts;
