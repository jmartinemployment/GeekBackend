-- 0109: a YouTube Short's three answers (Geek-Social-v2/plans/multi-agent-repurposing-and-uploader.md, Step 6: the YouTube form's
-- questions, privacy, made for kids and altered content). They are the person's own declarations, made when the Short is scheduled
-- and sent with it at its time; made-for-kids is a legal one. Nothing here defaults any of them.
-- This was written as 0106; 0106 to 0108 were taken by the catering scripts first.
--
--   * youtube_privacy: who can see the video (public, unlisted, private).
--   * youtube_made_for_kids: whether the video is made for kids (status.selfDeclaredMadeForKids).
--   * youtube_altered_content: whether it shows realistic altered or synthetic content (status.containsSyntheticMedia).
--   * A YouTube Short that is scheduled, being sent or published has all three. A draft has none: unscheduling and disconnecting the
--     account clear them, and a new schedule asks again. A failed Short keeps the answers it was sent with, or has none. No other post
--     has any.
--   * Every schedule so far was refused ("cannot publish yet") until GeekAPI had publishers, so no scheduled YouTube Short exists
--     without its answers when this runs; if one did, the constraint below refuses to be added and the script fails loudly.
--
-- Idempotent: each column is added IF NOT EXISTS, and each constraint only if absent.

ALTER TABLE geek_repurposing.held_posts ADD COLUMN IF NOT EXISTS youtube_privacy varchar(16) NULL;
ALTER TABLE geek_repurposing.held_posts ADD COLUMN IF NOT EXISTS youtube_made_for_kids boolean NULL;
ALTER TABLE geek_repurposing.held_posts ADD COLUMN IF NOT EXISTS youtube_altered_content boolean NULL;

DO $$
BEGIN
    -- Who can see the video is one of YouTube's three privacies (YouTubePrivacies holds the same list).
    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ck_held_posts_youtube_privacy') THEN
        ALTER TABLE geek_repurposing.held_posts
            ADD CONSTRAINT ck_held_posts_youtube_privacy CHECK (youtube_privacy IN ('public', 'unlisted', 'private'));
    END IF;

    -- A YouTube Short on its way to YouTube, or on it, has all three answers; a draft has none; a failed one all or none; any
    -- other post none.
    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ck_held_posts_youtube_settings') THEN
        ALTER TABLE geek_repurposing.held_posts
            ADD CONSTRAINT ck_held_posts_youtube_settings CHECK (
                CASE
                    WHEN post_type <> 'short_video' OR platform <> 'youtube' OR status = 'draft' THEN
                        youtube_privacy IS NULL AND youtube_made_for_kids IS NULL AND youtube_altered_content IS NULL
                    WHEN status IN ('scheduled', 'publishing', 'published') THEN
                        youtube_privacy IS NOT NULL AND youtube_made_for_kids IS NOT NULL AND youtube_altered_content IS NOT NULL
                    ELSE
                        (youtube_privacy IS NULL) = (youtube_made_for_kids IS NULL)
                        AND (youtube_made_for_kids IS NULL) = (youtube_altered_content IS NULL)
                END);
    END IF;
END
$$;
