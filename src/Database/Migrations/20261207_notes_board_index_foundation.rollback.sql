DROP TRIGGER IF EXISTS trg_notes_documents_refresh_board_index ON notes_documents;
DROP FUNCTION IF EXISTS notes_refresh_board_index_for_document();
DROP TABLE IF EXISTS notes_board_index;
