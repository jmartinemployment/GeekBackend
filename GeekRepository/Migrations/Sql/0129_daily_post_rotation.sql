-- 0129: a daily plan's partner rotation (Jeff, 9 Dec 2026): the partners its days turn through, one a day in the order of position,
-- counted from the plan's rotation_starts_on. Each names the partner as posts say it, the partner's own site its posts are grounded on
-- (through the operator's project that lists it, project_id), and its landing page on Jeff's site. A day before the rotation starts, or a
-- plan with none, is written about the plan's own partner, as before; one plan still writes a workspace's day.
-- Additive only: one new table and one nullable column; no existing row changes.
CREATE TABLE IF NOT EXISTS content_creator.daily_post_partners (
    id           uuid          PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id uuid          NOT NULL,
    plan_id      uuid          NOT NULL,
    position     smallint      NOT NULL,
    partner_name varchar(32)   NOT NULL,
    partner_url  varchar(2048) NOT NULL,
    landing_url  varchar(2048) NULL,
    project_id   uuid          NULL,
    created_at   timestamptz   NOT NULL DEFAULT now(),
    updated_at   timestamptz   NOT NULL DEFAULT now(),
    CONSTRAINT fk_daily_post_partners_plan
        FOREIGN KEY (workspace_id, plan_id) REFERENCES content_creator.daily_post_plans (workspace_id, id) ON DELETE CASCADE,
    CONSTRAINT uq_daily_post_partners_position UNIQUE (plan_id, position),
    CONSTRAINT ck_daily_post_partners_position CHECK (position BETWEEN 0 AND 30),
    CONSTRAINT ck_daily_post_partners_name CHECK (length(btrim(partner_name)) BETWEEN 1 AND 32),
    CONSTRAINT ck_daily_post_partners_partner_url CHECK (partner_url ~ '^https?://[^[:space:][:cntrl:]]+$'),
    CONSTRAINT ck_daily_post_partners_landing_url CHECK (landing_url IS NULL OR landing_url ~ '^https://[^[:space:][:cntrl:]]+$')
);

ALTER TABLE content_creator.daily_post_plans ADD COLUMN IF NOT EXISTS rotation_starts_on date NULL;
