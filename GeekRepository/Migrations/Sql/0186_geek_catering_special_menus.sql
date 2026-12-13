-- 0186: special menus (blueprint Sprint 5.8).
--
-- A special menu belongs to a location: a name, its own link (/order?menu={slug}), the first and last day it is offered, whether it
-- adds to or replaces the default menu on those days, its items (jsonb list of item ids, which may be items kept off the default
-- storefront), and what it overrides on its days (jsonb CateringSpecialMenuOverrides: first and last slot, notice, capacity per slot).

CREATE TABLE IF NOT EXISTS geek_catering.special_menus (
    business_id  uuid NOT NULL REFERENCES geek_catering.businesses (id),
    id           uuid NOT NULL,
    location_id  uuid NOT NULL,
    name         text NOT NULL,
    slug         text NOT NULL,
    starts_on    date NOT NULL,
    ends_on      date NOT NULL,
    mode         text NOT NULL,
    item_ids     jsonb NOT NULL DEFAULT '[]'::jsonb,
    overrides    jsonb NOT NULL DEFAULT '{}'::jsonb,
    created_at   timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT pk_special_menus PRIMARY KEY (business_id, id),
    CONSTRAINT uq_special_menus_slug UNIQUE (business_id, slug),
    CONSTRAINT ck_special_menus_dates CHECK (ends_on >= starts_on),
    CONSTRAINT ck_special_menus_mode CHECK (mode IN ('add', 'replace'))
);
CREATE INDEX IF NOT EXISTS ix_special_menus_location ON geek_catering.special_menus (business_id, location_id, ends_on);

ALTER TABLE geek_catering.special_menus ENABLE ROW LEVEL SECURITY;
ALTER TABLE geek_catering.special_menus FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON geek_catering.special_menus;
CREATE POLICY tenant_isolation ON geek_catering.special_menus
    USING (business_id = nullif(current_setting('app.business_id', true), '')::uuid)
    WITH CHECK (business_id = nullif(current_setting('app.business_id', true), '')::uuid);
GRANT SELECT, INSERT, UPDATE, DELETE ON geek_catering.special_menus TO geek_catering_app;
