-- 0134: a daily draft can be moved to another time (Jeff, 10 Dec 2026: "can you make the calendar drag and drop"). Until now a daily
-- draft had no instant of its own: it went out on its day at its plan's hour, and 0131's ck_agent_run_drafts_campaign_fields kept
-- planned_at for campaign drafts alone. A daily draft dragged to another time on the Planner's calendar keeps that time in planned_at, and
-- goes out then (GeekAPI's ApprovedDrafts reads planned_at before the plan's hour). Its unique key is unchanged: one daily draft for each
-- place on each day (ux_agent_run_drafts_daily_place).
--
-- Additive only: one check is replaced by one that admits every row the one before it admitted, and also a daily draft with a
-- planned_at. No column, index or row changes.
ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_campaign_fields;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_campaign_fields CHECK (
        method = 'campaign_post'
        OR (campaign IS NULL AND variant IS NULL AND callout IS NULL AND tool IS NULL AND use_case IS NULL
            AND (planned_at IS NULL OR method = 'daily_post')));
