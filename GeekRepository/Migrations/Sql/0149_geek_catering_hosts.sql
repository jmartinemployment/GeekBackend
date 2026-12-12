-- 0149: Geek-Cater guest hosts (blueprint Track P1.3).
--
-- A request host names exactly one business. Every business gets one platform host,
-- {slug}.geek-cater.geekatyourspot.com, served by a single wildcard domain on Vercel. White label later adds custom
-- domains as more rows (kind 'custom') in this same table, so nothing here is rebuilt.
--
-- Guest pages resolve their business from the host before any business is known, so this table has no row-level
-- security policy, like businesses. It holds no customer data.

CREATE TABLE IF NOT EXISTS geek_catering.business_hosts (
    host          text PRIMARY KEY,
    business_id   uuid NOT NULL REFERENCES geek_catering.businesses (id) ON DELETE CASCADE,
    kind          text NOT NULL DEFAULT 'platform',
    created_at    timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_business_hosts_kind CHECK (kind IN ('platform', 'custom')),
    CONSTRAINT ck_business_hosts_canonical CHECK (host = lower(host) AND host !~ '[:/\s]')
);

CREATE INDEX IF NOT EXISTS ix_business_hosts_business_id ON geek_catering.business_hosts (business_id);

INSERT INTO geek_catering.business_hosts (host, business_id, kind)
SELECT b.slug || '.geek-cater.geekatyourspot.com', b.id, 'platform'
FROM geek_catering.businesses b
ON CONFLICT (host) DO NOTHING;

GRANT SELECT, INSERT, DELETE ON geek_catering.business_hosts TO geek_catering_app;
