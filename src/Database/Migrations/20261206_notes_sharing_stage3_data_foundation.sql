ALTER TABLE notes_share_invitations
    ADD COLUMN IF NOT EXISTS invitee_login TEXT NULL;

DO $$
DECLARE
    constraint_name TEXT;
BEGIN
    FOR constraint_name IN
        SELECT conname
        FROM pg_constraint
        WHERE conrelid = 'notes_share_invitations'::regclass
          AND contype = 'c'
          AND conname <> 'notes_share_invitations_target_check'
          AND pg_get_constraintdef(oid) LIKE '%invitee_user_id IS NOT NULL OR invitee_email IS NOT NULL%'
    LOOP
        EXECUTE format('ALTER TABLE notes_share_invitations DROP CONSTRAINT %I', constraint_name);
    END LOOP;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'notes_share_invitations_target_check'
          AND conrelid = 'notes_share_invitations'::regclass
    ) THEN
        ALTER TABLE notes_share_invitations
            ADD CONSTRAINT notes_share_invitations_target_check
                CHECK (
                    invitee_user_id IS NOT NULL OR
                    invitee_email IS NOT NULL OR
                    invitee_login IS NOT NULL
                );
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'notes_share_invitations_invitee_login_format_check'
          AND conrelid = 'notes_share_invitations'::regclass
    ) THEN
        ALTER TABLE notes_share_invitations
            ADD CONSTRAINT notes_share_invitations_invitee_login_format_check
                CHECK (
                    invitee_login IS NULL OR (
                        char_length(invitee_login) BETWEEN 1 AND 39
                        AND invitee_login ~ '^[A-Za-z0-9-]+$'
                        AND invitee_login !~ '--'
                        AND substring(invitee_login from 1 for 1) ~ '^[A-Za-z0-9]$'
                        AND substring(invitee_login from char_length(invitee_login) for 1) ~ '^[A-Za-z0-9]$'
                    )
                );
    END IF;
END $$;

CREATE INDEX IF NOT EXISTS idx_notes_share_invitations_invitee_login_status
    ON notes_share_invitations (lower(invitee_login), status)
    WHERE invitee_login IS NOT NULL;

CREATE UNIQUE INDEX IF NOT EXISTS uq_notes_share_invitations_pending_scope_login
    ON notes_share_invitations (
        owner_user_id,
        workspace_id,
        scope_root_board_id,
        lower(invitee_login)
    )
    WHERE invitee_login IS NOT NULL
      AND status = 'pending';

ALTER TABLE notes_share_grants
    ADD COLUMN IF NOT EXISTS principal_login TEXT NULL;

ALTER TABLE notes_share_grants
    ADD COLUMN IF NOT EXISTS principal_avatar_url TEXT NULL;

ALTER TABLE notes_share_grants
    ADD COLUMN IF NOT EXISTS granted_by_user_id BIGINT NULL;

ALTER TABLE notes_share_grants
    ADD COLUMN IF NOT EXISTS revoked_by_user_id BIGINT NULL;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'notes_share_grants_principal_login_format_check'
          AND conrelid = 'notes_share_grants'::regclass
    ) THEN
        ALTER TABLE notes_share_grants
            ADD CONSTRAINT notes_share_grants_principal_login_format_check
                CHECK (
                    principal_login IS NULL OR (
                        char_length(principal_login) BETWEEN 1 AND 39
                        AND principal_login ~ '^[A-Za-z0-9-]+$'
                        AND principal_login !~ '--'
                        AND substring(principal_login from 1 for 1) ~ '^[A-Za-z0-9]$'
                        AND substring(principal_login from char_length(principal_login) for 1) ~ '^[A-Za-z0-9]$'
                    )
                );
    END IF;
END $$;

CREATE INDEX IF NOT EXISTS idx_notes_share_grants_active_owner_scope_login
    ON notes_share_grants (owner_user_id, workspace_id, scope_root_board_id, lower(principal_login))
    WHERE revoked_at IS NULL
      AND principal_login IS NOT NULL;
