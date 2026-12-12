-- 0172: revision author and field changes (blueprint Sprint 3.1).
--
-- A revision keeps who saved it (their GeekOAuth subject and display name; null for a guest or the system) and the list of fields it
-- changed with the old and new values. The override reason a staff order kept with revision 1 (0171) moves into that list.

ALTER TABLE geek_catering.fulfillment_revisions ADD COLUMN IF NOT EXISTS author_id text NULL;
ALTER TABLE geek_catering.fulfillment_revisions ADD COLUMN IF NOT EXISTS author_name text NULL;
ALTER TABLE geek_catering.fulfillment_revisions ADD COLUMN IF NOT EXISTS changes jsonb NOT NULL DEFAULT '[]'::jsonb;
ALTER TABLE geek_catering.fulfillment_revisions DROP CONSTRAINT IF EXISTS ck_fulfillment_revisions_author;
ALTER TABLE geek_catering.fulfillment_revisions ADD CONSTRAINT ck_fulfillment_revisions_author
    CHECK ((author_id IS NULL OR length(author_id) BETWEEN 1 AND 200) AND (author_name IS NULL OR length(author_name) BETWEEN 1 AND 160)
        AND jsonb_typeof(changes) = 'array');

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM information_schema.columns
               WHERE table_schema = 'geek_catering' AND table_name = 'fulfillment_revisions' AND column_name = 'override_reason') THEN
        UPDATE geek_catering.fulfillment_revisions
           SET changes = changes || jsonb_build_array(jsonb_build_object(
                   'field', 'override', 'label', 'Continued anyway', 'from', NULL, 'to', override_reason))
         WHERE override_reason IS NOT NULL;
        ALTER TABLE geek_catering.fulfillment_revisions DROP CONSTRAINT IF EXISTS ck_fulfillment_revisions_override_reason;
        ALTER TABLE geek_catering.fulfillment_revisions DROP COLUMN override_reason;
    END IF;
END
$$;
