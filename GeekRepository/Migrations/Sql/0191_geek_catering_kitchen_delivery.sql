-- 0191: kitchen and delivery (blueprint Sprint 9).
--
-- Printed papers (9.1): the last revision each paper of a job was printed at, so the kitchen card and Today can say what changed since.
--
-- Prep check-offs (9.2): a check on one prep task of a job, with the quantity it was checked at. A later revision that changes that
-- quantity leaves the check standing as "changed"; one that does not keeps it checked.
--
-- Drivers (9.5, 9.6): who drives a delivery, in which vehicle, in what stop order, and when they set off and arrived. A delivery proof
-- gains a photo and a signature (file keys only), food temperatures and a note when a temperature is outside the safe range.

-- Drivers and stop times ----------------------------------------------------------------------------------------------------------
ALTER TABLE geek_catering.fulfillments ADD COLUMN IF NOT EXISTS driver_id text NULL;
ALTER TABLE geek_catering.fulfillments ADD COLUMN IF NOT EXISTS driver_name text NULL;
ALTER TABLE geek_catering.fulfillments ADD COLUMN IF NOT EXISTS vehicle text NULL;
ALTER TABLE geek_catering.fulfillments ADD COLUMN IF NOT EXISTS stop_order integer NULL;
ALTER TABLE geek_catering.fulfillments ADD COLUMN IF NOT EXISTS on_my_way_at timestamptz NULL;
ALTER TABLE geek_catering.fulfillments ADD COLUMN IF NOT EXISTS arrived_at timestamptz NULL;
ALTER TABLE geek_catering.fulfillments DROP CONSTRAINT IF EXISTS ck_fulfillments_driver;
ALTER TABLE geek_catering.fulfillments ADD CONSTRAINT ck_fulfillments_driver
    CHECK ((driver_id IS NULL AND driver_name IS NULL) OR (length(driver_id) BETWEEN 1 AND 200 AND length(btrim(driver_name)) BETWEEN 1 AND 120));
ALTER TABLE geek_catering.fulfillments DROP CONSTRAINT IF EXISTS ck_fulfillments_vehicle;
ALTER TABLE geek_catering.fulfillments ADD CONSTRAINT ck_fulfillments_vehicle CHECK (vehicle IS NULL OR length(btrim(vehicle)) BETWEEN 1 AND 60);
CREATE INDEX IF NOT EXISTS ix_fulfillments_driver ON geek_catering.fulfillments (business_id, driver_id, deliver_by_at) WHERE driver_id IS NOT NULL;

-- Delivery proof ------------------------------------------------------------------------------------------------------------------
ALTER TABLE geek_catering.delivery_proofs ADD COLUMN IF NOT EXISTS photo_key text NULL;
ALTER TABLE geek_catering.delivery_proofs ADD COLUMN IF NOT EXISTS signature_key text NULL;
ALTER TABLE geek_catering.delivery_proofs ADD COLUMN IF NOT EXISTS cold_temp_f numeric(5, 1) NULL;
ALTER TABLE geek_catering.delivery_proofs ADD COLUMN IF NOT EXISTS hot_temp_f numeric(5, 1) NULL;
ALTER TABLE geek_catering.delivery_proofs ADD COLUMN IF NOT EXISTS temp_note text NULL;
ALTER TABLE geek_catering.delivery_proofs ADD COLUMN IF NOT EXISTS recorded_by text NULL;
ALTER TABLE geek_catering.delivery_proofs DROP CONSTRAINT IF EXISTS ck_delivery_proofs_temps;
ALTER TABLE geek_catering.delivery_proofs ADD CONSTRAINT ck_delivery_proofs_temps
    CHECK ((cold_temp_f IS NULL OR cold_temp_f BETWEEN -40 AND 250) AND (hot_temp_f IS NULL OR hot_temp_f BETWEEN -40 AND 250)
        AND (temp_note IS NULL OR length(temp_note) <= 500));

-- Printed papers ------------------------------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS geek_catering.paper_prints (
    business_id      uuid NOT NULL REFERENCES geek_catering.businesses (id),
    fulfillment_id   uuid NOT NULL REFERENCES geek_catering.fulfillments (id),
    kind             text NOT NULL,
    revision         integer NOT NULL,
    printed_at       timestamptz NOT NULL DEFAULT now(),
    printed_by       text NULL,
    CONSTRAINT pk_paper_prints PRIMARY KEY (business_id, fulfillment_id, kind),
    CONSTRAINT ck_paper_prints_revision CHECK (revision >= 1)
);

-- Prep check-offs -----------------------------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS geek_catering.prep_checks (
    business_id      uuid NOT NULL REFERENCES geek_catering.businesses (id),
    fulfillment_id   uuid NOT NULL REFERENCES geek_catering.fulfillments (id),
    task_key         text NOT NULL,
    quantity         numeric(14, 3) NOT NULL,
    revision         integer NOT NULL,
    checked_at       timestamptz NOT NULL DEFAULT now(),
    checked_by       text NULL,
    CONSTRAINT pk_prep_checks PRIMARY KEY (business_id, fulfillment_id, task_key),
    CONSTRAINT ck_prep_checks_key CHECK (length(task_key) BETWEEN 1 AND 300)
);

DO $$
DECLARE
    tbl text;
BEGIN
    FOREACH tbl IN ARRAY ARRAY['paper_prints', 'prep_checks']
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
