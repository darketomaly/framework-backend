CREATE TABLE IF NOT EXISTS notes_documents (
    user_id BIGINT NOT NULL,
    workspace_id TEXT NOT NULL,
    version BIGINT NOT NULL CHECK (version > 0),
    document JSONB NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (user_id, workspace_id)
);

CREATE INDEX IF NOT EXISTS idx_notes_documents_updated_at
    ON notes_documents (updated_at DESC);
