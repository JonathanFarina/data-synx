-- 0008: tiers, quotas and usage metering (F-3.8, D-31, D-44).
-- A tier sets the default quota, what the quota counts, the largest file and how long versions are kept. An account
-- belongs to one tier and may carry its own quota override (accounts.quota_bytes_override, from 0001).
CREATE TABLE tiers (
    id                      text        PRIMARY KEY CHECK (id ~ '^[a-z0-9][a-z0-9-]{0,31}$'),
    display_name            text        NOT NULL CHECK (char_length(display_name) BETWEEN 1 AND 100),
    quota_bytes             bigint      CHECK (quota_bytes IS NULL OR quota_bytes >= 0),        -- NULL: unlimited
    quota_basis             smallint    NOT NULL DEFAULT 2 CHECK (quota_basis IN (1, 2)),         -- 1 logical (file sizes), 2 physical (stored ciphertext)
    max_file_bytes          bigint      CHECK (max_file_bytes IS NULL OR max_file_bytes > 0),   -- NULL: no limit beyond the protocol's
    version_retention_days  integer     NOT NULL DEFAULT 30 CHECK (version_retention_days BETWEEN 1 AND 3650),
    created_at              timestamptz NOT NULL DEFAULT now(),
    updated_at              timestamptz NOT NULL DEFAULT now()
);
INSERT INTO tiers (id, display_name, quota_bytes, quota_basis, version_retention_days)
VALUES ('default', 'Default', 53687091200, 2, 30);  -- 50 GiB of stored data; admins change it (F-3.10)

ALTER TABLE accounts ADD COLUMN tier_id text NOT NULL DEFAULT 'default' REFERENCES tiers (id) ON UPDATE CASCADE;
CREATE INDEX accounts_tier_idx ON accounts (tier_id);

-- Live counters, maintained transactionally by commits and GC (F-4.8) and reconciled nightly.
CREATE TABLE usage_current (
    account_id              uuid        PRIMARY KEY REFERENCES accounts (id) ON DELETE CASCADE,
    logical_bytes           bigint      NOT NULL DEFAULT 0 CHECK (logical_bytes >= 0),
    physical_bytes          bigint      NOT NULL DEFAULT 0 CHECK (physical_bytes >= 0),
    updated_at              timestamptz NOT NULL DEFAULT now()
);

-- One row per account per UTC day: transfer bytes accumulate during the day; stored bytes, tier and quota are filled
-- by the day's snapshot once it ends. Kept 24 months for billing later (D-31). No foreign key, on purpose: usage
-- records outlive a deleted account (they hold no personal data beyond the account ID).
CREATE TABLE usage_daily (
    account_id              uuid        NOT NULL,
    day                     date        NOT NULL,
    upload_bytes            bigint      NOT NULL DEFAULT 0 CHECK (upload_bytes >= 0),
    download_bytes          bigint      NOT NULL DEFAULT 0 CHECK (download_bytes >= 0),
    link_bytes              bigint      NOT NULL DEFAULT 0 CHECK (link_bytes >= 0),
    logical_bytes           bigint      CHECK (logical_bytes IS NULL OR logical_bytes >= 0),
    physical_bytes          bigint      CHECK (physical_bytes IS NULL OR physical_bytes >= 0),
    tier_id                 text,
    quota_bytes             bigint,
    snapshot_at             timestamptz,
    PRIMARY KEY (account_id, day),
    CONSTRAINT usage_daily_snapshot_complete CHECK ((snapshot_at IS NULL) = (logical_bytes IS NULL) AND (snapshot_at IS NULL) = (physical_bytes IS NULL))
);
CREATE INDEX usage_daily_day_idx ON usage_daily (day);
