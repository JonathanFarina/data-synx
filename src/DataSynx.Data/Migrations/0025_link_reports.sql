-- 0025: abuse reports on public links (F-7.4). Anyone with a link can report it; the server can't see what a link holds,
-- so a report is a link ID, a category and the reporter's words. Operators resolve reports by taking the link down or
-- dismissing them; resolving one resolves every open report on that link.
CREATE TABLE link_reports (
    report_id     bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    link_id       uuid        NOT NULL REFERENCES links (link_id) ON DELETE CASCADE,
    reason        smallint    NOT NULL CHECK (reason BETWEEN 1 AND 5),      -- 1 malware, 2 phishing, 3 illegal, 4 copyright, 5 other
    details       text        NOT NULL DEFAULT '' CHECK (char_length(details) <= 1000),
    network       text,                                                     -- the reporter's network prefix (as in the access log), if known
    created_at    timestamptz NOT NULL,
    resolved_at   timestamptz,
    resolved_by   uuid        REFERENCES admins (id) ON DELETE SET NULL,
    resolution    smallint    CHECK (resolution IN (1, 2)),                 -- 1 taken down, 2 dismissed
    CHECK ((resolved_at IS NULL) = (resolution IS NULL))
);
CREATE INDEX link_reports_open_idx ON link_reports (created_at) WHERE resolved_at IS NULL;
CREATE INDEX link_reports_link_idx ON link_reports (link_id);
