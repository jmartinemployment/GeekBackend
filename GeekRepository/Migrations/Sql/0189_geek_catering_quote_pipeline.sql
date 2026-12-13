-- 0189: the quote pipeline and tasks (blueprint Sprint 7).
--
-- Stages (7.1): a quote is New, Contacted, Sent, Viewed, Accepted, Confirmed or Lost. Sent, Viewed and Accepted come from the links and
-- the acceptance Sprint 6 records; Contacted and Lost are staff's, kept on the lead with when they happened. Lost needs a reason from the
-- business's own list.
--
-- Lists (7.1): each business keeps its lost reasons and lead sources (Settings › Lists), and how many days a sent quote may go unopened,
-- or an opened one unanswered, before Today asks for a follow-up (7.7).
--
-- Follow-ups (7.7): the lead's follow_up_on is the day it is due. Sending sets it, the first open moves it, logging a follow-up or a
-- call moves it forward, and accepting, confirming or losing the quote clears it. Each date is a scheduled step of its own.
--
-- Activity (7.4): follow-ups, calls and notes staff log on a quote, with who logged them.
--
-- Tasks (7.5): a task on a quote, a job or an account, with its due day and its owner. People are the staff who have signed in to the
-- business, so a task can be given to someone by name.

-- Business lists and follow-up days --------------------------------------------------------------------------------------------------
ALTER TABLE geek_catering.businesses ADD COLUMN IF NOT EXISTS lost_reasons jsonb NOT NULL
    DEFAULT '["Price", "Date not available", "Chose another caterer", "Event cancelled", "No reply"]'::jsonb;
ALTER TABLE geek_catering.businesses ADD COLUMN IF NOT EXISTS lead_sources jsonb NOT NULL
    DEFAULT '["Website", "Phone", "Email", "Referral", "Repeat client", "Walk-in"]'::jsonb;
ALTER TABLE geek_catering.businesses ADD COLUMN IF NOT EXISTS follow_up_unopened_days integer NOT NULL DEFAULT 3;
ALTER TABLE geek_catering.businesses ADD COLUMN IF NOT EXISTS follow_up_unanswered_days integer NOT NULL DEFAULT 2;
ALTER TABLE geek_catering.businesses DROP CONSTRAINT IF EXISTS ck_businesses_follow_up_days;
ALTER TABLE geek_catering.businesses ADD CONSTRAINT ck_businesses_follow_up_days
    CHECK (follow_up_unopened_days BETWEEN 1 AND 30 AND follow_up_unanswered_days BETWEEN 1 AND 30);

-- Lead stage facts -------------------------------------------------------------------------------------------------------------------
ALTER TABLE geek_catering.leads ADD COLUMN IF NOT EXISTS contacted_at timestamptz NULL;
ALTER TABLE geek_catering.leads ADD COLUMN IF NOT EXISTS lost_at timestamptz NULL;
ALTER TABLE geek_catering.leads ADD COLUMN IF NOT EXISTS lost_reason text NULL;
ALTER TABLE geek_catering.leads ADD COLUMN IF NOT EXISTS follow_up_on date NULL;
ALTER TABLE geek_catering.leads DROP CONSTRAINT IF EXISTS ck_leads_lost;
ALTER TABLE geek_catering.leads ADD CONSTRAINT ck_leads_lost
    CHECK ((lost_at IS NULL AND lost_reason IS NULL) OR (lost_at IS NOT NULL AND length(btrim(lost_reason)) BETWEEN 1 AND 60));
CREATE INDEX IF NOT EXISTS ix_leads_follow_up ON geek_catering.leads (business_id, follow_up_on) WHERE follow_up_on IS NOT NULL;

-- Quote activity ---------------------------------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS geek_catering.lead_activities (
    business_id       uuid NOT NULL REFERENCES geek_catering.businesses (id),
    id                uuid NOT NULL,
    lead_id           uuid NOT NULL REFERENCES geek_catering.leads (id),
    kind              text NOT NULL,
    body              text NULL,
    created_by        text NOT NULL,
    created_by_name   text NULL,
    created_at        timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT pk_lead_activities PRIMARY KEY (business_id, id),
    CONSTRAINT uq_lead_activities_id UNIQUE (id),
    CONSTRAINT ck_lead_activities_kind CHECK (kind IN ('follow_up', 'call', 'note', 'contacted', 'lost', 'reopened')),
    CONSTRAINT ck_lead_activities_body CHECK (body IS NULL OR length(body) <= 2000)
);
CREATE INDEX IF NOT EXISTS ix_lead_activities_lead ON geek_catering.lead_activities (business_id, lead_id, created_at DESC);

-- People -----------------------------------------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS geek_catering.people (
    business_id    uuid NOT NULL REFERENCES geek_catering.businesses (id),
    user_id        text NOT NULL,
    name           text NOT NULL,
    email          text NULL,
    last_seen_at   timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT pk_people PRIMARY KEY (business_id, user_id),
    CONSTRAINT ck_people_name CHECK (length(btrim(name)) BETWEEN 1 AND 120)
);

-- Tasks ------------------------------------------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS geek_catering.tasks (
    business_id     uuid NOT NULL REFERENCES geek_catering.businesses (id),
    id              uuid NOT NULL,
    subject_kind    text NOT NULL,
    subject_id      text NOT NULL,
    title           text NOT NULL,
    due_on          date NOT NULL,
    owner_id        text NOT NULL,
    owner_name      text NOT NULL,
    created_by      text NOT NULL,
    created_at      timestamptz NOT NULL DEFAULT now(),
    done_at         timestamptz NULL,
    done_by         text NULL,
    CONSTRAINT pk_tasks PRIMARY KEY (business_id, id),
    CONSTRAINT uq_tasks_id UNIQUE (id),
    CONSTRAINT ck_tasks_subject CHECK (subject_kind IN ('quote', 'job', 'account') AND length(subject_id) BETWEEN 1 AND 100),
    CONSTRAINT ck_tasks_title CHECK (length(btrim(title)) BETWEEN 1 AND 200)
);
CREATE INDEX IF NOT EXISTS ix_tasks_subject ON geek_catering.tasks (business_id, subject_kind, subject_id);
CREATE INDEX IF NOT EXISTS ix_tasks_owner_open ON geek_catering.tasks (business_id, owner_id, due_on) WHERE done_at IS NULL;

DO $$
DECLARE
    tbl text;
BEGIN
    FOREACH tbl IN ARRAY ARRAY['lead_activities', 'people', 'tasks']
    LOOP
        EXECUTE format('ALTER TABLE geek_catering.%I ENABLE ROW LEVEL SECURITY', tbl);
        EXECUTE format('ALTER TABLE geek_catering.%I FORCE ROW LEVEL SECURITY', tbl);
        EXECUTE format('DROP POLICY IF EXISTS tenant_isolation ON geek_catering.%I', tbl);
        EXECUTE format(
            'CREATE POLICY tenant_isolation ON geek_catering.%I '
            'USING (business_id = nullif(current_setting(''app.business_id'', true), '''')::uuid) '
            'WITH CHECK (business_id = nullif(current_setting(''app.business_id'', true), '''')::uuid)',
            tbl);
        EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON geek_catering.%I TO geek_catering_app', tbl);
    END LOOP;
END
$$;
