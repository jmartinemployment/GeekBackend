-- 0192: repeat business (blueprint Sprint 10).
--
-- Standing orders (10.3): a customer's order that repeats on weekdays at a local time, from a template copied from one of their jobs.
-- Saving one schedules the generation of its next occurrence, "generate N days ahead"; generating one occurrence schedules the one after
-- it. There is no sweep. Each generated job is its own job, edited on its own; the template never changes when a job does.

CREATE TABLE IF NOT EXISTS geek_catering.standing_orders (
    business_id          uuid NOT NULL REFERENCES geek_catering.businesses (id),
    id                   uuid NOT NULL,
    location_id          uuid NOT NULL REFERENCES geek_catering.locations (id),
    customer_id          text NOT NULL,
    contact_id           text NULL,
    name                 text NOT NULL,
    weekdays             jsonb NOT NULL DEFAULT '[]'::jsonb,
    local_time           time NOT NULL,
    generate_days_ahead  integer NOT NULL DEFAULT 7,
    starts_on            date NOT NULL,
    ends_on              date NULL,
    active               boolean NOT NULL DEFAULT true,
    template             jsonb NOT NULL,
    next_on              date NULL,
    last_generated_on    date NULL,
    created_at           timestamptz NOT NULL DEFAULT now(),
    created_by           text NULL,
    CONSTRAINT pk_standing_orders PRIMARY KEY (business_id, id),
    CONSTRAINT uq_standing_orders_id UNIQUE (id),
    CONSTRAINT ck_standing_orders_name CHECK (length(btrim(name)) BETWEEN 1 AND 80),
    CONSTRAINT ck_standing_orders_ahead CHECK (generate_days_ahead BETWEEN 1 AND 60),
    CONSTRAINT ck_standing_orders_dates CHECK (ends_on IS NULL OR ends_on >= starts_on)
);
CREATE INDEX IF NOT EXISTS ix_standing_orders_customer ON geek_catering.standing_orders (business_id, customer_id);

-- The job an occurrence made, once per standing order and local day.
ALTER TABLE geek_catering.fulfillments ADD COLUMN IF NOT EXISTS standing_order_id uuid NULL REFERENCES geek_catering.standing_orders (id);
ALTER TABLE geek_catering.fulfillments ADD COLUMN IF NOT EXISTS standing_occurrence date NULL;
CREATE UNIQUE INDEX IF NOT EXISTS ux_fulfillments_standing_occurrence
    ON geek_catering.fulfillments (business_id, standing_order_id, standing_occurrence) WHERE standing_order_id IS NOT NULL;

DO $$
BEGIN
    ALTER TABLE geek_catering.standing_orders ENABLE ROW LEVEL SECURITY;
    ALTER TABLE geek_catering.standing_orders FORCE ROW LEVEL SECURITY;
    DROP POLICY IF EXISTS tenant_isolation ON geek_catering.standing_orders;
    CREATE POLICY tenant_isolation ON geek_catering.standing_orders
        USING (business_id = nullif(current_setting('app.business_id', true), '')::uuid)
        WITH CHECK (business_id = nullif(current_setting('app.business_id', true), '')::uuid);
    GRANT SELECT, INSERT, UPDATE, DELETE ON geek_catering.standing_orders TO geek_catering_app;
END
$$;
