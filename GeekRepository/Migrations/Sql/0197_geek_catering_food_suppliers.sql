-- 0197: Predefined & customizable online food suppliers, order-guide catalog, ingredients, recipe costing/allergens,
-- consolidated Event-to-PO procurement, and 3-way receiving match.

CREATE TABLE IF NOT EXISTS geek_catering.supplier_templates (
    slug            text PRIMARY KEY,
    display_name    text NOT NULL,
    category        text NOT NULL,
    ordering_mode   text NOT NULL,
    website_url     text NULL,
    required_fields jsonb NOT NULL DEFAULT '[]'::jsonb,
    delivery_notes  text NULL,
    active          boolean NOT NULL DEFAULT true,
    CONSTRAINT ck_supplier_templates_mode CHECK (ordering_mode IN ('api', 'edi', 'email_po', 'csv_order_guide', 'manual'))
);

GRANT SELECT ON geek_catering.supplier_templates TO geek_catering_app;

INSERT INTO geek_catering.supplier_templates (slug, display_name, category, ordering_mode, website_url, required_fields, delivery_notes, active)
VALUES
    ('sysco', 'Sysco', 'Broadline Foodservice', 'csv_order_guide', 'https://shop.sysco.com', '["accountNumber","orderEmail","shipToAddress","cutoffTime"]'::jsonb, 'Supports Sysco Shop order-guide CSV imports, emailed POs, and EDI 850.', true),
    ('us_foods', 'US Foods', 'Broadline Foodservice', 'csv_order_guide', 'https://order.usfoods.com', '["accountNumber","orderEmail","shipToAddress","cutoffTime"]'::jsonb, 'Supports MOXie / US Foods order-guide CSV imports, emailed POs, and EDI.', true),
    ('pfg', 'Performance Foodservice (PFG)', 'Broadline Foodservice', 'email_po', 'https://www.performancefoodservice.com', '["accountNumber","orderEmail","shipToAddress"]'::jsonb, 'Supports CustomerFirst order guides and emailed purchase orders.', true),
    ('gfs', 'Gordon Food Service (GFS)', 'Broadline Foodservice', 'email_po', 'https://www.gfs.com', '["accountNumber","orderEmail","shipToAddress"]'::jsonb, 'Supports Gordon Ordering exports and emailed purchase orders.', true),
    ('restaurant_depot', 'Restaurant Depot', 'Cash & Carry / Wholesale', 'manual', 'https://www.restaurantdepot.com', '["accountNumber","shipToAddress"]'::jsonb, 'Wholesale club pickup or regional delivery orders.', true),
    ('webstaurant', 'WebstaurantStore', 'Equipment & Disposables', 'email_po', 'https://www.webstaurantstore.com', '["accountNumber","orderEmail","shipToAddress"]'::jsonb, 'Chafers, disposables, catering packaging, and dry goods.', true),
    ('baldor', 'Baldor Specialty Foods', 'Produce & Specialty', 'api', 'https://www.baldorfood.com', '["accountNumber","orderEndpointUrl","apiCredentials","shipToAddress","cutoffTime"]'::jsonb, 'Fresh produce, dairy, and specialty chef ingredients.', true),
    ('custom', 'Custom / Local Purveyor', 'Local / Specialty', 'email_po', NULL, '["orderEmail","shipToAddress"]'::jsonb, 'Local bakery, butcher, produce farm, or specialty purveyor.', true)
ON CONFLICT (slug) DO NOTHING;

