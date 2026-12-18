BEGIN;

CREATE TABLE IF NOT EXISTS auth_user_contacts (
    github_user_id BIGINT PRIMARY KEY CHECK (github_user_id > 0),
    email TEXT NULL CHECK (email IS NULL OR (length(email) BETWEEN 3 AND 320)),
    email_checked_at TIMESTAMPTZ NOT NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

COMMIT;
