-- 0128: a daily plan's partner landing page (Jeff, 9 Dec 2026): the page of his site for the partner, which each daily caption names
-- as plain text on its own line, "Learn more: <address>", just before the call to action. Null names none, as before.
-- Additive only: one nullable column and its check; no existing row changes.
ALTER TABLE content_creator.daily_post_plans ADD COLUMN IF NOT EXISTS landing_url varchar(2048) NULL;
ALTER TABLE content_creator.daily_post_plans DROP CONSTRAINT IF EXISTS ck_daily_post_plans_landing_url;
ALTER TABLE content_creator.daily_post_plans ADD CONSTRAINT ck_daily_post_plans_landing_url CHECK (landing_url IS NULL OR landing_url ~ '^https://[^[:space:][:cntrl:]]+$');