CREATE TABLE IF NOT EXISTS geek_catering.portal_suppliers (
    id                      uuid PRIMARY KEY,
    business_id             uuid NOT NULL REFERENCES geek_catering.businesses (id) ON DELETE CASCADE,
    template_slug           text NULL REFERENCES geek_catering.supplier_templates (slug) ON DELETE SET NULL,
    display_name            text NOT NULL,
    ordering_mode           text NOT NULL DEFAULT 'email_po',
    account_number          text NULL,
    order_endpoint_url      text NULL,
    order_email             text NULL,
    ship_to_address         text NULL,
    delivery_days           jsonb NOT NULL DEFAULT '[]'::jsonb,
    cutoff_time             text NULL,
    minimum_order_cents     integer NOT NULL DEFAULT 0,
    credentials_sealed      text NULL,
    online_ordering_enabled boolean NOT NULL DEFAULT false,
    accounting_vendor_id    text NULL,
    created_at              timestamptz NOT NULL DEFAULT now(),
    updated_at              timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_portal_suppliers_mode CHECK (ordering_mode IN ('api', 'edi', 'email_po', 'csv_order_guide', 'manual')),
    CONSTRAINT ck_portal_suppliers_min_order CHECK (minimum_order_cents >= 0)
);

CREATE INDEX IF NOT EXISTS ix_portal_suppliers_business
    ON geek_catering.portal_suppliers (business_id, display_name);

CREATE TABLE IF NOT EXISTS geek_catering.supplier_products (
    id                    uuid PRIMARY KEY,
    business_id           uuid NOT NULL REFERENCES geek_catering.businesses (id) ON DELETE CASCADE,
    portal_supplier_id    uuid NOT NULL REFERENCES geek_catering.portal_suppliers (id) ON DELETE CASCADE,
    sku                   text NOT NULL,
    name                  text NOT NULL,
    pack_size             text NOT NULL DEFAULT '1 case',
    unit                  text NOT NULL DEFAULT 'lb',
    case_price_cents      integer NOT NULL DEFAULT 0,
    allergens             jsonb NOT NULL DEFAULT '[]'::jsonb,
    may_contain_allergens jsonb NOT NULL DEFAULT '[]'::jsonb,
    in_stock              boolean NOT NULL DEFAULT true,
    last_synced_at        timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT uq_supplier_products_sku UNIQUE (business_id, portal_supplier_id, sku),
    CONSTRAINT ck_supplier_products_price CHECK (case_price_cents >= 0)
);

CREATE TABLE IF NOT EXISTS geek_catering.ingredients (
    id                            uuid PRIMARY KEY,
    business_id                   uuid NOT NULL REFERENCES geek_catering.businesses (id) ON DELETE CASCADE,
    name                          text NOT NULL,
    default_unit                  text NOT NULL DEFAULT 'lb',
    preferred_supplier_product_id uuid NULL REFERENCES geek_catering.supplier_products (id) ON DELETE SET NULL,
    yield_percent                 numeric(5, 2) NOT NULL DEFAULT 100.00,
    par_level                     numeric(10, 2) NOT NULL DEFAULT 0,
    allergens                     jsonb NOT NULL DEFAULT '[]'::jsonb,
    may_contain_allergens         jsonb NOT NULL DEFAULT '[]'::jsonb,
    unit_cost_cents               integer NOT NULL DEFAULT 0,
    updated_at                    timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT ck_ingredients_yield CHECK (yield_percent > 0 AND yield_percent <= 100),
    CONSTRAINT ck_ingredients_cost CHECK (unit_cost_cents >= 0)
);

CREATE INDEX IF NOT EXISTS ix_ingredients_business_name
    ON geek_catering.ingredients (business_id, name);

CREATE TABLE IF NOT EXISTS geek_catering.recipe_ingredients (
    id                   uuid PRIMARY KEY,
    business_id          uuid NOT NULL REFERENCES geek_catering.businesses (id) ON DELETE CASCADE,
    catering_item_id     uuid NOT NULL REFERENCES geek_catering.catering_items (id) ON DELETE CASCADE,
    ingredient_id        uuid NOT NULL REFERENCES geek_catering.ingredients (id) ON DELETE CASCADE,
    quantity_per_serving numeric(10, 4) NOT NULL,
    unit                 text NOT NULL DEFAULT 'oz',
    prep_note            text NULL,
    CONSTRAINT uq_recipe_ingredients_item_ing UNIQUE (business_id, catering_item_id, ingredient_id),
    CONSTRAINT ck_recipe_ingredients_qty CHECK (quantity_per_serving > 0)
);

