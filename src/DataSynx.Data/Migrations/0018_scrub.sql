-- 0018: the scrub worker (F-4.9). Every pack location is checked in turn (least recently attempted first): the object
-- exists at the recorded size and ends with the recorded index; and, less often, its whole content matches the recorded
-- checksums. Problems are recorded as findings (one open finding per location) and alerted on; a later clean check
-- resolves them.

ALTER TABLE pack_locations
    ADD COLUMN scrub_attempted_at   timestamptz,   -- the last scrub attempt, successful or not (ordering)
    ADD COLUMN checksum_verified_at timestamptz;   -- the last full-content check that passed
CREATE INDEX pack_locations_scrub ON pack_locations (scrub_attempted_at NULLS FIRST);

CREATE TABLE scrub_findings (
    id           bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    account_id   uuid        NOT NULL,
    pack_id      uuid        NOT NULL,
    store_id     text        NOT NULL REFERENCES stores (id),
    problem      smallint    NOT NULL CHECK (problem BETWEEN 1 AND 4),   -- 1 missing, 2 wrong size, 3 wrong index, 4 checksum mismatch
    found_at     timestamptz NOT NULL,
    checked_at   timestamptz NOT NULL,                                   -- the latest check that still found it
    resolved_at  timestamptz,
    CHECK (resolved_at IS NULL OR resolved_at >= found_at)
);
CREATE UNIQUE INDEX scrub_findings_open ON scrub_findings (account_id, pack_id, store_id) WHERE resolved_at IS NULL;
CREATE INDEX scrub_findings_recent ON scrub_findings (found_at DESC);
