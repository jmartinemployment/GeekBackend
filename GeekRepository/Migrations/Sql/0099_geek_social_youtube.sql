-- GeekSocial: YouTube channels.
--
-- A YouTube channel is connected through Google's sign-in and stored as an account of platform 'youtube', so every
-- rule that lists the platforms now lists it too. Idempotent: each rule is dropped and added again.

ALTER TABLE geek_social.social_accounts DROP CONSTRAINT IF EXISTS ck_social_accounts_platform;
ALTER TABLE geek_social.social_accounts
    ADD CONSTRAINT ck_social_accounts_platform CHECK (platform IN ('facebook', 'instagram', 'linkedin_organization', 'linkedin_member', 'youtube'));

ALTER TABLE geek_social.engagement_events DROP CONSTRAINT IF EXISTS ck_engagement_events_platform;
ALTER TABLE geek_social.engagement_events
    ADD CONSTRAINT ck_engagement_events_platform CHECK (platform IN ('facebook', 'instagram', 'linkedin_organization', 'linkedin_member', 'youtube'));

ALTER TABLE geek_social.reply_drafts DROP CONSTRAINT IF EXISTS ck_reply_drafts_platform;
ALTER TABLE geek_social.reply_drafts
    ADD CONSTRAINT ck_reply_drafts_platform CHECK (platform IN ('facebook', 'instagram', 'linkedin_organization', 'linkedin_member', 'youtube'));

ALTER TABLE geek_social.action_audit DROP CONSTRAINT IF EXISTS ck_action_audit_platform;
ALTER TABLE geek_social.action_audit
    ADD CONSTRAINT ck_action_audit_platform CHECK (platform IN ('facebook', 'instagram', 'linkedin_organization', 'linkedin_member', 'youtube'));

ALTER TABLE geek_social.business_connections DROP CONSTRAINT IF EXISTS ck_business_connections_platform;
ALTER TABLE geek_social.business_connections
    ADD CONSTRAINT ck_business_connections_platform CHECK (platform IN ('facebook', 'instagram', 'linkedin_organization', 'linkedin_member', 'youtube'));

ALTER TABLE geek_social.held_post_targets DROP CONSTRAINT IF EXISTS ck_held_post_targets_platform;
ALTER TABLE geek_social.held_post_targets
    ADD CONSTRAINT ck_held_post_targets_platform CHECK (platform IN ('facebook', 'instagram', 'linkedin_organization', 'linkedin_member', 'youtube'));
