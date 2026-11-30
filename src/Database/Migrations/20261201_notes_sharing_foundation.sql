CREATE TABLE IF NOT EXISTS notes_share_invitations (
    id BIGSERIAL PRIMARY KEY,
    owner_user_id BIGINT NOT NULL,
    workspace_id TEXT NOT NULL,
    scope_root_board_id TEXT NOT NULL,
    role TEXT NOT NULL CHECK (role IN ('viewer', 'editor')),
    status TEXT NOT NULL CHECK (status IN ('pending', 'accepted', 'revoked', 'expired')),
    inviter_user_id BIGINT NOT NULL,
    invitee_user_id BIGINT NULL,
    invitee_email TEXT NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    responded_at TIMESTAMPTZ NULL,
    expires_at TIMESTAMPTZ NULL,
    revoked_at TIMESTAMPTZ NULL,
    CHECK (invitee_user_id IS NOT NULL OR invitee_email IS NOT NULL)
);

CREATE INDEX IF NOT EXISTS idx_notes_share_invitations_owner_workspace_status
    ON notes_share_invitations (owner_user_id, workspace_id, status);

CREATE INDEX IF NOT EXISTS idx_notes_share_invitations_invitee_user_status
    ON notes_share_invitations (invitee_user_id, status)
    WHERE invitee_user_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS idx_notes_share_invitations_invitee_email_status
    ON notes_share_invitations (lower(invitee_email), status)
    WHERE invitee_email IS NOT NULL;

CREATE TABLE IF NOT EXISTS notes_share_grants (
    id BIGSERIAL PRIMARY KEY,
    owner_user_id BIGINT NOT NULL,
    workspace_id TEXT NOT NULL,
    scope_root_board_id TEXT NOT NULL,
    principal_user_id BIGINT NOT NULL,
    role TEXT NOT NULL CHECK (role IN ('viewer', 'editor')),
    source_invitation_id BIGINT NULL REFERENCES notes_share_invitations (id) ON DELETE SET NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    revoked_at TIMESTAMPTZ NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS uq_notes_share_grants_active_scope_principal
    ON notes_share_grants (
        owner_user_id,
        workspace_id,
        scope_root_board_id,
        principal_user_id
    )
    WHERE revoked_at IS NULL;

CREATE INDEX IF NOT EXISTS idx_notes_share_grants_active_principal_lookup
    ON notes_share_grants (principal_user_id, owner_user_id, workspace_id)
    WHERE revoked_at IS NULL;

CREATE INDEX IF NOT EXISTS idx_notes_share_grants_active_owner_scope
    ON notes_share_grants (owner_user_id, workspace_id, scope_root_board_id)
    WHERE revoked_at IS NULL;
