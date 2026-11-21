-- 0007: abuse controls (F-3.7). Rate-limit counters and login-failure lockouts are shared by every API instance, so
-- they live in the database. Keys (an IP, an email address) are stored only as HMAC-SHA256 under a server secret:
-- neither table holds an address of any kind.
CREATE TABLE rate_limits (
    bucket                bytea       PRIMARY KEY CHECK (octet_length(bucket) = 32),
    window_start          timestamptz NOT NULL,
    hits                  integer     NOT NULL CHECK (hits >= 0)
);
CREATE INDEX rate_limits_window_idx ON rate_limits (window_start);

CREATE TABLE login_failures (
    bucket                bytea       PRIMARY KEY CHECK (octet_length(bucket) = 32),
    failures              integer     NOT NULL CHECK (failures >= 0),
    last_failure_at       timestamptz NOT NULL,
    locked_until          timestamptz
);
CREATE INDEX login_failures_last_idx ON login_failures (last_failure_at);

CREATE INDEX audit_log_account_idx ON audit_log (account_id, id DESC);
