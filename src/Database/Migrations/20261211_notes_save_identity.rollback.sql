BEGIN;
ALTER TABLE notes_documents DROP COLUMN IF EXISTS save_id;
ALTER TABLE notes_documents DROP COLUMN IF EXISTS save_actor_user_id;
ALTER TABLE notes_documents DROP COLUMN IF EXISTS save_fingerprint;
COMMIT;
