-- 0135: a daily or campaign draft keeps the day it was written for (Jeff, 10 Dec 2026: "Can we change the Calendar to allow edits and
-- drag and drop scheduling?"). Until now a draft was found again by where it stood: a daily day was written again by its day and place
-- (ux_agent_run_drafts_daily_place), a campaign day by its campaign, place and instant (ux_agent_run_drafts_campaign_slot). A draft dragged
-- to another time then stood somewhere else, and writing its day again added a second draft beside it. written_for is the day the plan
-- or the campaign wrote the draft for, set when it is written and never changed by a move, so writing or drawing a day again finds the
-- drafts written for it wherever they were moved to and replaces their words and graphics in place (AgentRunDraftRepository.SaveDailyAsync,
-- SaveCampaignAsync).
--
-- Additive only: one nullable column, filled for the daily and campaign drafts there are; one check; two unique indexes. No other column,
-- check or index changes, no row is deleted, and the indexes of 0127 and 0131 stay as they are.
--
-- How the column is filled, so that no two drafts take one key and the indexes below are always made:
--   daily drafts     written_for = planned_for. A day has one daily draft for each place (ux_agent_run_drafts_daily_place), so no two
--                    daily drafts share (workspace, written_for, platform).
--   campaign drafts  written_for = the day the draft's graphic was drawn for, read from its file's name on content_creator.media (GeekAPI
--                    names each campaign graphic "yyyy-MM-dd ..." by the day it draws it for, DailyPostGraphics.StageAsync). The name is
--                    compared as text with the days around planned_for and never cast, so a name of another shape matches nothing; then
--                    planned_for. Where two drafts would take one key (a draft dragged onto a day holding its place and callout before
--                    this script ran), they are ranked and only the first takes it: the one standing on that day, then the one at its
--                    variant's slot (9:00 AM, 12:30 PM, 6:00 PM in New York), then the oldest. The other keeps no written_for: it stays
--                    where it is, no day's writing finds it again, and it is never deleted.
--   Nothing is filled for a key another draft already holds, so the script can be run twice.

ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS written_for date NULL;

UPDATE content_creator.agent_run_drafts d
   SET written_for = d.planned_for
 WHERE d.method = 'daily_post'
   AND d.written_for IS NULL
   AND d.planned_for IS NOT NULL
   AND NOT EXISTS (
       SELECT 1
         FROM content_creator.agent_run_drafts o
        WHERE o.method = 'daily_post'
          AND o.workspace_id = d.workspace_id
          AND o.platform = d.platform
          AND o.written_for = d.planned_for);

WITH named AS (
    SELECT d.id,
           d.workspace_id,
           d.campaign,
           d.platform,
           d.variant,
           d.planned_for,
           d.planned_at,
           d.created_at,
           COALESCE(
               (SELECT d.planned_for + k
                  FROM content_creator.media m,
                       generate_series(-62, 62) AS k
                 WHERE m.id = d.media_id
                   AND m.workspace_id = d.workspace_id
                   AND left(m.name, 11) = to_char((d.planned_for + k)::timestamp, 'YYYY-MM-DD') || ' '
                 LIMIT 1),
               d.planned_for) AS day
      FROM content_creator.agent_run_drafts d
     WHERE d.method = 'campaign_post'
       AND d.written_for IS NULL
       AND d.planned_for IS NOT NULL
),
ranked AS (
    SELECT n.id,
           n.day,
           row_number() OVER (
               PARTITION BY n.workspace_id, n.campaign, n.day, n.platform, n.variant
               ORDER BY (n.planned_for = n.day) DESC,
                        (n.planned_at = ((n.day + CASE n.variant WHEN 'A' THEN time '09:00' WHEN 'B' THEN time '12:30' ELSE time '18:00' END)
                                         AT TIME ZONE 'America/New_York')) DESC NULLS LAST,
                        n.created_at,
                        n.id) AS pick
      FROM named n
)
UPDATE content_creator.agent_run_drafts d
   SET written_for = r.day
  FROM ranked r
 WHERE d.id = r.id
   AND r.pick = 1
   AND NOT EXISTS (
       SELECT 1
         FROM content_creator.agent_run_drafts o
        WHERE o.method = 'campaign_post'
          AND o.workspace_id = d.workspace_id
          AND o.campaign = d.campaign
          AND o.platform = d.platform
          AND o.variant = d.variant
          AND o.written_for = r.day);

-- The day a draft was written for belongs to the daily and the campaign drafts alone. Every other row has none and passes.
ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_written_for;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_written_for CHECK (written_for IS NULL OR method IN ('daily_post', 'campaign_post'));

-- One daily draft written for each place on each day, wherever it stands now.
CREATE UNIQUE INDEX IF NOT EXISTS ux_agent_run_drafts_daily_written
    ON content_creator.agent_run_drafts (workspace_id, written_for, platform)
    WHERE method = 'daily_post';

-- One campaign draft written for each place and variant of each day of a campaign, wherever it stands now.
CREATE UNIQUE INDEX IF NOT EXISTS ux_agent_run_drafts_campaign_written
    ON content_creator.agent_run_drafts (workspace_id, campaign, written_for, platform, variant)
    WHERE method = 'campaign_post';
