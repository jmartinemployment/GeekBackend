-- 0205: Add Meta Threads account connections and publishing (authority_post, graphic, carousel_images, short_video).
-- Additive and idempotent.

ALTER TABLE geek_publishing.social_accounts DROP CONSTRAINT IF EXISTS ck_social_accounts_platform;
ALTER TABLE geek_publishing.social_accounts
    ADD CONSTRAINT ck_social_accounts_platform CHECK (
        platform IN ('youtube', 'facebook', 'instagram', 'threads', 'linkedin_organization', 'linkedin_member', 'google_business'));

ALTER TABLE geek_publishing.connect_choices DROP CONSTRAINT IF EXISTS ck_connect_choices_platform;
ALTER TABLE geek_publishing.connect_choices
    ADD CONSTRAINT ck_connect_choices_platform CHECK (
        platform IN ('youtube', 'facebook', 'instagram', 'threads', 'linkedin_organization', 'linkedin_member', 'google_business'));

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_platform;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_platform CHECK (
        platform IN ('linkedin', 'youtube', 'facebook', 'instagram', 'threads', 'meta_ads', 'google_ads', 'google_business'));

ALTER TABLE geek_publishing.posts DROP CONSTRAINT IF EXISTS ck_posts_platform;
ALTER TABLE geek_publishing.posts
    ADD CONSTRAINT ck_posts_platform CHECK (
        platform IN ('linkedin', 'youtube', 'facebook', 'instagram', 'threads', 'google_business'));

ALTER TABLE geek_publishing.posts DROP CONSTRAINT IF EXISTS ck_posts_platform_fits;
ALTER TABLE geek_publishing.posts
    ADD CONSTRAINT ck_posts_platform_fits CHECK (
        (post_type = 'carousel_pdf' AND platform = 'linkedin') OR
        (post_type = 'carousel_images' AND platform IN ('instagram', 'facebook', 'threads')) OR
        (post_type = 'authority_post' AND platform IN ('linkedin', 'facebook', 'threads')) OR
        (post_type = 'short_video' AND platform IN ('youtube', 'facebook', 'instagram', 'linkedin', 'threads')) OR
        (post_type = 'video_long_form' AND platform = 'youtube') OR
        (post_type = 'graphic' AND platform IN ('linkedin', 'facebook', 'instagram', 'threads', 'google_business')));

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_platform_fits;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_platform_fits CHECK (
        (post_type IN ('article', 'carousel_pdf') AND platform = 'linkedin') OR
        (post_type = 'carousel_images' AND platform IN ('instagram', 'facebook', 'threads')) OR
        (post_type = 'authority_post' AND platform IN ('linkedin', 'facebook', 'threads')) OR
        (post_type = 'short_script' AND platform = 'youtube') OR
        (post_type = 'short_video' AND platform IN ('youtube', 'facebook', 'instagram', 'linkedin', 'threads')) OR
        (post_type = 'video_long_form' AND platform = 'youtube') OR
        (post_type = 'graphic' AND platform IN ('linkedin', 'facebook', 'instagram', 'threads', 'meta_ads', 'google_ads', 'google_business')));
