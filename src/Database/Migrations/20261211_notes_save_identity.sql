-- Additive, bounded receipt for the latest conditional document write.
BEGIN;
ALTER TABLE notes_documents ADD COLUMN IF NOT EXISTS save_id UUID;
ALTER TABLE notes_documents ADD COLUMN IF NOT EXISTS save_actor_user_id BIGINT;
ALTER TABLE notes_documents ADD COLUMN IF NOT EXISTS save_fingerprint TEXT;
COMMIT;
