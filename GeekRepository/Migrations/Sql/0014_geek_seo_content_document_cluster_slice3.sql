-- Slice 3: pillar link plan JSON on content documents.
-- Geek SEO is discontinued and nothing creates the geek_seo schema any more (see 0041). A database that ran this long ago is
-- unchanged (scripts run once, by name); on a fresh database (CI, a new environment) this does nothing instead of failing.

DO $seo$
BEGIN
    IF to_regclass('geek_seo.seo_content_documents') IS NULL THEN
        RETURN;
    END IF;

    ALTER TABLE geek_seo.seo_content_documents
        ADD COLUMN IF NOT EXISTS "LinkPlanJson" text;

    INSERT INTO geek_seo."__EFSeoMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES
        ('20260629194211_AddContentDocumentClusterSlice3', '10.0.9')
    ON CONFLICT ("MigrationId") DO NOTHING;
END $seo$;
