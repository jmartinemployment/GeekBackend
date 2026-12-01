-- GeekSocial: the address of the page a held post is written from.
--
-- A post written from one of the person's own pages may carry that page's address in its words. GeekAPI finds the address
-- when the post is scheduled and keeps it here, so the same words pass the same check when the time comes. Null for a post
-- written from no page and for every post held before this. Idempotent: the column is added only if absent.

ALTER TABLE geek_social.held_posts ADD COLUMN IF NOT EXISTS approved_link text NULL;
