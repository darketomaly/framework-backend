DROP INDEX IF EXISTS idx_notes_share_grants_active_owner_scope_login;
ALTER TABLE notes_share_grants
    DROP CONSTRAINT IF EXISTS notes_share_grants_principal_login_format_check;
ALTER TABLE notes_share_grants
    DROP COLUMN IF EXISTS revoked_by_user_id;
ALTER TABLE notes_share_grants
    DROP COLUMN IF EXISTS granted_by_user_id;
ALTER TABLE notes_share_grants
    DROP COLUMN IF EXISTS principal_avatar_url;
ALTER TABLE notes_share_grants
    DROP COLUMN IF EXISTS principal_login;

DROP INDEX IF EXISTS uq_notes_share_invitations_pending_scope_login;
DROP INDEX IF EXISTS idx_notes_share_invitations_invitee_login_status;
ALTER TABLE notes_share_invitations
    DROP CONSTRAINT IF EXISTS notes_share_invitations_invitee_login_format_check;
ALTER TABLE notes_share_invitations
    DROP CONSTRAINT IF EXISTS notes_share_invitations_target_check;
ALTER TABLE notes_share_invitations
    ADD CONSTRAINT notes_share_invitations_invitee_user_id_invitee_email_check
        CHECK (invitee_user_id IS NOT NULL OR invitee_email IS NOT NULL);
ALTER TABLE notes_share_invitations
    DROP COLUMN IF EXISTS invitee_login;
