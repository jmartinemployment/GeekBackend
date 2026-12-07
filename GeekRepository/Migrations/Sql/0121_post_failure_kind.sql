-- 0121: why a post failed, as data (geek_publishing.posts.failure_kind).
--
-- Posts go out at their time again (decided 7 Dec 2026; Geek-Social-v2 plans/redesign-demo-data.md, section 2). A failed post
-- kept only its words (error_message), so the planner could not tell a post that can simply be sent again from one whose
-- cause must be fixed first. failure_kind says which (GeekApplication's PostFailureKinds):
--   missed_time       GeekAPI reached the post more than PublishTimes.LateLimit late (it was not running at the time).
--   still_processing  The network had not finished preparing the media when it was sent.
--   rejected          The network refused the media, or the media it had prepared expired.
--   other             Anything else, including a send that may have reached the network.
-- missed_time and still_processing are try-again kinds: Send now takes such a post again, and scheduling its draft again
-- replaces it. The other two keep the rule that the failed post is deleted once its cause is fixed.
-- Null for every post that has not failed. A failure written before this column reads as null and counts as other.

ALTER TABLE geek_publishing.posts ADD COLUMN IF NOT EXISTS failure_kind text NULL;

ALTER TABLE geek_publishing.posts DROP CONSTRAINT IF EXISTS ck_posts_failure_kind;
ALTER TABLE geek_publishing.posts
    ADD CONSTRAINT ck_posts_failure_kind CHECK (failure_kind IS NULL OR failure_kind IN ('missed_time', 'still_processing', 'rejected', 'other'));
