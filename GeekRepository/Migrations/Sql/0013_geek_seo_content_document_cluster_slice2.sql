-- Slice 2: publish slug + spoke provenance on content documents.
-- Geek SEO is discontinued and nothing creates the geek_seo schema any more (see 0041). A database that ran this long ago is
-- unchanged (scripts run once, by name); on a fresh database (CI, a new environment) this does nothing instead of failing.

DO $seo$
BEGIN
    IF to_regclass('geek_seo.seo_content_documents') IS NULL THEN
        RETURN;
    END IF;

    ALTER TABLE geek_seo.seo_content_documents
        ADD COLUMN IF NOT EXISTS "PublishSlug" character varying(200);

    ALTER TABLE geek_seo.seo_content_documents
        ADD COLUMN IF NOT EXISTS "SpokeSourceType" character varying(32);

    ALTER TABLE geek_seo.seo_content_documents
        ADD COLUMN IF NOT EXISTS "SpokeSourcePhrase" text;

    CREATE UNIQUE INDEX IF NOT EXISTS "IX_seo_content_documents_ProjectId_PublishSlug"
        ON geek_seo.seo_content_documents ("ProjectId", "PublishSlug")
        WHERE "PublishSlug" IS NOT NULL;

    INSERT INTO geek_seo."__EFSeoMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES
        ('20260629190134_AddContentDocumentClusterSlice2', '10.0.9')
    ON CONFLICT ("MigrationId") DO NOTHING;
END $seo$;
