-- 0022: editors upload into the owner's account (F-6.4). A session started through a share records who started it and
-- through which share, so only that editor continues and commits it, and the share is checked again on every call.
ALTER TABLE upload_sessions ADD COLUMN uploader_account_id uuid, ADD COLUMN share_id uuid,
    ADD CHECK ((uploader_account_id IS NULL) = (share_id IS NULL));
CREATE INDEX upload_sessions_by_uploader ON upload_sessions (upload_id, uploader_account_id) WHERE uploader_account_id IS NOT NULL;
