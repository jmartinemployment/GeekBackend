-- 0204: multi-domain white-label agency portals, custom domain aliases, billing plan tiers,
-- and workspace automated email alerts / scheduled PDF reports.

CREATE TABLE IF NOT EXISTS geek_workspaces.agency_portals (
    id                      uuid         PRIMARY KEY DEFAULT gen_random_uuid(),
    owner_user_id           uuid         NOT NULL UNIQUE,
    slug                    varchar(80)  NOT NULL UNIQUE,
    app_name                varchar(120) NOT NULL,
    company_legal_name      varchar(160) NOT NULL,
    tagline                 varchar(240) NOT NULL DEFAULT '',
    logo_light_url          text         NULL,
    logo_dark_url           text         NULL,
    favicon_url             text         NULL,
    primary_color           varchar(7)   NOT NULL DEFAULT '#0b162a',
    accent_color            varchar(7)   NOT NULL DEFAULT '#c83803',
    ground_color            varchar(7)   NOT NULL DEFAULT '#f5f7fb',
    support_email           varchar(256) NOT NULL DEFAULT '',
    marketing_url           text         NULL,
    privacy_url             text         NULL,
    terms_url               text         NULL,
    hide_powered_by         boolean      NOT NULL DEFAULT false,
    plan_code               varchar(32)  NOT NULL DEFAULT 'agency_whitelabel',
    stripe_customer_id      varchar(120) NULL,
    stripe_subscription_id  varchar(120) NULL,
    subscription_status     varchar(32)  NOT NULL DEFAULT 'active',
    current_period_end      timestamptz  NULL,
    created_at              timestamptz  NOT NULL DEFAULT now(),
    updated_at              timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT ck_agency_portals_plan CHECK (plan_code IN ('solo', 'growth', 'agency_whitelabel', 'enterprise')),
    CONSTRAINT ck_agency_portals_status CHECK (subscription_status IN ('trialing', 'active', 'past_due', 'canceled'))
);

CREATE TABLE IF NOT EXISTS geek_workspaces.agency_portal_aliases (
    id                uuid         PRIMARY KEY DEFAULT gen_random_uuid(),
    portal_id         uuid         NOT NULL REFERENCES geek_workspaces.agency_portals (id) ON DELETE CASCADE,
    host              varchar(253) NOT NULL UNIQUE,
    is_primary        boolean      NOT NULL DEFAULT false,
    verified_at       timestamptz  NULL,
    verification_json jsonb        NOT NULL DEFAULT '[]'::jsonb,
    created_at        timestamptz  NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS ix_agency_portal_aliases_portal
    ON geek_workspaces.agency_portal_aliases (portal_id, created_at ASC);

CREATE TABLE IF NOT EXISTS geek_publishing.workspace_alert_settings (
    workspace_id                uuid         PRIMARY KEY REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE,
    alert_emails                text[]       NOT NULL DEFAULT ARRAY[]::text[],
    notify_post_failed          boolean      NOT NULL DEFAULT true,
    notify_needs_reconnect      boolean      NOT NULL DEFAULT true,
    notify_client_review_action boolean      NOT NULL DEFAULT true,
    report_enabled              boolean      NOT NULL DEFAULT false,
    report_cadence              varchar(16)  NOT NULL DEFAULT 'weekly',
    report_recipients           text[]       NOT NULL DEFAULT ARRAY[]::text[],
    report_window_days          integer      NOT NULL DEFAULT 30,
    report_last_sent_at         timestamptz  NULL,
    updated_at                  timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT ck_workspace_alert_cadence CHECK (report_cadence IN ('weekly', 'monthly')),
    CONSTRAINT ck_workspace_alert_window CHECK (report_window_days IN (7, 30))
);
