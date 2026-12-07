-- 0125: what an Ad's draft is made of (content_creator.agent_run_drafts.graphic, picture_media_id).
--
-- Jeff, 7 Dec 2026: an Ad is drawn to the rules of the account it is posted to, when it is posted (Geek-Social-v2
-- plans/workflow-ready-to-test.md Step 2a, Phase E). So an Ad's draft keeps what it is made of: its words, shape and link (graphic),
-- and its picture as the stored file the Image Generator's answer was kept as (picture_media_id), which counts as in use while a
-- draft names it. Null on every other draft, and on Ads drafted before this, which are posted with the file they were drawn with.

ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS graphic jsonb NULL;
ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS picture_media_id uuid NULL;

CREATE INDEX IF NOT EXISTS ix_agent_run_drafts_picture
    ON content_creator.agent_run_drafts (workspace_id, picture_media_id) WHERE picture_media_id IS NOT NULL;
