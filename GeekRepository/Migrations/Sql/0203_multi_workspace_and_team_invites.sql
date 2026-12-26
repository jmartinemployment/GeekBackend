-- 0203: multi-workspace agency switching and email team invitations.
--
-- 1. Allows an agency owner to own more than one client workspace by dropping the legacy one-workspace-per-owner
--    unique index (geek_workspaces.ux_workspaces_owner) and replacing it with a non-unique owner lookup index.
-- 2. Stores human-readable member display_name and email on geek_workspaces.workspace_members (additive, nullable).
-- 3. Adds geek_workspaces.workspace_invites for 7-day single-use email invitation links (hashed token storage).

DROP INDEX IF EXISTS geek_workspaces.ux_workspaces_owner;

DO $$
DECLARE
    idx record;
BEGIN
    FOR idx IN
        SELECT i.relname AS index_name
          FROM pg_index x
          JOIN pg_class t ON t.oid = x.indrelid
          JOIN pg_namespace n ON n.oid = t.relnamespace
          JOIN pg_class i ON i.oid = x.indexrelid
         WHERE n.nspname = 'geek_workspaces'
           AND t.relname = 'workspaces'
           AND x.indisunique
           AND NOT x.indisprimary
           AND pg_get_indexdef(x.indexrelid) LIKE '%(owner_user_id)%'
    LOOP
        EXECUTE format('DROP INDEX IF EXISTS geek_workspaces.%I', idx.index_name);
    END LOOP;
END
$$;

CREATE INDEX IF NOT EXISTS ix_workspaces_owner_user_id ON geek_workspaces.workspaces (owner_user_id);

ALTER TABLE geek_workspaces.workspace_members ADD COLUMN IF NOT EXISTS display_name varchar(160) NULL;
ALTER TABLE geek_workspaces.workspace_members ADD COLUMN IF NOT EXISTS email varchar(256) NULL;

CREATE TABLE IF NOT EXISTS geek_workspaces.workspace_invites (
    id                  uuid         PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id        uuid         NOT NULL REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE,
    email               varchar(256) NOT NULL,
    role                varchar(24)  NOT NULL,
    token_hash          text         NOT NULL UNIQUE,
    invited_by_user_id  uuid         NOT NULL,
    expires_at          timestamptz  NOT NULL,
    accepted_at         timestamptz  NULL,
    accepted_by_user_id uuid         NULL,
    revoked_at          timestamptz  NULL,
    created_at          timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT ck_workspace_invites_role  CHECK (role IN ('owner', 'admin', 'editor', 'reviewer', 'client_guest')),
    CONSTRAINT ck_workspace_invites_email CHECK (length(btrim(email)) > 2)
);

CREATE INDEX IF NOT EXISTS ix_workspace_invites_workspace_created
    ON geek_workspaces.workspace_invites (workspace_id, created_at DESC);
