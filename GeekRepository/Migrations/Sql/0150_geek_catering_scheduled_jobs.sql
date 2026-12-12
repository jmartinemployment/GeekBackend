-- 0150: Geek-Cater's durable scheduler (blueprint Track P1.4).
--
-- A time-based step (a booking completing the next local day, an installment falling due, a slot hold expiring) is one row here,
-- written when it becomes known, in the same transaction as the change that made it known. CateringScheduler sleeps until the
-- earliest pending run_at and wakes early when this table's trigger sends pg_notify for an earlier row, so nothing reads the table
-- on a timer. Rows survive a redeploy; a row left 'running' by a stopped process goes back to 'pending' at the next start.
--
-- Row-level security is enabled but not forced: a request acting for a business (role geek_catering_app, app.business_id set)
-- schedules only for that business, and the worker, which runs as the table owner, sees every business's rows and then runs each
-- job inside that job's business.

CREATE TABLE IF NOT EXISTS geek_catering.scheduled_jobs (
    id            uuid PRIMARY KEY,
    business_id   uuid NOT NULL REFERENCES geek_catering.businesses (id),
    kind          text NOT NULL,
    payload       jsonb NOT NULL DEFAULT '{}'::jsonb,
    run_at        timestamptz NOT NULL,
    status        text NOT NULL DEFAULT 'pending',
    attempts      integer NOT NULL DEFAULT 0,
    last_error    text NULL,
    dedupe_key    text NULL,
    created_at    timestamptz NOT NULL DEFAULT now(),
    updated_at    timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_scheduled_jobs_status CHECK (status IN ('pending', 'running', 'done', 'dead')),
    CONSTRAINT ck_scheduled_jobs_attempts CHECK (attempts >= 0)
);

CREATE INDEX IF NOT EXISTS ix_scheduled_jobs_pending_run_at ON geek_catering.scheduled_jobs (run_at) WHERE status = 'pending';
CREATE INDEX IF NOT EXISTS ix_scheduled_jobs_business_id ON geek_catering.scheduled_jobs (business_id);
-- One pending job per (business, kind, key): rescheduling the same step moves its time instead of adding a second.
CREATE UNIQUE INDEX IF NOT EXISTS uq_scheduled_jobs_pending_dedupe
    ON geek_catering.scheduled_jobs (business_id, kind, dedupe_key) WHERE status = 'pending' AND dedupe_key IS NOT NULL;

CREATE OR REPLACE FUNCTION geek_catering.notify_scheduled_job() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.status = 'pending' THEN
        PERFORM pg_notify('geek_catering_scheduled_jobs', to_char(NEW.run_at AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US"Z"'));
    END IF;
    RETURN NEW;
END
$$;

DROP TRIGGER IF EXISTS tr_scheduled_jobs_notify ON geek_catering.scheduled_jobs;
CREATE TRIGGER tr_scheduled_jobs_notify
    AFTER INSERT OR UPDATE OF run_at, status ON geek_catering.scheduled_jobs
    FOR EACH ROW EXECUTE FUNCTION geek_catering.notify_scheduled_job();

ALTER TABLE geek_catering.scheduled_jobs ENABLE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON geek_catering.scheduled_jobs;
CREATE POLICY tenant_isolation ON geek_catering.scheduled_jobs
    USING (business_id = nullif(current_setting('app.business_id', true), '')::uuid)
    WITH CHECK (business_id = nullif(current_setting('app.business_id', true), '')::uuid);
GRANT SELECT, INSERT, UPDATE ON geek_catering.scheduled_jobs TO geek_catering_app;
