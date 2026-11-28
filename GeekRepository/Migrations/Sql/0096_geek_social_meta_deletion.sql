-- GeekSocial: Meta's data-deletion and deauthorize callbacks.
--
-- Meta names the person only by an app-scoped user id. Each connected account now carries the id of the person who
-- authorized it, read from Meta at connect, so a callback can find the accounts to delete. It is null for accounts
-- connected before this script, and for those a callback cannot find anything; the callback records that as a step
-- failure so it is seen, never as a success.
--
-- meta_deletion_requests holds only what Meta's status page needs: the confirmation code, when it came, and whether
-- anything was found. It holds no user id, no tenant and no name, and is deleted after 30 days. Idempotent.

ALTER TABLE geek_social.social_accounts ADD COLUMN IF NOT EXISTS platform_user_id text NULL;
CREATE INDEX IF NOT EXISTS ix_social_accounts_platform_user ON geek_social.social_accounts (platform, platform_user_id);

CREATE TABLE IF NOT EXISTS geek_social.meta_deletion_requests (
    confirmation_code text PRIMARY KEY,
    requested_at      timestamptz NOT NULL,
    status            text NOT NULL,
    accounts_removed  integer NOT NULL,
    CONSTRAINT ck_meta_deletion_requests_status CHECK (status IN ('completed', 'nothing_found')),
    CONSTRAINT ck_meta_deletion_requests_code CHECK (length(confirmation_code) BETWEEN 8 AND 64)
);

CREATE INDEX IF NOT EXISTS ix_meta_deletion_requests_requested ON geek_social.meta_deletion_requests (requested_at);
