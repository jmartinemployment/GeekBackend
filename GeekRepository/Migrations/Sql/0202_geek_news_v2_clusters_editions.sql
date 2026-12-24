-- 0202: Geek-News-v2 persistence tables in schema news (clusters, cluster scores, editions).
--
-- Geek-News-v2 persists clusters, editorial scores, and daily newspaper editions through GeekAPI's
-- api/news/* proxy -> GeekRepository's repo/news/* endpoints. Zero direct database connections from Python.

CREATE TABLE IF NOT EXISTS news.news_clusters (
    id                   text PRIMARY KEY,
    run_id               text NULL,
    topic                text NOT NULL CHECK (topic <> ''),
    representative_title text NOT NULL,
    source_urls          text[] NOT NULL,
    items                jsonb NOT NULL,
    created_at           timestamptz NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_news_clusters_run_id
    ON news.news_clusters (run_id);
CREATE INDEX IF NOT EXISTS ix_news_clusters_created_at
    ON news.news_clusters (created_at DESC);

CREATE TABLE IF NOT EXISTS news.news_cluster_scores (
    id                  uuid PRIMARY KEY,
    cluster_id          text NOT NULL CHECK (cluster_id <> ''),
    run_id              text NULL,
    score               double precision NOT NULL,
    rationale           text NOT NULL,
    is_duplicate        boolean NOT NULL,
    is_rehash           boolean NOT NULL,
    has_material_update boolean NOT NULL,
    business_relevance  double precision NOT NULL,
    buildability        double precision NOT NULL,
    created_at          timestamptz NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_news_cluster_scores_cluster_id
    ON news.news_cluster_scores (cluster_id);
CREATE INDEX IF NOT EXISTS ix_news_cluster_scores_run_id
    ON news.news_cluster_scores (run_id);

CREATE TABLE IF NOT EXISTS news.news_editions (
    id           uuid PRIMARY KEY,
    edition_date text NOT NULL UNIQUE CHECK (edition_date <> ''),
    run_id       text NULL,
    lead_article jsonb NOT NULL,
    other_news   jsonb NOT NULL,
    generated_at timestamptz NOT NULL,
    created_at   timestamptz NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_news_editions_generated_at
    ON news.news_editions (generated_at DESC);

CREATE TABLE IF NOT EXISTS news.news_v2_items (
    id           text PRIMARY KEY,
    source_name  text NOT NULL,
    source_kind  text NOT NULL,
    title        text NOT NULL,
    url          text NOT NULL,
    url_hash     text NOT NULL,
    published_at timestamptz NULL,
    summary      text NOT NULL DEFAULT '',
    content      text NOT NULL DEFAULT '',
    metadata     jsonb NOT NULL DEFAULT '{}'::jsonb,
    run_id       text NULL,
    created_at   timestamptz NOT NULL DEFAULT now()
);

CREATE UNIQUE INDEX IF NOT EXISTS ix_news_v2_items_url_hash
    ON news.news_v2_items (url_hash);
CREATE INDEX IF NOT EXISTS ix_news_v2_items_created_at
    ON news.news_v2_items (created_at DESC);

CREATE TABLE IF NOT EXISTS news.news_v2_run_feeds (
    id          uuid PRIMARY KEY,
    run_id      uuid NOT NULL,
    source_name text NOT NULL,
    status      text NOT NULL,
    items_count int NOT NULL,
    error       text NULL,
    created_at  timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS ix_news_v2_run_feeds_run_id
    ON news.news_v2_run_feeds (run_id);

ALTER TABLE news.collection_runs
    DROP CONSTRAINT IF EXISTS collection_runs_status_check;

ALTER TABLE news.collection_runs
    ADD CONSTRAINT collection_runs_status_check
    CHECK (status IN ('running', 'completed', 'failed', 'skipped_no_qualifying_items'));
