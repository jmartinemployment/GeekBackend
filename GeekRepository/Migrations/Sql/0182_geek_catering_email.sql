-- Track P4: transactional email. Every message sent for a business (business-scoped, forced row-level security), and the addresses that
-- bounced or complained (platform-wide: an address that cannot take mail cannot take it from any business). No existing rows change.

CREATE TABLE IF NOT EXISTS geek_catering.email_messages (
    business_id     uuid NOT NULL REFERENCES geek_catering.businesses (id),
    id              uuid NOT NULL,
    provider_id     text NULL,
    recipient       text NOT NULL,
    purpose         text NOT NULL,
    subject         text NOT NULL,
    fulfillment_id  uuid NULL,
    status          text NOT NULL,
    detail          text NULL,
    created_at      timestamptz NOT NULL DEFAULT now(),
    updated_at      timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT pk_email_messages PRIMARY KEY (business_id, id),
    CONSTRAINT ck_email_messages_status CHECK (status IN ('sent', 'delivered', 'bounced', 'complained', 'failed', 'suppressed'))
);
CREATE INDEX IF NOT EXISTS ix_email_messages_provider ON geek_catering.email_messages (business_id, provider_id);
CREATE INDEX IF NOT EXISTS ix_email_messages_job ON geek_catering.email_messages (business_id, fulfillment_id);
ALTER TABLE geek_catering.email_messages ENABLE ROW LEVEL SECURITY;
ALTER TABLE geek_catering.email_messages FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON geek_catering.email_messages;
CREATE POLICY tenant_isolation ON geek_catering.email_messages
    USING (business_id = nullif(current_setting('app.business_id', true), '')::uuid)
    WITH CHECK (business_id = nullif(current_setting('app.business_id', true), '')::uuid);
GRANT SELECT, INSERT, UPDATE, DELETE ON geek_catering.email_messages TO geek_catering_app;

CREATE TABLE IF NOT EXISTS geek_catering.email_suppressions (
    address     text PRIMARY KEY,
    reason      text NOT NULL,
    created_at  timestamptz NOT NULL DEFAULT now()
);
GRANT SELECT, INSERT, UPDATE, DELETE ON geek_catering.email_suppressions TO geek_catering_app;
