-- 0017: quota accounting (F-4.8, D-44). usage_current becomes live: commits add a version's size (logical) and the
-- bytes of chunks it's the first to reference (physical); purges and the retention sweep take them off again. The
-- Workers reconcile the counters against the data daily.
--   logical  = the sum of every stored version's size (current versions, history and trash)
--   physical = the sum of every referenced chunk's stored length (after per-account de-duplication)

CREATE FUNCTION create_usage_counters() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    INSERT INTO usage_current (account_id) VALUES (NEW.id) ON CONFLICT (account_id) DO NOTHING;
    RETURN NULL;
END;
$$;
CREATE TRIGGER accounts_create_usage AFTER INSERT ON accounts FOR EACH ROW EXECUTE FUNCTION create_usage_counters();

INSERT INTO usage_current (account_id, logical_bytes, physical_bytes)
SELECT a.id,
       coalesce((SELECT sum(v.size_bytes) FROM versions v WHERE v.account_id = a.id), 0),
       coalesce((SELECT sum(k.length) FROM chunks k WHERE k.account_id = a.id AND k.refcount > 0), 0)
FROM accounts a
ON CONFLICT (account_id) DO UPDATE SET logical_bytes = EXCLUDED.logical_bytes, physical_bytes = EXCLUDED.physical_bytes, updated_at = now();
