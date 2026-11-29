-- GeekSocial: a video post.
--
-- A LinkedIn Page publishes a post carrying one video (Videos API upload, then POST /rest/posts with content.media), so a
-- stored post and a held post's target may be of kind 'video', and a held post keeps the public address its video is
-- fetched from at its time. Idempotent: each rule is dropped and added again, and the column is added only if absent.

ALTER TABLE geek_social.social_posts DROP CONSTRAINT IF EXISTS ck_social_posts_kind;
ALTER TABLE geek_social.social_posts
    ADD CONSTRAINT ck_social_posts_kind CHECK (kind IN ('link', 'image', 'text', 'video'));

ALTER TABLE geek_social.held_post_targets DROP CONSTRAINT IF EXISTS ck_held_post_targets_kind;
ALTER TABLE geek_social.held_post_targets
    ADD CONSTRAINT ck_held_post_targets_kind CHECK (kind IN ('link', 'image', 'text', 'video'));

ALTER TABLE geek_social.held_posts ADD COLUMN IF NOT EXISTS video_url text NULL;
