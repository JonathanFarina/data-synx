-- 0010: the admin-managed store registry and storage profiles (F-2.7, D-27, D-46).
-- A store is one bucket/container/directory on one provider. Non-secret settings are plain JSON; credentials are an
-- envelope under the server master key (purpose store-credentials:<id>), never stored or returned in the clear.
CREATE TABLE stores (
    id                    text        PRIMARY KEY CHECK (id ~ '^[a-z][a-z0-9-]{0,62}$'),
    provider              smallint    NOT NULL CHECK (provider BETWEEN 1 AND 4),          -- 1 S3, 2 Azure Blob, 3 GCS, 4 file system
    display_name          text        NOT NULL CHECK (char_length(display_name) BETWEEN 1 AND 100),
    settings              jsonb       NOT NULL CHECK (jsonb_typeof(settings) = 'object'),
    credentials_enc       bytea       CHECK (credentials_enc IS NULL OR octet_length(credentials_enc) BETWEEN 32 AND 70000),
    version               integer     NOT NULL DEFAULT 1 CHECK (version >= 1),           -- bumped on every change (hot reload)
    disabled_at           timestamptz,                                                    -- no new writes; existing data stays readable
    last_probe_at         timestamptz,
    last_probe_ok         boolean,
    created_at            timestamptz NOT NULL DEFAULT now(),
    updated_at            timestamptz NOT NULL DEFAULT now(),
    updated_by            uuid        REFERENCES admins (id) ON DELETE SET NULL
);

-- A profile names the store new data is written to. Accounts use their own profile, else their tier's, else the default.
CREATE TABLE storage_profiles (
    id                    text        PRIMARY KEY CHECK (id ~ '^[a-z][a-z0-9-]{0,62}$'),
    display_name          text        NOT NULL CHECK (char_length(display_name) BETWEEN 1 AND 100),
    write_store_id        text        NOT NULL REFERENCES stores (id),
    is_default            boolean     NOT NULL DEFAULT false,
    created_at            timestamptz NOT NULL DEFAULT now(),
    updated_at            timestamptz NOT NULL DEFAULT now()
);
CREATE UNIQUE INDEX storage_profiles_single_default ON storage_profiles (is_default) WHERE is_default;

ALTER TABLE tiers ADD COLUMN storage_profile_id text REFERENCES storage_profiles (id);
ALTER TABLE accounts ADD COLUMN storage_profile_id text REFERENCES storage_profiles (id);

-- Every API and worker instance listens on this channel and reloads its stores when either table changes.
CREATE FUNCTION notify_storage_changed() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM pg_notify('dsx_storage_changed', TG_TABLE_NAME);
    RETURN NULL;
END;
$$;
CREATE TRIGGER stores_changed AFTER INSERT OR UPDATE OR DELETE ON stores FOR EACH STATEMENT EXECUTE FUNCTION notify_storage_changed();
CREATE TRIGGER storage_profiles_changed AFTER INSERT OR UPDATE OR DELETE ON storage_profiles FOR EACH STATEMENT EXECUTE FUNCTION notify_storage_changed();
