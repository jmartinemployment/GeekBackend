-- 0123: the workspace's logos (geek_workspaces.workspace_logos).
--
-- Jeff, 7 Dec 2026: the logo is a file he supplies, kept in his Media Library's Logos folder, in white and black ("white, black, i
-- prefer the svg's"). The file itself stays in the library and on the media server; this table keeps only which stored file is the
-- white logo and which the black, so Ads carry the one for their background (Geek-Social-v2 plans/workflow-ready-to-test.md, Step
-- 2a, Phase D). A chosen logo counts as in use, so the staged-file clean-up never removes it. Choosing again replaces the colour's.

CREATE TABLE IF NOT EXISTS geek_workspaces.workspace_logos (
    workspace_id uuid         NOT NULL,
    colour       varchar(16)  NOT NULL,
    media_id     uuid         NOT NULL,
    file_name    varchar(255) NOT NULL,
    content_type varchar(127) NOT NULL,
    chosen_at    timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT pk_workspace_logos PRIMARY KEY (workspace_id, colour),
    CONSTRAINT fk_workspace_logos_workspace
        FOREIGN KEY (workspace_id) REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE,
    CONSTRAINT ck_workspace_logos_colour CHECK (colour IN ('white', 'black')),
    CONSTRAINT ck_workspace_logos_content_type CHECK (content_type IN ('image/svg+xml', 'image/png', 'image/jpeg', 'image/webp', 'image/avif')),
    CONSTRAINT ck_workspace_logos_file_name CHECK (length(btrim(file_name)) BETWEEN 1 AND 255)
);

CREATE INDEX IF NOT EXISTS ix_workspace_logos_media ON geek_workspaces.workspace_logos (workspace_id, media_id);
