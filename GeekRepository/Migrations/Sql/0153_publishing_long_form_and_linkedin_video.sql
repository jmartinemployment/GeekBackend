-- 0153: Publishing support for YouTube 16:9 long-form videos (video_long_form) and LinkedIn short videos (short_video),
-- plus draft tracking columns source_video_project_id and awaiting_youtube_url (Track P1.2).
--
-- Additive and idempotent. Keeps google_business strictly restricted to graphic.
-- Every ALTER TABLE ... ADD COLUMN IF NOT EXISTS stays on one line for StoreSchemaParityTests.

-- ----- Posts: widen post_type, platform_fits, and youtube_settings checks -----

ALTER TABLE geek_publishing.posts DROP CONSTRAINT IF EXISTS ck_posts_post_type;
ALTER TABLE geek_publishing.posts
    ADD CONSTRAINT ck_posts_post_type CHECK (
        post_type IN ('authority_post', 'carousel_pdf', 'carousel_images', 'short_video', 'video_long_form', 'graphic'));

ALTER TABLE geek_publishing.posts DROP CONSTRAINT IF EXISTS ck_posts_platform_fits;
ALTER TABLE geek_publishing.posts
    ADD CONSTRAINT ck_posts_platform_fits CHECK (
        (post_type = 'carousel_pdf' AND platform = 'linkedin') OR
        (post_type = 'carousel_images' AND platform = 'instagram') OR
        (post_type = 'authority_post' AND platform IN ('linkedin', 'facebook')) OR
        (post_type = 'short_video' AND platform IN ('youtube', 'facebook', 'instagram', 'linkedin')) OR
        (post_type = 'video_long_form' AND platform = 'youtube') OR
        (post_type = 'graphic' AND platform IN ('linkedin', 'facebook', 'instagram', 'google_business')));

ALTER TABLE geek_publishing.posts DROP CONSTRAINT IF EXISTS ck_posts_youtube_settings;
ALTER TABLE geek_publishing.posts
    ADD CONSTRAINT ck_posts_youtube_settings CHECK (
        CASE
            WHEN post_type NOT IN ('short_video', 'video_long_form') OR platform <> 'youtube' THEN
                youtube_privacy IS NULL AND youtube_made_for_kids IS NULL AND youtube_altered_content IS NULL
            WHEN status IN ('scheduled', 'publishing', 'published') THEN
                youtube_privacy IS NOT NULL AND youtube_made_for_kids IS NOT NULL AND youtube_altered_content IS NOT NULL
            ELSE
                (youtube_privacy IS NULL) = (youtube_made_for_kids IS NULL)
                AND (youtube_made_for_kids IS NULL) = (youtube_altered_content IS NULL)
        END);

ALTER TABLE geek_publishing.posts DROP CONSTRAINT IF EXISTS ck_posts_video_long_form_media;
ALTER TABLE geek_publishing.posts
    ADD CONSTRAINT ck_posts_video_long_form_media CHECK (post_type <> 'video_long_form' OR media_id IS NOT NULL);

-- ----- Drafts: video project lineage, awaiting_youtube_url gate, and widened platform/type checks -----

ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS source_video_project_id uuid NULL;
ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS awaiting_youtube_url boolean NOT NULL DEFAULT false;

CREATE INDEX IF NOT EXISTS ix_agent_run_drafts_source_video_project
    ON content_creator.agent_run_drafts (workspace_id, source_video_project_id)
    WHERE source_video_project_id IS NOT NULL;

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_post_type;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_post_type CHECK (
        post_type IN ('article', 'authority_post', 'carousel_pdf', 'carousel_images', 'short_video', 'video_long_form', 'short_script', 'graphic'));

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_platform_fits;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_platform_fits CHECK (
        (post_type IN ('article', 'carousel_pdf') AND platform = 'linkedin') OR
        (post_type = 'carousel_images' AND platform = 'instagram') OR
        (post_type = 'authority_post' AND platform IN ('linkedin', 'facebook')) OR
        (post_type = 'short_script' AND platform = 'youtube') OR
        (post_type = 'short_video' AND platform IN ('youtube', 'facebook', 'instagram', 'linkedin')) OR
        (post_type = 'video_long_form' AND platform = 'youtube') OR
        (post_type = 'graphic' AND platform IN ('linkedin', 'facebook', 'instagram', 'meta_ads', 'google_ads', 'google_business')));
