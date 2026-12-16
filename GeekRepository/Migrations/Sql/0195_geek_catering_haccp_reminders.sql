-- 0195: HACCP food-safety temperature logs and automated event/deposit reminder rules.
-- Both tables are tenant-isolated with FORCE ROW LEVEL SECURITY and granted to geek_catering_app.

CREATE TABLE IF NOT EXISTS geek_catering.haccp_temp_logs (
    id                uuid PRIMARY KEY,
    business_id       uuid NOT NULL REFERENCES geek_catering.businesses (id) ON DELETE CASCADE,
    fulfillment_id    uuid NOT NULL REFERENCES geek_catering.fulfillments (id) ON DELETE CASCADE,
    stage             text NOT NULL,
    item_label        text NOT NULL,
    temp_f            numeric(5, 1) NOT NULL,
    target_min_f      numeric(5, 1) NULL,
    target_max_f      numeric(5, 1) NULL,
    is_in_range       boolean NOT NULL,
    corrective_action text NULL,
    recorded_by       text NULL,
    recorded_at       timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_haccp_stage CHECK (stage IN ('kitchen_hold', 'dispatch', 'delivery')),
    CONSTRAINT ck_haccp_temp_range CHECK (temp_f BETWEEN -40 AND 500)
);

CREATE INDEX IF NOT EXISTS ix_haccp_temp_logs_fulfillment
    ON geek_catering.haccp_temp_logs (business_id, fulfillment_id, recorded_at DESC);

ALTER TABLE geek_catering.haccp_temp_logs ENABLE ROW LEVEL SECURITY;
ALTER TABLE geek_catering.haccp_temp_logs FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON geek_catering.haccp_temp_logs;
CREATE POLICY tenant_isolation ON geek_catering.haccp_temp_logs
    USING (business_id = nullif(current_setting('app.business_id', true), '')::uuid)
    WITH CHECK (business_id = nullif(current_setting('app.business_id', true), '')::uuid);

GRANT SELECT, INSERT, UPDATE, DELETE ON geek_catering.haccp_temp_logs TO geek_catering_app;

CREATE TABLE IF NOT EXISTS geek_catering.reminder_rules (
    business_id             uuid PRIMARY KEY REFERENCES geek_catering.businesses (id) ON DELETE CASCADE,
    enabled                 boolean NOT NULL DEFAULT false,
    headcount_hours_before  integer NOT NULL DEFAULT 72,
    deposit_days_before     integer NOT NULL DEFAULT 7,
    event_eve_hours_before  integer NOT NULL DEFAULT 24,
    post_event_hours_after  integer NOT NULL DEFAULT 24,
    updated_at              timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_reminder_headcount CHECK (headcount_hours_before BETWEEN 12 AND 336),
    CONSTRAINT ck_reminder_deposit CHECK (deposit_days_before BETWEEN 1 AND 90),
    CONSTRAINT ck_reminder_event_eve CHECK (event_eve_hours_before BETWEEN 4 AND 168),
    CONSTRAINT ck_reminder_post_event CHECK (post_event_hours_after BETWEEN 4 AND 168)
);

ALTER TABLE geek_catering.reminder_rules ENABLE ROW LEVEL SECURITY;
ALTER TABLE geek_catering.reminder_rules FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON geek_catering.reminder_rules;
CREATE POLICY tenant_isolation ON geek_catering.reminder_rules
    USING (business_id = nullif(current_setting('app.business_id', true), '')::uuid)
    WITH CHECK (business_id = nullif(current_setting('app.business_id', true), '')::uuid);

GRANT SELECT, INSERT, UPDATE, DELETE ON geek_catering.reminder_rules TO geek_catering_app;
