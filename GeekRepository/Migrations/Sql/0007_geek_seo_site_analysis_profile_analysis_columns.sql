-- Idempotent: site analyzer progress columns (EF migrations 20260602193000 / 20260602194500
-- were hand-authored without Designer files, so MigrateAsync never applied them).
-- Geek SEO is discontinued and nothing creates the geek_seo schema any more (see 0041). A database that ran this long ago is
-- unchanged (scripts run once, by name); on a fresh database (CI, a new environment) this does nothing instead of failing.

DO $seo$
BEGIN
    IF to_regclass('geek_seo.site_analysis_profiles') IS NULL THEN
        RETURN;
    END IF;

    ALTER TABLE geek_seo.site_analysis_profiles
        ADD COLUMN IF NOT EXISTS "AnalysisStep" text,
        ADD COLUMN IF NOT EXISTS "AnalysisStepNumber" integer NOT NULL DEFAULT 0,
        ADD COLUMN IF NOT EXISTS "AnalysisTotalSteps" integer NOT NULL DEFAULT 0,
        ADD COLUMN IF NOT EXISTS "AnalysisProgressAt" timestamptz;

    INSERT INTO geek_seo."__EFSeoMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES
        ('20260602193000_AddSiteAnalysisProfileAnalysisStep', '10.0.7'),
        ('20260602194500_AddSiteAnalysisProfileProgressAt', '10.0.7')
    ON CONFLICT ("MigrationId") DO NOTHING;
END $seo$;
