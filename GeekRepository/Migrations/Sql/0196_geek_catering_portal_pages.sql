-- 0196: DNN-style White-Label Client Portal settings and customizable pages/modules.
-- Every table is tenant-isolated with FORCE ROW LEVEL SECURITY and granted to geek_catering_app.

CREATE TABLE IF NOT EXISTS geek_catering.portal_settings (
    business_id      uuid PRIMARY KEY REFERENCES geek_catering.businesses (id) ON DELETE CASCADE,
    portal_title     text NOT NULL DEFAULT 'Catering Portal',
    theme_mode       text NOT NULL DEFAULT 'dark',
    primary_hex      text NOT NULL DEFAULT '#0B162A',
    accent_hex       text NOT NULL DEFAULT '#C83803',
    surface_hex      text NOT NULL DEFAULT '#132340',
    font_pair        text NOT NULL DEFAULT 'sora-figtree',
    logo_url         text NULL,
    favicon_url      text NULL,
    header_links     jsonb NOT NULL DEFAULT '[]'::jsonb,
    footer_text      text NULL,
    support_email    text NULL,
    support_phone    text NULL,
    show_powered_by  boolean NOT NULL DEFAULT false,
    updated_at       timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_portal_theme_mode CHECK (theme_mode IN ('dark', 'light')),
    CONSTRAINT ck_portal_font_pair CHECK (font_pair IN ('sora-figtree', 'inter-system', 'playfair-lato'))
);

ALTER TABLE geek_catering.portal_settings ENABLE ROW LEVEL SECURITY;
ALTER TABLE geek_catering.portal_settings FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON geek_catering.portal_settings;
CREATE POLICY tenant_isolation ON geek_catering.portal_settings
    USING (business_id = nullif(current_setting('app.business_id', true), '')::uuid)
    WITH CHECK (business_id = nullif(current_setting('app.business_id', true), '')::uuid);

GRANT SELECT, INSERT, UPDATE, DELETE ON geek_catering.portal_settings TO geek_catering_app;

CREATE TABLE IF NOT EXISTS geek_catering.portal_pages (
    id           uuid PRIMARY KEY,
    business_id  uuid NOT NULL REFERENCES geek_catering.businesses (id) ON DELETE CASCADE,
    slug         text NOT NULL,
    title        text NOT NULL,
    nav_order    integer NOT NULL DEFAULT 0,
    show_in_nav  boolean NOT NULL DEFAULT true,
    visibility   text NOT NULL DEFAULT 'public_anonymous',
    modules      jsonb NOT NULL DEFAULT '[]'::jsonb,
    published    boolean NOT NULL DEFAULT true,
    updated_at   timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT uq_portal_pages_business_slug UNIQUE (business_id, slug),
    CONSTRAINT ck_portal_pages_visibility CHECK (visibility IN ('public_anonymous', 'authenticated_client', 'staff_only'))
);

CREATE INDEX IF NOT EXISTS ix_portal_pages_business_nav
    ON geek_catering.portal_pages (business_id, nav_order, slug);

ALTER TABLE geek_catering.portal_pages ENABLE ROW LEVEL SECURITY;
ALTER TABLE geek_catering.portal_pages FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON geek_catering.portal_pages;
CREATE POLICY tenant_isolation ON geek_catering.portal_pages
    USING (business_id = nullif(current_setting('app.business_id', true), '')::uuid)
    WITH CHECK (business_id = nullif(current_setting('app.business_id', true), '')::uuid);

GRANT SELECT, INSERT, UPDATE, DELETE ON geek_catering.portal_pages TO geek_catering_app;

-- Backfill default portal_settings and starter DNN pages for every existing business (including Demo).
INSERT INTO geek_catering.portal_settings (business_id, portal_title, footer_text, show_powered_by)
SELECT b.id, b.name, 'Catering orders, event quotes, and delivery support.', false
FROM geek_catering.businesses b
ON CONFLICT (business_id) DO NOTHING;

INSERT INTO geek_catering.portal_pages (id, business_id, slug, title, nav_order, show_in_nav, visibility, modules, published)
SELECT gen_random_uuid(), b.id, 'home', 'Home', 0, true, 'public_anonymous',
    jsonb_build_array(
        jsonb_build_object('type', 'hero', 'heading', b.name || ' Catering', 'subheading', 'Order curated catering trays online or request a tailored event proposal.', 'ctaLabel', 'Order Now', 'ctaHref', '/order'),
        jsonb_build_object('type', 'featured_menu', 'heading', 'Popular Catering Selections', 'subheading', 'Freshly prepared trays sized for teams, boardrooms, and celebrations.'),
        jsonb_build_object('type', 'quote_cta', 'heading', 'Planning a larger event?', 'subheading', 'Share your date, guest count, and preferences for a custom proposal.', 'ctaLabel', 'Request a Quote', 'ctaHref', '/quote')
    ), true
FROM geek_catering.businesses b
ON CONFLICT (business_id, slug) DO NOTHING;

INSERT INTO geek_catering.portal_pages (id, business_id, slug, title, nav_order, show_in_nav, visibility, modules, published)
SELECT gen_random_uuid(), b.id, 'menu', 'Menu', 1, true, 'public_anonymous',
    jsonb_build_array(
        jsonb_build_object('type', 'order_now_cta', 'heading', 'Order Catering Online', 'subheading', 'Choose your date, guest count, and items directly from our live menu.', 'ctaLabel', 'Start an Order', 'ctaHref', '/order')
    ), true
FROM geek_catering.businesses b
ON CONFLICT (business_id, slug) DO NOTHING;

INSERT INTO geek_catering.portal_pages (id, business_id, slug, title, nav_order, show_in_nav, visibility, modules, published)
SELECT gen_random_uuid(), b.id, 'quote', 'Request a Quote', 2, true, 'public_anonymous',
    jsonb_build_array(
        jsonb_build_object('type', 'quote_cta', 'heading', 'Custom Event Proposals', 'subheading', 'Tell us about your event and receive a detailed menu and pricing link.', 'ctaLabel', 'Request a Quote', 'ctaHref', '/quote')
    ), true
FROM geek_catering.businesses b
ON CONFLICT (business_id, slug) DO NOTHING;

INSERT INTO geek_catering.portal_pages (id, business_id, slug, title, nav_order, show_in_nav, visibility, modules, published)
SELECT gen_random_uuid(), b.id, 'my-orders', 'My Orders', 3, true, 'authenticated_client',
    jsonb_build_array(
        jsonb_build_object('type', 'rich_text', 'heading', 'Company Orders & Reordering', 'body', 'View upcoming deliveries, past catering orders, and invoices for your company account.')
    ), true
FROM geek_catering.businesses b
ON CONFLICT (business_id, slug) DO NOTHING;

INSERT INTO geek_catering.portal_pages (id, business_id, slug, title, nav_order, show_in_nav, visibility, modules, published)
SELECT gen_random_uuid(), b.id, 'policies', 'Allergens & Policies', 4, true, 'public_anonymous',
    jsonb_build_array(
        jsonb_build_object('type', 'allergen_policy', 'heading', 'Dietary & Allergen Care', 'body', 'Every catering order is labeled with major allergens. Let our team know about severe allergies when placing your order or quote request.'),
        jsonb_build_object('type', 'contact_card', 'heading', 'Questions for our catering team?', 'body', 'Reach out ahead of your event for custom dietary packages, setup requests, or billing questions.')
    ), true
FROM geek_catering.businesses b
ON CONFLICT (business_id, slug) DO NOTHING;
