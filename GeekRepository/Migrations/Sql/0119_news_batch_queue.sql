-- 0119: the news batch queue, schema news, in GeekRepository's own database.
--
-- Geek-News-Aggregator hands each topic's verified articles to GeekAPI as one batch. GeekAPI queues the batch
-- here and starts nothing. The crawl machine claims the next queued batch with an outbound request, and the claim
-- is the release: a batch is claimed once, by one caller. The crawler runs the batch and sends its results back
-- through the existing ingest route. Written and read through repo/news/batches*, which GeekAPI's api/news proxy
-- calls. The aggregator opens no database connection of its own (AGENTS.md, "Nothing reaches Postgres except
-- GeekRepository").
--
-- Raw SQL rather than an EF migration, as 0118 is. NewsDbContext maps every column named here by the snake_case of
-- its property, and has no EF migrations.
--
-- payload holds the batch as received: collectionRunId, topic and the articles array, each article with its url,
-- aggregatorArticleId and source. It is kept whole, so the crawler is given what the aggregator sent.
--
-- A claimed batch that is never finished stays claimed. Nothing re-queues it: the operator sees claimed_at with no
-- finished_at, and decides.

CREATE TABLE IF NOT EXISTS news.batches (
    id                  uuid PRIMARY KEY,
    collection_run_id   uuid NOT NULL,
    topic               text NOT NULL CHECK (topic <> ''),
    payload             jsonb NOT NULL,
    received_at         timestamptz NOT NULL,
    claimed_at          timestamptz NULL,
    claimed_by          text NULL CHECK (claimed_by <> ''),
    finished_at         timestamptz NULL,
    CONSTRAINT batches_unique_per_run_and_topic UNIQUE (collection_run_id, topic),
    CONSTRAINT batches_claimed_together CHECK ((claimed_at IS NULL) = (claimed_by IS NULL)),
    CONSTRAINT batches_finished_only_once_claimed CHECK (finished_at IS NULL OR claimed_at IS NOT NULL)
);

-- The claim's scan: the oldest batch that is neither claimed nor finished.
CREATE INDEX IF NOT EXISTS ix_batches_unclaimed
    ON news.batches (received_at, id)
    WHERE claimed_at IS NULL AND finished_at IS NULL;
