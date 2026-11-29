-- 0027: which master key wraps each disaster-recovery export's data key (F-2.10). Moving the server's secrets to another
-- key provider re-wraps every envelope in the database, and each export's header too (its frames are untouched); these
-- columns let the Workers find exports still on an old key without reading each one. NULL: made before this migration,
-- so the Workers read its header once and fill them in.
ALTER TABLE namespace_exports
    ADD COLUMN key_provider text CHECK (char_length(key_provider) BETWEEN 1 AND 255),
    ADD COLUMN key_id       text CHECK (char_length(key_id) BETWEEN 1 AND 255),
    ADD CHECK ((key_provider IS NULL) = (key_id IS NULL));
