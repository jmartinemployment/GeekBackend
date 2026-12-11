-- Enable direct scheduling and publishing of Google Business Profile local posts (graphic)
-- on geek_publishing.posts now that Google Business Profile API access is approved.
-- Additive and idempotent.

ALTER TABLE geek_publishing.posts DROP CONSTRAINT IF EXISTS ck_posts_platform;
ALTER TABLE geek_publishing.posts
    ADD CONSTRAINT ck_posts_platform CHECK (
        platform IN ('linkedin', 'youtube', 'facebook', 'instagram', 'google_business'));

ALTER TABLE geek_publishing.posts DROP CONSTRAINT IF EXISTS ck_posts_platform_fits;
ALTER TABLE geek_publishing.posts
    ADD CONSTRAINT ck_posts_platform_fits CHECK (
        (post_type = 'carousel_pdf' AND platform = 'linkedin') OR
        (post_type = 'carousel_images' AND platform = 'instagram') OR
        (post_type = 'authority_post' AND platform IN ('linkedin', 'facebook')) OR
        (post_type = 'short_video' AND platform IN ('youtube', 'facebook', 'instagram')) OR
        (post_type = 'graphic' AND platform IN ('linkedin', 'facebook', 'instagram', 'google_business')));
