-- 0206: Add Instagram API with Instagram Login (direct Creator/Business login without a Facebook Page).
-- Additive and idempotent.

ALTER TABLE geek_publishing.social_accounts DROP CONSTRAINT IF EXISTS ck_social_accounts_platform;
ALTER TABLE geek_publishing.social_accounts
    ADD CONSTRAINT ck_social_accounts_platform CHECK (
        platform IN ('youtube', 'facebook', 'instagram', 'instagram_direct', 'threads', 'linkedin_organization', 'linkedin_member', 'google_business'));

ALTER TABLE geek_publishing.connect_choices DROP CONSTRAINT IF EXISTS ck_connect_choices_platform;
ALTER TABLE geek_publishing.connect_choices
    ADD CONSTRAINT ck_connect_choices_platform CHECK (
        platform IN ('youtube', 'facebook', 'instagram', 'instagram_direct', 'threads', 'linkedin_organization', 'linkedin_member', 'google_business'));
