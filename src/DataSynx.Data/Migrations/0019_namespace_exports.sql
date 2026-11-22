-- dsx:contract (follows the F-4.9 release, schema 18): widens one CHECK (a new object_deletions reason). Nothing the
-- previous release reads or writes breaks: it never queues the new reason.
-- 0019: encrypted namespace exports for disaster recovery (F-4.10). The Workers export each changed account daily to a
-- store; this table says where the recent exports are. (If the database is lost, the store itself lists them under
-- exports/<account>/.) Older exports are deleted through object_deletions.

CREATE TABLE namespace_exports (
    account_id   uuid        NOT NULL,                     -- no foreign key: an export outlives its account's rows (that's its point)
    export_id    uuid        NOT NULL,
    store_id     text        NOT NULL REFERENCES stores (id),
    object_key   text        NOT NULL CHECK (char_length(object_key) BETWEEN 1 AND 1024),
    seq          bigint      NOT NULL CHECK (seq >= 0),    -- the account's journal position when exported
    schema       integer     NOT NULL CHECK (schema >= 1),
    rows         bigint      NOT NULL CHECK (rows >= 0),
    size_bytes   bigint      NOT NULL CHECK (size_bytes > 0),
    created_at   timestamptz NOT NULL,
    PRIMARY KEY (account_id, export_id)
);
CREATE INDEX namespace_exports_latest ON namespace_exports (account_id, created_at DESC);

ALTER TABLE object_deletions DROP CONSTRAINT object_deletions_reason_check;
ALTER TABLE object_deletions ADD CONSTRAINT object_deletions_reason_check CHECK (reason BETWEEN 1 AND 4);  -- 4 superseded export
