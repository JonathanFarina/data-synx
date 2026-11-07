-- 0003: refresh-token rotation (F-3.3). Each rotated session row points at the one that replaced it, so the server can
-- tell "the same device retrying after a lost response" (the successor is still unused) from token theft.
ALTER TABLE sessions ADD COLUMN replaced_by uuid REFERENCES sessions (id) ON DELETE SET NULL;
ALTER TABLE sessions ADD CONSTRAINT sessions_replaced_consistent CHECK ((replaced_at IS NULL) = (replaced_by IS NULL));