CREATE TABLE IF NOT EXISTS geek_catering.purchase_orders (
    id                       uuid PRIMARY KEY,
    business_id              uuid NOT NULL REFERENCES geek_catering.businesses (id) ON DELETE CASCADE,
    portal_supplier_id       uuid NOT NULL REFERENCES geek_catering.portal_suppliers (id) ON DELETE RESTRICT,
    po_number                text NOT NULL,
    status                   text NOT NULL DEFAULT 'draft',
    requested_delivery_date  date NOT NULL,
    subtotal_cents           integer NOT NULL DEFAULT 0,
    notes                    text NULL,
    external_confirmation_id text NULL,
    accounting_bill_id       text NULL,
    submitted_at             timestamptz NULL,
    received_at              timestamptz NULL,
    created_at               timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT uq_purchase_orders_number UNIQUE (business_id, po_number),
    CONSTRAINT ck_purchase_orders_status CHECK (status IN ('draft', 'submitted', 'acknowledged', 'received', 'cancelled'))
);

CREATE INDEX IF NOT EXISTS ix_purchase_orders_business_date
    ON geek_catering.purchase_orders (business_id, requested_delivery_date DESC);

CREATE TABLE IF NOT EXISTS geek_catering.purchase_order_lines (
    id                       uuid PRIMARY KEY,
    business_id              uuid NOT NULL REFERENCES geek_catering.businesses (id) ON DELETE CASCADE,
    purchase_order_id        uuid NOT NULL REFERENCES geek_catering.purchase_orders (id) ON DELETE CASCADE,
    supplier_product_id      uuid NULL REFERENCES geek_catering.supplier_products (id) ON DELETE SET NULL,
    sku                      text NOT NULL,
    description              text NOT NULL,
    quantity_ordered         numeric(10, 2) NOT NULL,
    quantity_received        numeric(10, 2) NOT NULL DEFAULT 0,
    unit_price_cents         integer NOT NULL DEFAULT 0,
    received_unit_price_cents integer NULL,
    CONSTRAINT ck_po_lines_qty CHECK (quantity_ordered > 0 AND quantity_received >= 0)
);

CREATE TABLE IF NOT EXISTS geek_catering.receiving_logs (
    id                  uuid PRIMARY KEY,
    business_id         uuid NOT NULL REFERENCES geek_catering.businesses (id) ON DELETE CASCADE,
    purchase_order_id   uuid NOT NULL REFERENCES geek_catering.purchase_orders (id) ON DELETE CASCADE,
    received_by         text NULL,
    invoice_number      text NULL,
    invoice_total_cents integer NOT NULL DEFAULT 0,
    variance_cents      integer NOT NULL DEFAULT 0,
    notes               text NULL,
    received_at         timestamptz NOT NULL DEFAULT now()
);

DO $$
DECLARE
    tbl text;
BEGIN
    FOREACH tbl IN ARRAY ARRAY[
        'portal_suppliers',
        'supplier_products',
        'ingredients',
        'recipe_ingredients',
        'purchase_orders',
        'purchase_order_lines',
        'receiving_logs'
    ]
    LOOP
        EXECUTE format('ALTER TABLE geek_catering.%I ENABLE ROW LEVEL SECURITY', tbl);
        EXECUTE format('ALTER TABLE geek_catering.%I FORCE ROW LEVEL SECURITY', tbl);
        EXECUTE format('DROP POLICY IF EXISTS tenant_isolation ON geek_catering.%I', tbl);
        EXECUTE format(
            'CREATE POLICY tenant_isolation ON geek_catering.%I USING (business_id = nullif(current_setting(''app.business_id'', true), '''')::uuid) WITH CHECK (business_id = nullif(current_setting(''app.business_id'', true), '''')::uuid)',
            tbl);
        EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON geek_catering.%I TO geek_catering_app', tbl);
    END LOOP;
END $$;
