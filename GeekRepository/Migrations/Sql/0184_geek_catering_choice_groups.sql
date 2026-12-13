-- 0184: choice groups and modifiers (blueprint Sprint 5.3).
--
-- An item keeps its choice groups as jsonb (CateringChoiceGroup: name, least and most picks, options with a price change). A line keeps
-- what it picked as jsonb (CateringLineChoice: every group the item had then, its bounds, and the options picked with their price changes
-- then), so a later menu edit never changes an order or a sent proposal. Existing rows have no groups and no picks.

ALTER TABLE geek_catering.catering_items ADD COLUMN IF NOT EXISTS choice_groups jsonb NOT NULL DEFAULT '[]'::jsonb;
ALTER TABLE geek_catering.proposal_lines ADD COLUMN IF NOT EXISTS choices jsonb NOT NULL DEFAULT '[]'::jsonb;
ALTER TABLE geek_catering.fulfillment_lines ADD COLUMN IF NOT EXISTS choices jsonb NOT NULL DEFAULT '[]'::jsonb;

-- The demo caterer's box lunch gets "Sides, choose 2" (Taipa's sides), so the storefront demo builds a cart with a Choose 2 package.
-- Only the demo business, only an item with no groups yet, run inside that business so forced row-level security never hides its rows.
DO $$
DECLARE
    b record;
BEGIN
    FOR b IN SELECT id FROM geek_catering.businesses WHERE id = 'c0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11'
    LOOP
        PERFORM set_config('app.business_id', b.id::text, true);
        UPDATE geek_catering.catering_items
           SET choice_groups = jsonb_build_array(jsonb_build_object(
                   'id', gen_random_uuid(), 'name', 'Sides', 'min', 2, 'max', 2,
                   'options', jsonb_build_array(
                       jsonb_build_object('id', gen_random_uuid(), 'name', 'Arroz chaufa', 'priceChangeCents', 0),
                       jsonb_build_object('id', gen_random_uuid(), 'name', 'Yuca frita', 'priceChangeCents', 0),
                       jsonb_build_object('id', gen_random_uuid(), 'name', 'Ensalada de la casa', 'priceChangeCents', 0),
                       jsonb_build_object('id', gen_random_uuid(), 'name', 'Papa a la huancaína', 'priceChangeCents', 150))))
         WHERE business_id = b.id AND id = 'b0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11' AND choice_groups = '[]'::jsonb;
    END LOOP;
    PERFORM set_config('app.business_id', '', true);
END
$$;
