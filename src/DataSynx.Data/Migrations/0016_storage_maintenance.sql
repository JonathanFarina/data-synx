-- 0016: garbage collection, compaction and the upload janitor (F-4.7; storage-and-multicloud.md §1.5).
-- Unreferenced chunks are deleted from the index; packs left with no live chunks are retired and, after a grace period
-- (download tickets already issued may still read them), their objects are deleted. Sparse packs are rewritten.

ALTER TABLE packs
    ADD COLUMN retired_at     timestamptz,   -- holds no live chunks any more; its objects go once the grace period ends
    ADD COLUMN compact_until  timestamptz;   -- a worker is rewriting it until then

-- Chunks no version references (the collector's work list).
CREATE INDEX chunks_unreferenced ON chunks (pinned_until NULLS FIRST) WHERE refcount = 0;
-- Packs planned but never confirmed, retired packs, and confirmed packs that may be worth compacting.
CREATE INDEX packs_planned ON packs (created_at) WHERE state = 1;
CREATE INDEX packs_retired ON packs (retired_at) WHERE retired_at IS NOT NULL;
CREATE INDEX packs_compactable ON packs (account_id) WHERE state = 2 AND retired_at IS NULL;
CREATE INDEX upload_sessions_committed ON upload_sessions (committed_at) WHERE committed_at IS NOT NULL;
CREATE INDEX manifest_pages_by_upload ON manifest_pages (account_id, upload_id);

-- Objects to delete from stores. Rows are written in the same transaction that forgets an object, so a failed or
-- interrupted delete is retried and nothing is ever left behind untracked.
CREATE TABLE object_deletions (
    id          bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    store_id    text        NOT NULL REFERENCES stores (id),
    object_key  text        NOT NULL CHECK (char_length(object_key) BETWEEN 1 AND 1024),
    reason      smallint    NOT NULL CHECK (reason BETWEEN 1 AND 3),   -- 1 retired pack, 2 abandoned upload, 3 manifest page
    queued_at   timestamptz NOT NULL,
    attempts    integer     NOT NULL DEFAULT 0 CHECK (attempts >= 0),
    last_error  text        CHECK (char_length(last_error) <= 200)    -- an exception type, never a message (no URLs or keys)
);
CREATE INDEX object_deletions_queue ON object_deletions (attempts, id);
