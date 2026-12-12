-- Slice 1: parent/child cluster columns on content documents.
-- Geek SEO is discontinued and nothing creates the geek_seo schema any more (see 0041). A database that ran this long ago is
-- unchanged (scripts run once, by name); on a fresh database (CI, a new environment) this does nothing instead of failing.

DO $seo$
BEGIN
    IF to_regclass('geek_seo.seo_content_documents') IS NULL THEN
        RETURN;
    END IF;

    ALTER TABLE geek_seo.seo_content_documents
        ADD COLUMN IF NOT EXISTS "ParentDocumentId" uuid;

    ALTER TABLE geek_seo.seo_content_documents
        ADD COLUMN IF NOT EXISTS "DocumentKind" character varying(32) NOT NULL DEFAULT 'standalone';

    CREATE INDEX IF NOT EXISTS "IX_seo_content_documents_ParentDocumentId"
        ON geek_seo.seo_content_documents ("ParentDocumentId");

    CREATE INDEX IF NOT EXISTS "IX_seo_content_documents_ProjectId_DocumentKind"
        ON geek_seo.seo_content_documents ("ProjectId", "DocumentKind");

        IF NOT EXISTS (
            SELECT 1 FROM pg_constraint
            WHERE conname = 'FK_seo_content_documents_seo_content_documents_ParentDocumentId'
        ) THEN
            ALTER TABLE geek_seo.seo_content_documents
                ADD CONSTRAINT "FK_seo_content_documents_seo_content_documents_ParentDocumentId"
                FOREIGN KEY ("ParentDocumentId")
                REFERENCES geek_seo.seo_content_documents ("Id")
                ON DELETE RESTRICT;
        END IF;

    INSERT INTO geek_seo."__EFSeoMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES
        ('20260629185456_AddContentDocumentClusterSlice1', '10.0.9')
    ON CONFLICT ("MigrationId") DO NOTHING;
END $seo$;
