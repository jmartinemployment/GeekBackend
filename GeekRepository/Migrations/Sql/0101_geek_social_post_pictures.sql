-- GeekSocial: the web address of a published post's picture.
--
-- A stored post keeps the public address its picture was published from, so the Planner can show it. Only the address is
-- kept, never the picture. Null for a post with no picture and for every post stored before this. Idempotent: the column
-- is added only if absent.

ALTER TABLE geek_social.social_posts ADD COLUMN IF NOT EXISTS image_url text NULL;
