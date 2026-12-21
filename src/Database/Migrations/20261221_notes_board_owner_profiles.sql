BEGIN;

CREATE TABLE IF NOT EXISTS notes_board_owner_profiles (
    github_user_id BIGINT PRIMARY KEY CHECK (github_user_id > 0),
    login TEXT NOT NULL CHECK (
        length(login) BETWEEN 1 AND 39
        AND login ~ '^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?$'
        AND strpos(login, '--') = 0
    ),
    session_issued_at TIMESTAMPTZ NOT NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

INSERT INTO notes_board_owner_profiles (github_user_id, login, session_issued_at)
SELECT DISTINCT ON (principal_user_id) principal_user_id, principal_login, to_timestamp(0)
FROM notes_share_grants
WHERE principal_user_id > 0
  AND length(principal_login) BETWEEN 1 AND 39
  AND principal_login ~ '^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?$'
  AND strpos(principal_login, '--') = 0
ORDER BY principal_user_id, updated_at DESC, id DESC
ON CONFLICT (github_user_id) DO NOTHING;

COMMIT;
