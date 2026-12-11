-- 0139: Publishing polish (first-comment chaining, deterministic UTMs, pre-publish content hash,
-- media preflight report, Instagram multi-image carousels) and shared YouTube daily quota ledger.
--
-- Additive and idempotent. Every added column is nullable; every widened CHECK admits every row
-- admitted previously.

-- ----- Posts: first comment, UTMs, pre-publish hash, preflight report -----

ALTER TABLE geek_publishing.posts ADD COLUMN IF NOT EXISTS first_comment_text text NULL;
ALTER TABLE geek_publishing.posts ADD COLUMN IF NOT EXISTS first_comment_platform_id varchar(255) NULL;
ALTER TABLE geek_publishing.posts ADD COLUMN IF NOT EXISTS first_comment_status varchar(24) NULL;
ALTER TABLE geek_publishing.posts ADD COLUMN IF NOT EXISTS utm_params_json jsonb NULL;
ALTER TABLE geek_publishing.posts ADD COLUMN IF NOT EXISTS validation_content_hash varchar(128) NULL;
ALTER TABLE geek_publishing.posts ADD COLUMN IF NOT EXISTS media_preflight_json jsonb NULL;

ALTER TABLE geek_publishing.posts DROP CONSTRAINT IF EXISTS ck_posts_first_comment_status;
ALTER TABLE geek_publishing.posts
    ADD CONSTRAINT ck_posts_first_comment_status CHECK (
        first_comment_status IS NULL OR first_comment_status IN ('pending', 'published', 'failed'));

ALTER TABLE geek_publishing.posts DROP CONSTRAINT IF EXISTS ck_posts_utm_params_json;
ALTER TABLE geek_publishing.posts
    ADD CONSTRAINT ck_posts_utm_params_json CHECK (
        utm_params_json IS NULL OR jsonb_typeof(utm_params_json) = 'object');

ALTER TABLE geek_publishing.posts DROP CONSTRAINT IF EXISTS ck_posts_media_preflight_json;
ALTER TABLE geek_publishing.posts
    ADD CONSTRAINT ck_posts_media_preflight_json CHECK (
        media_preflight_json IS NULL OR jsonb_typeof(media_preflight_json) = 'object');

-- ----- Widen post_type, platform fits, and carousel_slides checks for Instagram carousel_images -----

ALTER TABLE geek_publishing.posts DROP CONSTRAINT IF EXISTS ck_posts_post_type;
ALTER TABLE geek_publishing.posts
    ADD CONSTRAINT ck_posts_post_type CHECK (
        post_type IN ('authority_post', 'carousel_pdf', 'carousel_images', 'short_video', 'graphic'));

ALTER TABLE geek_publishing.posts DROP CONSTRAINT IF EXISTS ck_posts_platform_fits;
ALTER TABLE geek_publishing.posts
    ADD CONSTRAINT ck_posts_platform_fits CHECK (
        (post_type = 'carousel_pdf' AND platform = 'linkedin') OR
        (post_type = 'carousel_images' AND platform = 'instagram') OR
        (post_type = 'authority_post' AND platform IN ('linkedin', 'facebook')) OR
        (post_type = 'short_video' AND platform IN ('youtube', 'facebook', 'instagram')) OR
        (post_type = 'graphic' AND platform IN ('linkedin', 'facebook', 'instagram')));

ALTER TABLE geek_publishing.posts DROP CONSTRAINT IF EXISTS ck_posts_carousel;
ALTER TABLE geek_publishing.posts
    ADD CONSTRAINT ck_posts_carousel CHECK (
        (post_type IN ('carousel_pdf', 'carousel_images')) = (carousel_slides IS NOT NULL)
        AND (carousel_slides IS NULL OR jsonb_typeof(carousel_slides) = 'array'));

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_post_type;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_post_type CHECK (
        post_type IN ('article', 'authority_post', 'carousel_pdf', 'carousel_images', 'short_video', 'short_script', 'graphic'));

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_platform_fits;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_platform_fits CHECK (
        (post_type IN ('article', 'carousel_pdf') AND platform = 'linkedin') OR
        (post_type = 'carousel_images' AND platform = 'instagram') OR
        (post_type = 'authority_post' AND platform IN ('linkedin', 'facebook')) OR
        (post_type = 'short_script' AND platform = 'youtube') OR
        (post_type = 'short_video' AND platform IN ('youtube', 'facebook', 'instagram')) OR
        (post_type = 'graphic' AND platform IN ('linkedin', 'facebook', 'instagram', 'meta_ads', 'google_ads', 'google_business')));

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_carousel;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_carousel CHECK (
        (post_type IN ('carousel_pdf', 'carousel_images')) = (carousel_slides IS NOT NULL)
        AND (carousel_slides IS NULL OR jsonb_typeof(carousel_slides) = 'array'));

-- ----- Shared YouTube daily quota ledger (Pacific Time day boundary) -----

CREATE TABLE IF NOT EXISTS geek_publishing.youtube_quota_ledger (
    quota_day    date        NOT NULL,
    workspace_id uuid        NOT NULL,
    uploads_used integer     NOT NULL DEFAULT 0,
    units_used   integer     NOT NULL DEFAULT 0,
    updated_at   timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (quota_day, workspace_id),
    CONSTRAINT fk_youtube_quota_ledger_workspace
        FOREIGN KEY (workspace_id) REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE,
    CONSTRAINT ck_youtube_quota_ledger_uploads_used CHECK (uploads_used >= 0),
    CONSTRAINT ck_youtube_quota_ledger_units_used CHECK (units_used >= 0)
);

CREATE INDEX IF NOT EXISTS ix_youtube_quota_ledger_day
    ON geek_publishing.youtube_quota_ledger (quota_day);
