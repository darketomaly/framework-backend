CREATE TABLE IF NOT EXISTS notes_assets (
    asset_id UUID PRIMARY KEY,
    owner_user_id BIGINT NOT NULL CHECK (owner_user_id > 0),
    workspace_id TEXT NOT NULL,
    created_by_user_id BIGINT NOT NULL CHECK (created_by_user_id > 0),
    upload_board_id TEXT NOT NULL,
    content_type TEXT NOT NULL,
    byte_length BIGINT NOT NULL CHECK (byte_length > 0),
    sha256 TEXT NOT NULL CHECK (sha256 ~ '^[0-9a-f]{64}$'),
    state TEXT NOT NULL DEFAULT 'pending' CHECK (state IN ('pending', 'uploaded', 'finalized')),
    width INTEGER,
    height INTEGER,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    expires_at TIMESTAMPTZ NOT NULL,
    CHECK ((state = 'pending' AND width IS NULL AND height IS NULL)
        OR (state IN ('uploaded', 'finalized') AND width IS NOT NULL AND height IS NOT NULL AND width > 0 AND height > 0))
);
CREATE INDEX IF NOT EXISTS idx_notes_assets_owner_workspace
    ON notes_assets (owner_user_id, workspace_id);
