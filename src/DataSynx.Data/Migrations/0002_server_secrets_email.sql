-- 0002: server secrets, email verification and the email outbox (F-3.2).

-- Server-generated secrets (e.g. the auth pepper), each envelope-encrypted under the master key (F-2.6). The purpose
-- column is bound into the envelope, so rows can't be swapped.
CREATE TABLE server_secrets (
    purpose               text        PRIMARY KEY CHECK (purpose ~ '^[a-z0-9:._/-]{1,200}$'),
    envelope              bytea       NOT NULL CHECK (octet_length(envelope) BETWEEN 32 AND 70000),
    created_at            timestamptz NOT NULL DEFAULT now(),
    rotated_at            timestamptz
);

-- Email-verification tokens: 256-bit random values, stored hashed, single use, with an expiry.
CREATE TABLE email_verifications (
    token_hash            bytea       PRIMARY KEY CHECK (octet_length(token_hash) = 32),
    account_id            uuid        NOT NULL REFERENCES accounts (id) ON DELETE CASCADE,
    email_normalized      text        NOT NULL,
    created_at            timestamptz NOT NULL DEFAULT now(),
    expires_at            timestamptz NOT NULL,
    used_at               timestamptz,
    CHECK (expires_at > created_at)
);
CREATE INDEX email_verifications_account_idx ON email_verifications (account_id);

-- Transactional outbox: emails are queued in the same transaction as the change that causes them, then sent by the
-- dispatcher with retries. Bodies are wiped once sent (they can carry one-time links).
CREATE TABLE email_outbox (
    id                    bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    kind                  smallint    NOT NULL CHECK (kind BETWEEN 1 AND 100),
    to_address            text        NOT NULL CHECK (char_length(to_address) BETWEEN 3 AND 254),
    subject               text        NOT NULL CHECK (char_length(subject) BETWEEN 1 AND 200),
    text_body             text,
    html_body             text,
    attempts              integer     NOT NULL DEFAULT 0 CHECK (attempts >= 0),
    next_attempt_at       timestamptz NOT NULL DEFAULT now(),
    last_error            text,
    sent_at               timestamptz,
    failed_at             timestamptz,
    created_at            timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX email_outbox_due_idx ON email_outbox (next_attempt_at) WHERE sent_at IS NULL AND failed_at IS NULL;
