BEGIN;

CREATE TABLE IF NOT EXISTS notes_board_index (
    owner_user_id BIGINT NOT NULL,
    workspace_id TEXT NOT NULL,
    board_id TEXT NOT NULL,
    board_title TEXT NOT NULL,
    ancestry_board_ids TEXT[] NOT NULL DEFAULT ARRAY[]::TEXT[],
    depth INTEGER NOT NULL CHECK (depth >= 0),
    source_document_updated_at TIMESTAMPTZ NOT NULL,
    indexed_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (owner_user_id, workspace_id, board_id),
    CONSTRAINT notes_board_index_fk_document
        FOREIGN KEY (owner_user_id, workspace_id)
        REFERENCES notes_documents (user_id, workspace_id)
        ON DELETE CASCADE
);

CREATE INDEX IF NOT EXISTS idx_notes_board_index_board_id
    ON notes_board_index (board_id);

CREATE INDEX IF NOT EXISTS idx_notes_board_index_owner_workspace
    ON notes_board_index (owner_user_id, workspace_id);

CREATE INDEX IF NOT EXISTS idx_notes_board_index_document_updated_at
    ON notes_board_index (source_document_updated_at DESC);

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'notes_board_index_board_id_format_check'
          AND conrelid = 'notes_board_index'::regclass
    ) THEN
        ALTER TABLE notes_board_index
            ADD CONSTRAINT notes_board_index_board_id_format_check
                CHECK (board_id ~ '^[A-Za-z0-9._-]{1,128}$');
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'notes_board_index_board_title_not_blank_check'
          AND conrelid = 'notes_board_index'::regclass
    ) THEN
        ALTER TABLE notes_board_index
            ADD CONSTRAINT notes_board_index_board_title_not_blank_check
                CHECK (char_length(btrim(board_title)) > 0);
    END IF;
END $$;

CREATE OR REPLACE FUNCTION notes_sync_board_index_for_document(
    document_owner_user_id BIGINT,
    document_workspace_id TEXT,
    source_document JSONB,
    document_updated_at TIMESTAMPTZ
)
RETURNS VOID
LANGUAGE plpgsql
AS $$
BEGIN
    WITH RECURSIVE board_tree AS (
        SELECT
            source_document -> 'rootBoard' AS board_node,
            NULLIF(btrim((source_document -> 'rootBoard' ->> 'id')), '') AS board_id,
            ARRAY[]::TEXT[] AS ancestry_board_ids,
            0 AS depth
        WHERE jsonb_typeof(source_document -> 'rootBoard') = 'object'

        UNION ALL

        SELECT
            child_board.child_board_node,
            child_board.child_board_id,
            board_tree.ancestry_board_ids || board_tree.board_id,
            board_tree.depth + 1
        FROM board_tree
        CROSS JOIN LATERAL (
            SELECT
                item -> 'board' AS child_board_node,
                NULLIF(btrim((item -> 'board' ->> 'id')), '') AS child_board_id
            FROM jsonb_array_elements(
                CASE
                    WHEN jsonb_typeof(board_tree.board_node -> 'items') = 'array'
                        THEN board_tree.board_node -> 'items'
                    ELSE '[]'::jsonb
                END
            ) AS item
            WHERE jsonb_typeof(item) = 'object'
              AND item ->> 'type' = 'group'
              AND jsonb_typeof(item -> 'board') = 'object'
        ) AS child_board
        WHERE board_tree.board_id IS NOT NULL
          AND child_board.child_board_id IS NOT NULL
    ),
    ranked_boards AS (
        SELECT
            board_id,
            COALESCE(NULLIF(btrim(board_node ->> 'title'), ''), board_id) AS board_title,
            ancestry_board_ids,
            depth,
            ROW_NUMBER() OVER (
                PARTITION BY board_id
                ORDER BY depth ASC, COALESCE(array_length(ancestry_board_ids, 1), 0) ASC
            ) AS rank
        FROM board_tree
        WHERE board_id IS NOT NULL
    ),
    expected_boards AS MATERIALIZED (
        SELECT board_id, board_title, ancestry_board_ids, depth
        FROM ranked_boards
        WHERE rank = 1
    ),
    changed_boards AS (
        INSERT INTO notes_board_index AS current_index (
            owner_user_id,
            workspace_id,
            board_id,
            board_title,
            ancestry_board_ids,
            depth,
            source_document_updated_at,
            indexed_at
        )
        SELECT
            document_owner_user_id,
            document_workspace_id,
            expected.board_id,
            expected.board_title,
            expected.ancestry_board_ids,
            expected.depth,
            document_updated_at,
            NOW()
        FROM expected_boards expected
        LEFT JOIN notes_board_index existing
          ON existing.owner_user_id = document_owner_user_id
         AND existing.workspace_id = document_workspace_id
         AND existing.board_id = expected.board_id
        WHERE existing.board_id IS NULL
           OR (existing.board_title, existing.ancestry_board_ids, existing.depth)
              IS DISTINCT FROM (expected.board_title, expected.ancestry_board_ids, expected.depth)
        ON CONFLICT (owner_user_id, workspace_id, board_id)
        DO UPDATE
        SET board_title = EXCLUDED.board_title,
            ancestry_board_ids = EXCLUDED.ancestry_board_ids,
            depth = EXCLUDED.depth,
            source_document_updated_at = EXCLUDED.source_document_updated_at,
            indexed_at = NOW()
        WHERE (current_index.board_title, current_index.ancestry_board_ids, current_index.depth)
              IS DISTINCT FROM (EXCLUDED.board_title, EXCLUDED.ancestry_board_ids, EXCLUDED.depth)
        RETURNING board_id
    )
    DELETE FROM notes_board_index existing
    WHERE existing.owner_user_id = document_owner_user_id
      AND existing.workspace_id = document_workspace_id
      AND NOT EXISTS (
          SELECT 1 FROM expected_boards expected
          WHERE expected.board_id = existing.board_id
      );
END;
$$;

CREATE OR REPLACE FUNCTION notes_refresh_board_index_for_document()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
BEGIN
    PERFORM notes_sync_board_index_for_document(NEW.user_id, NEW.workspace_id, NEW.document, NEW.updated_at);
    RETURN NEW;
END;
$$;

DROP TRIGGER IF EXISTS trg_notes_documents_refresh_board_index ON notes_documents;
CREATE TRIGGER trg_notes_documents_refresh_board_index
AFTER INSERT OR UPDATE OF document, updated_at
ON notes_documents
FOR EACH ROW
EXECUTE FUNCTION notes_refresh_board_index_for_document();

DO $$
DECLARE
    document_row notes_documents%ROWTYPE;
BEGIN
    FOR document_row IN SELECT * FROM notes_documents FOR UPDATE
    LOOP
        PERFORM notes_sync_board_index_for_document(
            document_row.user_id, document_row.workspace_id, document_row.document, document_row.updated_at
        );
    END LOOP;
END $$;

COMMIT;
