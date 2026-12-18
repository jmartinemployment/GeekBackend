-- 0201: Support stored slide images (slide_media_ids) for Instagram carousels and Facebook multi-photo posts,
-- and allow campaign_post drafts to carry carousel_pdf (LinkedIn) and carousel_images (Instagram, Facebook).
--
-- Additive and idempotent. Every ALTER TABLE ... ADD COLUMN IF NOT EXISTS stays on one line for StoreSchemaParityTests.

ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS slide_media_ids jsonb NULL;
ALTER TABLE geek_publishing.posts ADD COLUMN IF NOT EXISTS slide_media_ids jsonb NULL;

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_slide_media_ids;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_slide_media_ids CHECK (
        slide_media_ids IS NULL OR jsonb_typeof(slide_media_ids) = 'array');

ALTER TABLE geek_publishing.posts DROP CONSTRAINT IF EXISTS ck_posts_slide_media_ids;
ALTER TABLE geek_publishing.posts
    ADD CONSTRAINT ck_posts_slide_media_ids CHECK (
        slide_media_ids IS NULL OR jsonb_typeof(slide_media_ids) = 'array');

ALTER TABLE geek_publishing.posts DROP CONSTRAINT IF EXISTS ck_posts_platform_fits;
ALTER TABLE geek_publishing.posts
    ADD CONSTRAINT ck_posts_platform_fits CHECK (
        (post_type = 'carousel_pdf' AND platform = 'linkedin') OR
        (post_type = 'carousel_images' AND platform IN ('instagram', 'facebook')) OR
        (post_type = 'authority_post' AND platform IN ('linkedin', 'facebook')) OR
        (post_type = 'short_video' AND platform IN ('youtube', 'facebook', 'instagram', 'linkedin')) OR
        (post_type = 'video_long_form' AND platform = 'youtube') OR
        (post_type = 'graphic' AND platform IN ('linkedin', 'facebook', 'instagram', 'google_business')));

ALTER TABLE geek_publishing.posts DROP CONSTRAINT IF EXISTS ck_posts_carousel;
ALTER TABLE geek_publishing.posts
    ADD CONSTRAINT ck_posts_carousel CHECK (
        (post_type NOT IN ('carousel_pdf', 'carousel_images') AND carousel_slides IS NULL AND slide_media_ids IS NULL) OR
        (post_type = 'carousel_pdf' AND (carousel_slides IS NULL OR jsonb_typeof(carousel_slides) = 'array') AND (carousel_slides IS NOT NULL OR media_id IS NOT NULL)) OR
        (post_type = 'carousel_images' AND (carousel_slides IS NULL OR jsonb_typeof(carousel_slides) = 'array') AND (carousel_slides IS NOT NULL OR (slide_media_ids IS NOT NULL AND jsonb_array_length(slide_media_ids) >= 2))));

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_platform_fits;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_platform_fits CHECK (
        (post_type IN ('article', 'carousel_pdf') AND platform = 'linkedin') OR
        (post_type = 'carousel_images' AND platform IN ('instagram', 'facebook')) OR
        (post_type = 'authority_post' AND platform IN ('linkedin', 'facebook')) OR
        (post_type = 'short_script' AND platform = 'youtube') OR
        (post_type = 'short_video' AND platform IN ('youtube', 'facebook', 'instagram', 'linkedin')) OR
        (post_type = 'video_long_form' AND platform = 'youtube') OR
        (post_type = 'graphic' AND platform IN ('linkedin', 'facebook', 'instagram', 'meta_ads', 'google_ads', 'google_business')));

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_carousel;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_carousel CHECK (
        (post_type NOT IN ('carousel_pdf', 'carousel_images') AND carousel_slides IS NULL AND slide_media_ids IS NULL) OR
        (post_type = 'carousel_pdf' AND (carousel_slides IS NULL OR jsonb_typeof(carousel_slides) = 'array') AND (carousel_slides IS NOT NULL OR media_id IS NOT NULL)) OR
        (post_type = 'carousel_images' AND (carousel_slides IS NULL OR jsonb_typeof(carousel_slides) = 'array') AND (carousel_slides IS NOT NULL OR (slide_media_ids IS NOT NULL AND jsonb_array_length(slide_media_ids) >= 2))));

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_campaign;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_campaign CHECK (
        method <> 'campaign_post' OR (
            run_id IS NULL
            AND post_type IN ('graphic', 'carousel_pdf', 'carousel_images')
            AND media_id IS NOT NULL
            AND planned_for IS NOT NULL
            AND post_kind IS NOT NULL
            AND planned_at IS NOT NULL
            AND length(btrim(campaign)) > 0
            AND variant IN ('A', 'B', 'C')
            AND length(btrim(callout)) > 0
            AND length(btrim(tool)) > 0
            AND length(btrim(use_case)) > 0
            AND platform IN ('facebook', 'instagram', 'linkedin', 'google_business')));
