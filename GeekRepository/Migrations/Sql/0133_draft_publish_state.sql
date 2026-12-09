-- 0133: approving is scheduling (Jeff, 9 Dec 2026). When a daily or campaign draft is approved, GeekAPI schedules it on the place's
-- connected account for its slot, with no separate Schedule step. Each such draft records how that went: publish_state is
-- 'waiting_account' (approved, its place has no connected account yet; scheduled when one connects, if its slot has not come),
-- 'scheduling' (GeekAPI is scheduling it now), 'scheduled' (post_id is the post that publishes it at publish_at), 'missed' (its slot
-- passed before it could be scheduled: it is never published late) or 'refused' (publish_note says why). Null on every other draft.
-- Additive only: four nullable columns, three checks and one index; no existing row changes.
ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS publish_state varchar(16) NULL;
ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS publish_at timestamptz NULL;
ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS post_id uuid NULL;
ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS publish_note text NULL;

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_publish_state;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_publish_state CHECK (
        publish_state IS NULL OR publish_state IN ('waiting_account', 'scheduling', 'scheduled', 'missed', 'refused'));

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_publish;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_publish CHECK (
        publish_state IS NULL
        OR (review_state = 'approved'
            AND method IN ('daily_post', 'campaign_post')
            AND (publish_state = 'scheduling' OR publish_at IS NOT NULL)));

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_publish_post;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_publish_post CHECK ((publish_state IS NOT DISTINCT FROM 'scheduled') = (post_id IS NOT NULL));

CREATE INDEX IF NOT EXISTS ix_agent_run_drafts_publish_unsettled
    ON content_creator.agent_run_drafts (publish_state)
    WHERE review_state = 'approved' AND method IN ('daily_post', 'campaign_post')
      AND (publish_state IS NULL OR publish_state IN ('waiting_account', 'scheduling'));
