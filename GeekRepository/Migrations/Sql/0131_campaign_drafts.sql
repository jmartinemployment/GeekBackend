-- 0131: test campaigns of ad drafts (Jeff, 9 Dec 2026). A campaign draft (method 'campaign_post') is one graphic for one place at one
-- time slot of one day, waiting for Jeff's approval like a daily draft: the day's headline, caption and picture, with one of the day's
-- starburst callouts (variant A, B or C), the tool and the Use Case it advertises, and the instant it is planned for (planned_at), so
-- results can be compared callout by callout. One campaign draft for each place at each slot of a campaign
-- (ux_agent_run_drafts_campaign_slot); the daily drafts keep their own one-a-day index, untouched.
-- Additive only: six nullable columns, the method and planned-day checks widened to the new method, two new checks and one new index;
-- no existing row changes.
ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS campaign varchar(64) NULL;
ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS variant varchar(1) NULL;
ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS callout varchar(64) NULL;
ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS tool varchar(64) NULL;
ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS use_case varchar(128) NULL;
ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS planned_at timestamptz NULL;

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_method;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_method CHECK (method IN ('repurpose', 'daily_post', 'campaign_post'));

-- A planned day and a kind belong to a daily or a campaign draft (0127 allowed them on a daily draft only).
ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_daily_fields;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_daily_fields CHECK (
        method IN ('daily_post', 'campaign_post') OR (planned_for IS NULL AND post_kind IS NULL));

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_campaign;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_campaign CHECK (
        method <> 'campaign_post' OR (
            run_id IS NULL
            AND post_type = 'graphic'
            AND media_id IS NOT NULL
            AND planned_for IS NOT NULL
            AND post_kind IS NOT NULL
            AND planned_at IS NOT NULL
            AND length(btrim(campaign)) > 0
            AND variant IN ('A', 'B', 'C')
            AND length(btrim(callout)) > 0
            AND length(btrim(tool)) > 0
            AND length(btrim(use_case)) > 0
            AND platform IN ('facebook', 'instagram', 'linkedin', 'google_business')));

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_campaign_fields;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_campaign_fields CHECK (
        method = 'campaign_post'
        OR (campaign IS NULL AND variant IS NULL AND callout IS NULL AND tool IS NULL AND use_case IS NULL AND planned_at IS NULL));

CREATE UNIQUE INDEX IF NOT EXISTS ux_agent_run_drafts_campaign_slot
    ON content_creator.agent_run_drafts (workspace_id, campaign, planned_at, platform)
    WHERE method = 'campaign_post';
