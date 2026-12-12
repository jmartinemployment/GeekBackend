
-- Geek SEO is discontinued and nothing creates the geek_seo schema any more (see 0041). A database that ran this long ago is
-- unchanged (scripts run once, by name); on a fresh database (CI, a new environment) this does nothing instead of failing.

DO $seo$
BEGIN
    IF to_regclass('geek_seo.site_analysis_profiles') IS NULL THEN
        RETURN;
    END IF;

    ALTER TABLE geek_seo.site_analysis_profiles
        ADD COLUMN IF NOT EXISTS "FusionSnapshot" jsonb NULL;

    INSERT INTO geek_seo."__EFSeoMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20260606200000_AddSiteAnalysisProfileFusionSnapshot', '10.0.7')
    ON CONFLICT ("MigrationId") DO NOTHING;
END $seo$;
