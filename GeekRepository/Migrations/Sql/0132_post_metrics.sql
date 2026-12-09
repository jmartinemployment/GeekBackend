-- 0132: engagement read back from a published post (Jeff, 9 Dec 2026, the test campaign): the newest counts GeekAPI read for each post
-- published to a Facebook Page or Instagram, so results can be compared callout by callout through the post's draft (campaign,
-- variant, callout). A count the post's connection may not read is null, never 0. One row per post, written again at each read.
-- Additive only: one new table; no existing row changes.
CREATE TABLE IF NOT EXISTS geek_publishing.post_metrics (
    post_id          uuid         PRIMARY KEY,
    workspace_id     uuid         NOT NULL,
    platform         varchar(32)  NOT NULL,
    platform_post_id varchar(255) NOT NULL,
    likes            integer      NULL,
    comments         integer      NULL,
    shares           integer      NULL,
    reach            integer      NULL,
    impressions      integer      NULL,
    note             text         NULL,
    fetched_at       timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT fk_post_metrics_post FOREIGN KEY (post_id) REFERENCES geek_publishing.posts (id) ON DELETE CASCADE,
    CONSTRAINT ck_post_metrics_counts CHECK (
        (likes IS NULL OR likes >= 0) AND (comments IS NULL OR comments >= 0) AND (shares IS NULL OR shares >= 0)
        AND (reach IS NULL OR reach >= 0) AND (impressions IS NULL OR impressions >= 0))
);

CREATE INDEX IF NOT EXISTS ix_post_metrics_workspace ON geek_publishing.post_metrics (workspace_id, fetched_at DESC);
