-- 0009: system administrators, their sessions and audit trail, and feature flags (F-3.10, D-45).
-- Admins are separate principals from end users: no account, no keys, no access to content (D-20). They sign in with
-- a password (Argon2id, hashed on the server) and a mandatory TOTP second factor.
CREATE TABLE admins (
    id                    uuid        PRIMARY KEY,
    email_normalized      text        NOT NULL UNIQUE CHECK (char_length(email_normalized) BETWEEN 3 AND 254),
    display_name          text        NOT NULL CHECK (char_length(display_name) BETWEEN 1 AND 100),
    role                  smallint    NOT NULL CHECK (role BETWEEN 1 AND 3),                 -- 1 owner, 2 operator, 3 support
    password_hash         bytea       CHECK (password_hash IS NULL OR octet_length(password_hash) = 32),
    password_salt         bytea       CHECK (password_salt IS NULL OR octet_length(password_salt) = 16),
    kdf_memory_kib        integer     CHECK (kdf_memory_kib IS NULL OR kdf_memory_kib >= 65536),
    kdf_iterations        integer     CHECK (kdf_iterations IS NULL OR kdf_iterations >= 2),
    totp_secret_enc       bytea       CHECK (totp_secret_enc IS NULL OR octet_length(totp_secret_enc) BETWEEN 32 AND 1024),
    totp_confirmed_at     timestamptz,
    totp_last_step        bigint,
    setup_token_hash      bytea       UNIQUE CHECK (setup_token_hash IS NULL OR octet_length(setup_token_hash) = 32),
    setup_expires_at      timestamptz,
    disabled_at           timestamptz,
    created_at            timestamptz NOT NULL DEFAULT now(),
    created_by            uuid        REFERENCES admins (id) ON DELETE SET NULL,
    last_login_at         timestamptz,
    CONSTRAINT admins_password_complete CHECK ((password_hash IS NULL) = (password_salt IS NULL) AND (password_hash IS NULL) = (kdf_memory_kib IS NULL)),
    CONSTRAINT admins_confirmed_needs_secret CHECK (totp_confirmed_at IS NULL OR totp_secret_enc IS NOT NULL)
);

CREATE TABLE admin_sessions (
    token_hash            bytea       PRIMARY KEY CHECK (octet_length(token_hash) = 32),
    admin_id              uuid        NOT NULL REFERENCES admins (id) ON DELETE CASCADE,
    created_at            timestamptz NOT NULL,
    last_used_at          timestamptz NOT NULL,
    expires_at            timestamptz NOT NULL CHECK (expires_at > created_at),          -- absolute limit
    revoked_at            timestamptz
);
CREATE INDEX admin_sessions_admin_idx ON admin_sessions (admin_id);

-- Every admin call, reads of user data included. Kept separately from users' security logs; never purged by the app.
CREATE TABLE admin_audit (
    id                    bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    admin_id              uuid        REFERENCES admins (id) ON DELETE SET NULL,
    action                text        NOT NULL CHECK (action ~ '^[a-z][a-z0-9_.]{1,63}$'),
    target                text        CHECK (target IS NULL OR char_length(target) <= 200),
    outcome               smallint    NOT NULL CHECK (outcome BETWEEN 1 AND 3),             -- 1 ok, 2 denied, 3 failed
    details               jsonb,
    ip_prefix             cidr,
    at                    timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX admin_audit_at_idx ON admin_audit (at DESC);
CREATE INDEX admin_audit_admin_idx ON admin_audit (admin_id, id DESC);

-- Runtime switches admins can flip (a missing row means the configured default applies).
CREATE TABLE feature_flags (
    key                   text        PRIMARY KEY CHECK (key ~ '^[a-z][a-z0-9_.-]{1,63}$'),
    enabled               boolean     NOT NULL,
    updated_at            timestamptz NOT NULL DEFAULT now(),
    updated_by            uuid        REFERENCES admins (id) ON DELETE SET NULL
);
