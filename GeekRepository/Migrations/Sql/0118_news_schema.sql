-- 0118: the news aggregator's store, schema news, in GeekRepository's own database.
--
-- Geek-News-Aggregator finds articles by topic, proves each is a real NewsArticle, and hands
-- the verified ones to downstream consumers. Its discovery and delivery state lives here. It is
-- written and read through repo/news/*, which GeekAPI's api/news proxy calls. The aggregator
-- opens no database connection of its own (AGENTS.md, "Nothing reaches Postgres except
-- GeekRepository").
--
-- Raw SQL rather than an EF migration, matching geek_gtm, geek_visitors and geek_catering:
-- SqlMigrationRunner applies this file once and records it in schema_migrations. There is no
-- news.schema_migrations; the runner's own table is the record. NewsDbContext maps every column
-- named here by the snake_case of its property, and has no EF migrations.
--
-- The tables are the aggregator's first-build DDL, moved here unchanged. Nothing is inserted:
-- every row is written by the collector at run time.
--
-- discovered_articles holds no consumer's ids. A consumer's own record of an article is kept in
-- article_deliveries, one row per article per consumer.

CREATE SCHEMA IF NOT EXISTS news;

-- A feed the collector reads. The topic scopes feeds, articles and deliveries by vertical.
CREATE TABLE IF NOT EXISTS news.feeds (
    id                  uuid PRIMARY KEY,
    name                text NOT NULL CHECK (name <> ''),
    topic               text NOT NULL CHECK (topic <> ''),
    url                 text NOT NULL UNIQUE,
    kind                text NOT NULL CHECK (kind IN ('rss', 'atom', 'search')),
    allow_article_type  boolean NOT NULL,
    enabled             boolean NOT NULL,
    created_at          timestamptz NOT NULL,
    CONSTRAINT feeds_search_never_allows_article_type CHECK (NOT (allow_article_type AND kind = 'search'))
);

-- One collect run. finished_at is null while it runs; error is set only when it failed.
CREATE TABLE IF NOT EXISTS news.collection_runs (
    id                  uuid PRIMARY KEY,
    started_at          timestamptz NOT NULL,
    finished_at         timestamptz NULL,
    status              text NOT NULL CHECK (status IN ('running', 'completed', 'failed')),
    error               text NULL,
    feeds_read          integer NOT NULL,
    feeds_skipped       integer NOT NULL,
    items_seen          integer NOT NULL,
    items_new           integer NOT NULL,
    verified            integer NOT NULL,
    skipped             integer NOT NULL,
    handed_off          integer NOT NULL,
    handoff_refused     integer NOT NULL,
    CONSTRAINT collection_runs_error_only_when_failed CHECK ((status = 'failed') = (error IS NOT NULL)),
    CONSTRAINT collection_runs_finished_unless_running CHECK ((status = 'running') = (finished_at IS NULL))
);

-- One row per feed per run, so a feed that failed is on record.
CREATE TABLE IF NOT EXISTS news.collection_run_feeds (
    run_id              uuid NOT NULL REFERENCES news.collection_runs (id),
    feed_id             uuid NOT NULL REFERENCES news.feeds (id),
    status              text NOT NULL CHECK (status IN ('read', 'skipped')),
    skip_reason         text NULL,
    skip_detail         text NULL,
    http_status         integer NULL,
    items               integer NOT NULL,
    items_without_link  integer NOT NULL,
    PRIMARY KEY (run_id, feed_id),
    CONSTRAINT collection_run_feeds_reason_when_skipped CHECK ((status = 'skipped') = (skip_reason IS NOT NULL))
);

-- One article, by the normalised URL it was first seen at. url_hash is the dedup key: a URL is
-- fetched once, ever. resolved_url_hash is unique too, so two links that resolve to one article
-- claim it once; the second ends as a duplicate.
CREATE TABLE IF NOT EXISTS news.discovered_articles (
    id                  uuid PRIMARY KEY,
    url_hash            bytea NOT NULL UNIQUE,
    topic               text NOT NULL CHECK (topic <> ''),
    feed_item_url       text NOT NULL,
    resolved_url        text NULL,
    resolved_url_hash   bytea NULL UNIQUE,
    feed_id             uuid NOT NULL REFERENCES news.feeds (id),
    run_id              uuid NOT NULL REFERENCES news.collection_runs (id),
    discovered_at       timestamptz NOT NULL,
    status              text NOT NULL CHECK (status IN ('discovered', 'verified', 'skipped')),
    skip_reason         text NULL,
    skip_detail         text NULL,
    http_status         integer NULL,
    schema_type         text NULL,
    headline            text NULL,
    publisher_name      text NULL,
    publisher_url       text NULL,
    date_published      timestamptz NULL,
    author_names        text[] NULL,
    json_ld             jsonb NULL,
    CONSTRAINT discovered_articles_reason_when_skipped CHECK ((status = 'skipped') = (skip_reason IS NOT NULL)),
    CONSTRAINT discovered_articles_verified_is_complete CHECK (
        status <> 'verified'
        OR (resolved_url IS NOT NULL
            AND resolved_url_hash IS NOT NULL
            AND schema_type IS NOT NULL
            AND headline IS NOT NULL
            AND publisher_name IS NOT NULL
            AND date_published IS NOT NULL
            AND author_names IS NOT NULL
            AND json_ld IS NOT NULL))
);

CREATE INDEX IF NOT EXISTS ix_discovered_articles_topic
    ON news.discovered_articles (topic);
CREATE INDEX IF NOT EXISTS ix_discovered_articles_status
    ON news.discovered_articles (status);
CREATE INDEX IF NOT EXISTS ix_discovered_articles_run_id
    ON news.discovered_articles (run_id);
CREATE INDEX IF NOT EXISTS ix_discovered_articles_date_published
    ON news.discovered_articles (date_published DESC);

-- One row per article per consumer, so each consumer is served independently.
CREATE TABLE IF NOT EXISTS news.article_deliveries (
    article_id          uuid NOT NULL REFERENCES news.discovered_articles (id),
    consumer            text NOT NULL CHECK (consumer <> ''),
    status              text NOT NULL CHECK (status IN ('handed_off', 'refused')),
    external_run_id     text NULL,
    delivered_at        timestamptz NOT NULL,
    error               text NULL,
    PRIMARY KEY (article_id, consumer),
    CONSTRAINT article_deliveries_error_when_refused CHECK ((status = 'refused') = (error IS NOT NULL))
);
