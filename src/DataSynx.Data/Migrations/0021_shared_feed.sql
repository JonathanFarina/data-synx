-- 0021: the change feed through a share (F-6.3). A move (or an undelete to a new place) records the parent the node
-- came from, so a feed limited to a shared subtree can tell a node that left it (sent as deleted) from one that arrived
-- from outside (sent with everything below it).
ALTER TABLE journal ADD COLUMN from_parent_id uuid;

-- Calls through a share look shares up by ID and recipient on every request.
CREATE INDEX shares_recipient_live ON shares (share_id, recipient_account_id) WHERE status = 3;
