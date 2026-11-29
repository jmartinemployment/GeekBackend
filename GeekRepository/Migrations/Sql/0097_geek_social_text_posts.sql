-- GeekSocial: a text post.
--
-- A Facebook Page publishes a post that is only text (POST /{page}/feed with a message), so a stored post
-- may now be of kind 'text' as well as 'link' and 'image'. Idempotent: the rule is dropped and added again.

ALTER TABLE geek_social.social_posts DROP CONSTRAINT IF EXISTS ck_social_posts_kind;
ALTER TABLE geek_social.social_posts
    ADD CONSTRAINT ck_social_posts_kind CHECK (kind IN ('link', 'image', 'text'));
