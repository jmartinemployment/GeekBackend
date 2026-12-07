-- 0124: each kind of account's rules for what is posted to it (geek_publishing.account_rules).
--
-- Jeff, 7 Dec 2026: "different sizes and formats are required depending on Account"; "An Ad for Google Business is different than
-- the same Ad for Meta"; "you'll need those rules to create the correct sized Ads when its posted". Per kind of account: the Ad's
-- size, file format and which logo it carries (none for a kind that takes no Ad), and the logo's own size and format. Rows with no
-- workspace are the published defaults, filled once here; a workspace's own row, edited on the Accounts page, takes their place for
-- that workspace (Geek-Social-v2 plans/workflow-ready-to-test.md Step 2a, Phase E). Never in code.

CREATE TABLE IF NOT EXISTS geek_publishing.account_rules (
    workspace_id uuid         NULL,
    account_kind varchar(32)  NOT NULL,
    ad_width     integer      NULL,
    ad_height    integer      NULL,
    ad_format    varchar(8)   NULL,
    ad_logo      varchar(16)  NULL,
    logo_width   integer      NOT NULL,
    logo_height  integer      NOT NULL,
    logo_format  varchar(8)   NOT NULL,
    updated_at   timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT fk_account_rules_workspace
        FOREIGN KEY (workspace_id) REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE,
    CONSTRAINT ck_account_rules_kind CHECK (account_kind IN ('linkedin_organization', 'linkedin_member', 'facebook', 'instagram', 'youtube')),
    CONSTRAINT ck_account_rules_ad CHECK (
        (ad_width IS NULL AND ad_height IS NULL AND ad_format IS NULL AND ad_logo IS NULL)
        OR (ad_width BETWEEN 200 AND 4096 AND ad_height BETWEEN 200 AND 4096 AND ad_format IN ('jpeg', 'png') AND ad_logo IN ('white', 'black'))),
    CONSTRAINT ck_account_rules_logo CHECK (logo_width BETWEEN 32 AND 4096 AND logo_height BETWEEN 32 AND 4096 AND logo_format IN ('png', 'jpeg'))
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_account_rules_kind
    ON geek_publishing.account_rules (COALESCE(workspace_id, '00000000-0000-0000-0000-000000000000'::uuid), account_kind);

-- The published defaults (no workspace). Ads are drawn square, as today, with the white logo (Ads are navy); a workspace edits its own.
-- Logos at each network's profile picture size. YouTube takes no Ad (it takes Shorts).
INSERT INTO geek_publishing.account_rules (workspace_id, account_kind, ad_width, ad_height, ad_format, ad_logo, logo_width, logo_height, logo_format)
VALUES
    (NULL, 'linkedin_organization', 1080, 1080, 'jpeg', 'white', 300, 300, 'png'),
    (NULL, 'linkedin_member',       1080, 1080, 'jpeg', 'white', 400, 400, 'png'),
    (NULL, 'facebook',              1080, 1080, 'jpeg', 'white', 320, 320, 'png'),
    (NULL, 'instagram',             1080, 1080, 'jpeg', 'white', 320, 320, 'png'),
    (NULL, 'youtube',               NULL, NULL, NULL,   NULL,    800, 800, 'png')
ON CONFLICT DO NOTHING;
