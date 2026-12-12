-- 0166: the staff frame's notifications (blueprint Sprint 2.1).
--
-- One feed per business, newest first. Each person marks their own rows read: a row is unread for a person until they open it, so a
-- payment recorded by one person stays unread for another. The person who caused a row has it read already. People are GeekOAuth
-- subjects (sub); catering keeps no person table.

CREATE TABLE IF NOT EXISTS geek_catering.notifications (
    business_id  uuid NOT NULL REFERENCES geek_catering.businesses (id),
    id           uuid NOT NULL,
    type         text NOT NULL,
    title        text NOT NULL,
    detail       text NULL,
    job_id       uuid NULL,
    created_by   text NULL,
    created_at   timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT pk_notifications PRIMARY KEY (business_id, id),
    CONSTRAINT ck_notifications_type CHECK (type IN ('payment_recorded', 'storefront_order')),
    CONSTRAINT ck_notifications_title CHECK (length(btrim(title)) BETWEEN 1 AND 200)
);
CREATE INDEX IF NOT EXISTS ix_notifications_newest ON geek_catering.notifications (business_id, created_at DESC);

CREATE TABLE IF NOT EXISTS geek_catering.notification_reads (
    business_id      uuid NOT NULL,
    notification_id  uuid NOT NULL,
    person           text NOT NULL,
    read_at          timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT pk_notification_reads PRIMARY KEY (business_id, notification_id, person),
    CONSTRAINT fk_notification_reads_notification FOREIGN KEY (business_id, notification_id)
        REFERENCES geek_catering.notifications (business_id, id) ON DELETE CASCADE
);

DO $$
DECLARE
    tbl text;
BEGIN
    FOREACH tbl IN ARRAY ARRAY['notifications', 'notification_reads']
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

-- Search (Sprint 2.1) matches a phone typed any way: the digits only.
CREATE INDEX IF NOT EXISTS ix_books_customers_name ON geek_catering.books_customers (business_id, lower(name));
CREATE INDEX IF NOT EXISTS ix_books_contacts_name ON geek_catering.books_contacts (business_id, lower(name));
