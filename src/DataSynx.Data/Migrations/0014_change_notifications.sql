-- 0014: change notifications (F-4.5). Whenever an account's journal head moves, every API instance hears about it through
-- LISTEN/NOTIFY and tells that account's watching devices to fetch changes. Notifications are sent only when the
-- transaction commits, carry nothing but the account ID, and PostgreSQL folds repeats within one transaction into one.
CREATE FUNCTION notify_namespace_changed() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM pg_notify('dsx_namespace_changed', NEW.account_id::text);
    RETURN NULL;
END;
$$;

CREATE TRIGGER namespace_heads_notify AFTER UPDATE OF seq ON namespace_heads
    FOR EACH ROW WHEN (NEW.seq <> OLD.seq) EXECUTE FUNCTION notify_namespace_changed();
