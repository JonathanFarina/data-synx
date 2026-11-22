-- dsx:contract (follows the F-4.5 release, schema 14): replaces one CHECK with a looser one. Nothing the previous
-- release reads or writes breaks: it never purges, and its undelete of a purged node would fail the new checks.
-- 0015: version history, trash and retention (F-4.6; D-25).
-- Purging a node (by the user, or the retention sweep) deletes its versions and leaves the node row as a tombstone, so
-- the change feed can still report it gone. A purged file therefore has no current version.

ALTER TABLE nodes ADD COLUMN purged_at timestamptz;

-- Replace "files have a current version" with "files have one until purged".
DO $$
DECLARE
    old text;
BEGIN
    SELECT conname INTO STRICT old FROM pg_constraint
    WHERE conrelid = 'nodes'::regclass AND contype = 'c' AND pg_get_constraintdef(oid) LIKE '%current_version_id IS NOT NULL%';
    EXECUTE format('ALTER TABLE nodes DROP CONSTRAINT %I', old);
END;
$$;
ALTER TABLE nodes
    ADD CONSTRAINT nodes_file_has_version CHECK ((kind = 2 AND purged_at IS NULL) = (current_version_id IS NOT NULL)),
    ADD CONSTRAINT nodes_purged_from_trash CHECK (purged_at IS NULL OR deleted_at IS NOT NULL);

-- Trash listings (per account, newest first) and the retention sweep (oldest first, across accounts).
CREATE INDEX nodes_trash ON nodes (account_id, deleted_at DESC, node_id DESC) WHERE trashed_by = node_id AND purged_at IS NULL;
CREATE INDEX nodes_trash_due ON nodes (deleted_at) WHERE trashed_by = node_id AND purged_at IS NULL;

-- Superseded versions leave history at expires_at (the sweep reads them oldest first).
CREATE INDEX versions_expiry ON versions (expires_at) WHERE expires_at IS NOT NULL;
