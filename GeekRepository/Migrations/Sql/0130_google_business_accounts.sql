-- 0130: a Google Business Profile location can be connected as an account (platform 'google_business'), offered for the person to
-- choose from as any login with several accounts is. Its drafts stay copied out: a post for 'google_business' is not scheduled, so the
-- posts table is not changed here.
--
-- Additive only. No table, column or row is changed or dropped. Each check this script replaces admits every row the one before it
-- admitted, and 'google_business' besides:
--   ck_social_accounts_platform    the five kinds of account as before (0105), and 'google_business';
--   ck_connect_choices_platform    the same five (0110), and 'google_business'.
-- account_rules is left as it is: a Google Business Profile account takes the daily graphic as it was drawn, so it has no rule.

ALTER TABLE geek_publishing.social_accounts DROP CONSTRAINT IF EXISTS ck_social_accounts_platform;
ALTER TABLE geek_publishing.social_accounts
    ADD CONSTRAINT ck_social_accounts_platform CHECK (
        platform IN ('youtube', 'facebook', 'instagram', 'linkedin_organization', 'linkedin_member', 'google_business'));

ALTER TABLE geek_publishing.connect_choices DROP CONSTRAINT IF EXISTS ck_connect_choices_platform;
ALTER TABLE geek_publishing.connect_choices
    ADD CONSTRAINT ck_connect_choices_platform CHECK (
        platform IN ('youtube', 'facebook', 'instagram', 'linkedin_organization', 'linkedin_member', 'google_business'));
