-- 0115: the demo account (Geek-Social-v2/plans/screens.md, Stage 1 items 1 to 3 and 5).
--
-- geek_workspaces.workspaces.demo marks the demo account's workspace (demo@geekatyourspot.com). GeekAPI sets it from the sign-in, at
-- the sign-up or the first time the demo reads a workspace made before this script, and never clears it; the sender and the run
-- worker, which have no sign-in, read it here.
--
-- A demo post is never sent: when its time comes it ends not_sent, with no error and no network id, and its file is cleared as a
-- published post's is.
--
-- A demo connection is the demo workspace's stand-in for a network account: it has no sign-in, so it holds no tokens, and its
-- platform_account_id is 'demo-' and a uuid. Every other account still holds an access token: the check names IS NOT NULL itself,
-- because a CHECK whose expression is null passes, and length(NULL) > 0 is null.
--
-- A changed check is dropped and added again, as 0099 does; the runner applies this script once, in one transaction, so the drop and
-- the add land together.

ALTER TABLE geek_workspaces.workspaces ADD COLUMN IF NOT EXISTS demo boolean NOT NULL DEFAULT false;

ALTER TABLE geek_publishing.posts DROP CONSTRAINT IF EXISTS ck_posts_status;
ALTER TABLE geek_publishing.posts
    ADD CONSTRAINT ck_posts_status CHECK (status IN ('scheduled', 'publishing', 'published', 'failed', 'not_sent'));

ALTER TABLE geek_publishing.social_accounts ADD COLUMN IF NOT EXISTS demo boolean NOT NULL DEFAULT false;
ALTER TABLE geek_publishing.social_accounts ALTER COLUMN access_token DROP NOT NULL;

ALTER TABLE geek_publishing.social_accounts DROP CONSTRAINT IF EXISTS ck_social_accounts_access_token;
ALTER TABLE geek_publishing.social_accounts
    ADD CONSTRAINT ck_social_accounts_access_token CHECK (
        (demo AND access_token IS NULL AND refresh_token IS NULL)
        OR (NOT demo AND access_token IS NOT NULL AND length(access_token) > 0));
