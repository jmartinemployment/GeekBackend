-- 0193: clients (the portal).
--
-- A client of a caterer signs in to the same Geek-Cater site as its staff, with the catering.client role GeekOAuth holds. This is the
-- person's link to one of the caterer's accounts (a Geek-Accounting customer and contact), and their request while it waits for approval.
-- An invitation lets staff give an account's contact a sign-in directly; only its token's SHA-256 is kept.

CREATE TABLE IF NOT EXISTS geek_catering.client_logins (
    business_id   uuid NOT NULL REFERENCES geek_catering.businesses (id),
    user_id       text NOT NULL,
    email         text NOT NULL,
    name          text NOT NULL,
    company       text NULL,
    phone         text NULL,
    status        text NOT NULL DEFAULT 'pending',
    customer_id   text NULL,
    contact_id    text NULL,
    created_at    timestamptz NOT NULL DEFAULT now(),
    decided_at    timestamptz NULL,
    decided_by    text NULL,
    CONSTRAINT pk_client_logins PRIMARY KEY (business_id, user_id),
    CONSTRAINT ck_client_logins_status CHECK (status IN ('pending', 'active', 'declined', 'removed')),
    CONSTRAINT ck_client_logins_account CHECK (status <> 'active' OR customer_id IS NOT NULL)
);
CREATE INDEX IF NOT EXISTS ix_client_logins_customer ON geek_catering.client_logins (business_id, customer_id);

CREATE TABLE IF NOT EXISTS geek_catering.client_invites (
    business_id   uuid NOT NULL REFERENCES geek_catering.businesses (id),
    id            uuid NOT NULL,
    token_hash    text NOT NULL,
    email         text NOT NULL,
    name          text NOT NULL,
    customer_id   text NOT NULL,
    contact_id    text NULL,
    expires_at    timestamptz NOT NULL,
    created_at    timestamptz NOT NULL DEFAULT now(),
    created_by    text NULL,
    accepted_at   timestamptz NULL,
    accepted_by   text NULL,
    revoked_at    timestamptz NULL,
    CONSTRAINT pk_client_invites PRIMARY KEY (business_id, id),
    CONSTRAINT uq_client_invites_token UNIQUE (token_hash)
);

DO $$
BEGIN
    ALTER TABLE geek_catering.client_logins ENABLE ROW LEVEL SECURITY;
    ALTER TABLE geek_catering.client_logins FORCE ROW LEVEL SECURITY;
    DROP POLICY IF EXISTS tenant_isolation ON geek_catering.client_logins;
    CREATE POLICY tenant_isolation ON geek_catering.client_logins
        USING (business_id = nullif(current_setting('app.business_id', true), '')::uuid)
        WITH CHECK (business_id = nullif(current_setting('app.business_id', true), '')::uuid);
    GRANT SELECT, INSERT, UPDATE, DELETE ON geek_catering.client_logins TO geek_catering_app;

    ALTER TABLE geek_catering.client_invites ENABLE ROW LEVEL SECURITY;
    ALTER TABLE geek_catering.client_invites FORCE ROW LEVEL SECURITY;
    DROP POLICY IF EXISTS tenant_isolation ON geek_catering.client_invites;
    CREATE POLICY tenant_isolation ON geek_catering.client_invites
        USING (business_id = nullif(current_setting('app.business_id', true), '')::uuid)
        WITH CHECK (business_id = nullif(current_setting('app.business_id', true), '')::uuid);
    GRANT SELECT, INSERT, UPDATE, DELETE ON geek_catering.client_invites TO geek_catering_app;
END
$$;
