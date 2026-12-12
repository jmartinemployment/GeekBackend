-- 0168: menu item fields (blueprint Sprint 2.3).
--
-- An item gains its category, description, photo (a "menu" file key from P1.5), allergens from the business's own allergen list,
-- dietary tags, a tax category (Story 4.2 maps categories to Geek-Accounting taxes), and whether it is on the storefront and active.
-- Each business chooses its allergen list: the nine US major allergens (the default) or the 14 UK and EU allergens.

ALTER TABLE geek_catering.businesses ADD COLUMN IF NOT EXISTS allergen_list text NOT NULL DEFAULT 'us';
ALTER TABLE geek_catering.businesses DROP CONSTRAINT IF EXISTS ck_businesses_allergen_list;
ALTER TABLE geek_catering.businesses ADD CONSTRAINT ck_businesses_allergen_list CHECK (allergen_list IN ('us', 'uk_eu'));

ALTER TABLE geek_catering.catering_items ADD COLUMN IF NOT EXISTS category text NULL;
ALTER TABLE geek_catering.catering_items ADD COLUMN IF NOT EXISTS description text NULL;
ALTER TABLE geek_catering.catering_items ADD COLUMN IF NOT EXISTS photo_key text NULL;
ALTER TABLE geek_catering.catering_items ADD COLUMN IF NOT EXISTS allergens text[] NOT NULL DEFAULT '{}';
ALTER TABLE geek_catering.catering_items ADD COLUMN IF NOT EXISTS dietary_tags text[] NOT NULL DEFAULT '{}';
ALTER TABLE geek_catering.catering_items ADD COLUMN IF NOT EXISTS tax_category text NULL;
ALTER TABLE geek_catering.catering_items ADD COLUMN IF NOT EXISTS on_storefront boolean NOT NULL DEFAULT true;
ALTER TABLE geek_catering.catering_items ADD COLUMN IF NOT EXISTS active boolean NOT NULL DEFAULT true;

ALTER TABLE geek_catering.catering_items DROP CONSTRAINT IF EXISTS ck_items_text_lengths;
ALTER TABLE geek_catering.catering_items ADD CONSTRAINT ck_items_text_lengths CHECK (
    (category IS NULL OR length(category) BETWEEN 1 AND 60)
    AND (description IS NULL OR length(description) BETWEEN 1 AND 1000)
    AND (tax_category IS NULL OR length(tax_category) BETWEEN 1 AND 50));
ALTER TABLE geek_catering.catering_items DROP CONSTRAINT IF EXISTS ck_items_dietary_tags;
ALTER TABLE geek_catering.catering_items ADD CONSTRAINT ck_items_dietary_tags
    CHECK (dietary_tags <@ ARRAY['vegetarian', 'vegan', 'gluten_free', 'halal', 'kosher']::text[]);
ALTER TABLE geek_catering.catering_items DROP CONSTRAINT IF EXISTS ck_items_allergens;
ALTER TABLE geek_catering.catering_items ADD CONSTRAINT ck_items_allergens CHECK (allergens <@ ARRAY[
    'milk', 'eggs', 'fish', 'shellfish', 'crustaceans', 'molluscs', 'tree_nuts', 'peanuts', 'wheat', 'cereals_gluten', 'soybeans',
    'sesame', 'celery', 'lupin', 'mustard', 'sulphites']::text[]);

CREATE INDEX IF NOT EXISTS ix_items_category ON geek_catering.catering_items (business_id, location_id, category);
