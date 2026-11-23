-- dsx:contract (follows the F-6.7 release, schema 23): replaces two CHECKs with looser ones. Nothing the previous
-- release writes is refused by them.
-- 0024: an invite can end (revoked by its sender) before it ever had a grant or an account to go to (F-6.6). 0020 tied
-- "no grant" and "no recipient account" to the invited status alone, so revoking an invite broke both checks. Now:
-- an invite has no grant; pending and active shares have one; pending, active and declined shares have a recipient
-- account (only an account can decline); a revoked share may have either.
DO $$
DECLARE
    c record;
    dropped int := 0;
BEGIN
    FOR c IN
        SELECT conname FROM pg_constraint
        WHERE conrelid = 'shares'::regclass AND contype = 'c'
          AND (pg_get_constraintdef(oid) LIKE '%(status = 1) = (grant_bytes IS NULL)%'
               OR pg_get_constraintdef(oid) LIKE '%(status = 1) OR (recipient_account_id IS NOT NULL)%')
    LOOP
        EXECUTE format('ALTER TABLE shares DROP CONSTRAINT %I', c.conname);
        dropped := dropped + 1;
    END LOOP;

    IF dropped <> 2 THEN
        RAISE EXCEPTION 'expected the two status checks from 0020, found %', dropped;
    END IF;
END $$;

ALTER TABLE shares ADD CONSTRAINT shares_grant_by_status
    CHECK ((status <> 1 OR grant_bytes IS NULL) AND (status NOT IN (2, 3) OR grant_bytes IS NOT NULL));
ALTER TABLE shares ADD CONSTRAINT shares_recipient_by_status
    CHECK (status NOT IN (2, 3, 4) OR recipient_account_id IS NOT NULL);
