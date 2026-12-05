-- 0116: short form with counts, and Where it goes (Geek-Social-v2/plans/screens.md, Stage 2 item 7).
--
-- content_creator.agent_runs.pieces is what a run was asked to make (each short kind with its count) and where it goes (the places),
-- with the page its short pieces link to and the CTA its ads point to. GeekAPI writes it at the start and alone reads inside it; here it
-- is held to be a JSON object. Null is a run made before this script, which makes what its source fixed.
--
-- A draft may now be a graphic, a drawn file with its caption, and a text post may be written for Facebook as well as LinkedIn. A
-- graphic is written for LinkedIn, Facebook, Instagram, Meta ads and Google ads; on the two ad places it is the ad, copied out by hand, so
-- a draft's places take meta_ads and google_ads and a post's do not. Tags are LinkedIn's alone. A graphic names its file, as a Short
-- does. Each draft and each post carries the one link code set on it (link_url), kept apart from its words: an absolute http or https
-- address.
--
-- content_creator.project_marks keeps the wordmark a project's graphics carry when its site has no logo of its own in GeekAPI: made once
-- by the Image Generator from the prompt kept with it, and reused. A project is one person's, so its mark is kept under that person's
-- workspace and goes with it. The project itself is Content Creator's (content_creator.gcc_projects, made by its own migrations), and,
-- as a run's rag_project_id does, its id is held without a foreign key to that table.
--
-- Each changed check is dropped and added again, as 0115 does; the runner applies this script once, in one transaction, so each drop and
-- its add land together. Every row already stored meets every check as it now reads: no draft or post is a graphic or has a link yet,
-- and every text post so far is LinkedIn's.

ALTER TABLE content_creator.agent_runs ADD COLUMN IF NOT EXISTS pieces jsonb NULL;

ALTER TABLE content_creator.agent_runs DROP CONSTRAINT IF EXISTS ck_agent_runs_pieces;
ALTER TABLE content_creator.agent_runs
    ADD CONSTRAINT ck_agent_runs_pieces CHECK (pieces IS NULL OR jsonb_typeof(pieces) = 'object');

-- ----- Drafts -----

ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS link_url varchar(2048) NULL;

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_platform;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_platform CHECK (platform IN ('linkedin', 'youtube', 'facebook', 'instagram', 'meta_ads', 'google_ads'));

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_post_type;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_post_type CHECK (post_type IN (
        'article', 'authority_post', 'carousel_pdf', 'short_video', 'short_script', 'graphic'));

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_platform_fits;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_platform_fits CHECK (
        (post_type IN ('article', 'carousel_pdf') AND platform = 'linkedin') OR
        (post_type = 'authority_post' AND platform IN ('linkedin', 'facebook')) OR
        (post_type = 'short_script' AND platform = 'youtube') OR
        (post_type = 'short_video' AND platform IN ('youtube', 'facebook', 'instagram')) OR
        (post_type = 'graphic' AND platform IN ('linkedin', 'facebook', 'instagram', 'meta_ads', 'google_ads')));

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_hashtags;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_hashtags CHECK (
        hashtags IS NULL OR (post_type = 'authority_post' AND platform = 'linkedin' AND jsonb_typeof(hashtags) = 'array'));

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_graphic_media;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_graphic_media CHECK (post_type <> 'graphic' OR media_id IS NOT NULL);

ALTER TABLE content_creator.agent_run_drafts DROP CONSTRAINT IF EXISTS ck_agent_run_drafts_link_url;
ALTER TABLE content_creator.agent_run_drafts
    ADD CONSTRAINT ck_agent_run_drafts_link_url CHECK (link_url IS NULL OR link_url ~ '^https?://[^[:space:][:cntrl:]]+$');

-- ----- Posts -----

ALTER TABLE geek_publishing.posts ADD COLUMN IF NOT EXISTS link_url varchar(2048) NULL;

ALTER TABLE geek_publishing.posts DROP CONSTRAINT IF EXISTS ck_posts_post_type;
ALTER TABLE geek_publishing.posts
    ADD CONSTRAINT ck_posts_post_type CHECK (post_type IN ('authority_post', 'carousel_pdf', 'short_video', 'graphic'));

ALTER TABLE geek_publishing.posts DROP CONSTRAINT IF EXISTS ck_posts_platform_fits;
ALTER TABLE geek_publishing.posts
    ADD CONSTRAINT ck_posts_platform_fits CHECK (
        (post_type = 'carousel_pdf' AND platform = 'linkedin') OR
        (post_type = 'authority_post' AND platform IN ('linkedin', 'facebook')) OR
        (post_type = 'short_video' AND platform IN ('youtube', 'facebook', 'instagram')) OR
        (post_type = 'graphic' AND platform IN ('linkedin', 'facebook', 'instagram')));

ALTER TABLE geek_publishing.posts DROP CONSTRAINT IF EXISTS ck_posts_hashtags;
ALTER TABLE geek_publishing.posts
    ADD CONSTRAINT ck_posts_hashtags CHECK (
        hashtags IS NULL OR (post_type = 'authority_post' AND platform = 'linkedin' AND jsonb_typeof(hashtags) = 'array'));

ALTER TABLE geek_publishing.posts DROP CONSTRAINT IF EXISTS ck_posts_graphic_media;
ALTER TABLE geek_publishing.posts
    ADD CONSTRAINT ck_posts_graphic_media CHECK (post_type <> 'graphic' OR media_id IS NOT NULL);

ALTER TABLE geek_publishing.posts DROP CONSTRAINT IF EXISTS ck_posts_link_url;
ALTER TABLE geek_publishing.posts
    ADD CONSTRAINT ck_posts_link_url CHECK (link_url IS NULL OR link_url ~ '^https?://[^[:space:][:cntrl:]]+$');

-- ----- A project's mark -----

CREATE TABLE IF NOT EXISTS content_creator.project_marks (
    project_id   uuid         PRIMARY KEY,
    workspace_id uuid         NOT NULL,
    image        bytea        NOT NULL,
    content_type varchar(127) NOT NULL,
    prompt       text         NOT NULL,
    made_at      timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT fk_project_marks_workspace
        FOREIGN KEY (workspace_id) REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE,
    CONSTRAINT ck_project_marks_image CHECK (octet_length(image) BETWEEN 1 AND 4194304),
    CONSTRAINT ck_project_marks_content_type CHECK (content_type IN ('image/webp', 'image/png', 'image/jpeg')),
    CONSTRAINT ck_project_marks_prompt CHECK (length(btrim(prompt)) BETWEEN 1 AND 4000)
);
