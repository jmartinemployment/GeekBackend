-- 0140: workspace Brand Design Tokens and structured carousel blueprints + render preflight reports.
--
-- Additive only and idempotent: safe to run more than once.
-- Every ALTER TABLE ... ADD COLUMN IF NOT EXISTS stays on one line for StoreSchemaParityTests.

ALTER TABLE geek_workspaces.brand_profiles ADD COLUMN IF NOT EXISTS brand_design_tokens_json jsonb NOT NULL DEFAULT '{}'::jsonb;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'ck_brand_profiles_design_tokens_object'
    ) THEN
        ALTER TABLE geek_workspaces.brand_profiles
            ADD CONSTRAINT ck_brand_profiles_design_tokens_object
            CHECK (jsonb_typeof(brand_design_tokens_json) = 'object');
    END IF;
END $$;

-- Seed operator workspaces with Geek @ Your Spot's navy/orange/white design tokens without altering custom values.
UPDATE geek_workspaces.brand_profiles p
   SET brand_design_tokens_json = '{
        "primaryHex": "#0B162A",
        "secondaryHex": "#1E293B",
        "accentHex": "#C83803",
        "backgroundHex": "#FFFFFF",
        "textHex": "#0B162A",
        "safeMarginPx": 88,
        "defaultCarouselAspectRatio": "4:5",
        "logoPlacement": "bottom_left"
    }'::jsonb
  FROM geek_workspaces.workspaces w
 WHERE p.workspace_id = w.id
   AND w.operator_since IS NOT NULL
   AND p.kind = 'brand_base'
   AND p.brand_design_tokens_json = '{}'::jsonb;

ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS carousel_spec_json jsonb NULL;
ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS render_preflight_json jsonb NULL;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'ck_agent_run_drafts_carousel_spec_object'
    ) THEN
        ALTER TABLE content_creator.agent_run_drafts
            ADD CONSTRAINT ck_agent_run_drafts_carousel_spec_object
            CHECK (carousel_spec_json IS NULL OR jsonb_typeof(carousel_spec_json) = 'object');
    END IF;

    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'ck_agent_run_drafts_render_preflight_object'
    ) THEN
        ALTER TABLE content_creator.agent_run_drafts
            ADD CONSTRAINT ck_agent_run_drafts_render_preflight_object
            CHECK (render_preflight_json IS NULL OR jsonb_typeof(render_preflight_json) = 'object');
    END IF;
END $$;
