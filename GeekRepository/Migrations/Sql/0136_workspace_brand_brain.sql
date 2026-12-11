-- 0136: multi-tenant Brand Brain tables in geek_workspaces (brand_profiles, brand_policy_rules, brand_facts).
--
-- Moves brand identity, deterministic lexicon/compliance policy rules, and approved product facts out of single-tenant
-- hardcoded C# constants into workspace-scoped relational records so Geek-Social-v2 and future Geek @ Your Spot tools
-- share one governance store. Vector retrieval and citation verification remain in Geek-Crawler-Rag (Qdrant/Mongo);
-- Postgres never stores crawl corpora.
--
-- Additive only and idempotent: every table, index, and operator backfill can run safely more than once.

CREATE TABLE IF NOT EXISTS geek_workspaces.brand_profiles (
    id                      uuid         PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id            uuid         NOT NULL,
    parent_profile_id       uuid         NULL,
    kind                    varchar(32)  NOT NULL,
    display_name            varchar(120) NOT NULL,
    canonical_brand_name    varchar(120) NOT NULL,
    canonical_domain        varchar(255) NULL,
    primary_cta_text        varchar(200) NULL,
    primary_cta_url         varchar(255) NULL,
    stylometrics_json       jsonb        NOT NULL DEFAULT '{}'::jsonb,
    voice_json              jsonb        NOT NULL DEFAULT '{}'::jsonb,
    brand_site_crawl_run_id uuid         NULL,
    brand_site_crawled_at   timestamptz  NULL,
    version                 integer      NOT NULL DEFAULT 1,
    created_at              timestamptz  NOT NULL DEFAULT now(),
    updated_at              timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT uq_brand_profiles_workspace_id UNIQUE (workspace_id, id),
    CONSTRAINT fk_brand_profiles_workspace
        FOREIGN KEY (workspace_id) REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE,
    CONSTRAINT fk_brand_profiles_parent
        FOREIGN KEY (workspace_id, parent_profile_id)
        REFERENCES geek_workspaces.brand_profiles (workspace_id, id) ON DELETE SET NULL (parent_profile_id),
    CONSTRAINT ck_brand_profiles_kind CHECK (kind IN ('brand_base', 'persona_override')),
    CONSTRAINT ck_brand_profiles_parent_kind CHECK (
        (kind = 'brand_base' AND parent_profile_id IS NULL)
        OR (kind = 'persona_override')
    ),
    CONSTRAINT ck_brand_profiles_display_name CHECK (length(btrim(display_name)) BETWEEN 1 AND 120),
    CONSTRAINT ck_brand_profiles_canonical_brand_name CHECK (length(btrim(canonical_brand_name)) BETWEEN 1 AND 120),
    CONSTRAINT ck_brand_profiles_stylometrics_object CHECK (jsonb_typeof(stylometrics_json) = 'object'),
    CONSTRAINT ck_brand_profiles_voice_object CHECK (jsonb_typeof(voice_json) = 'object'),
    CONSTRAINT ck_brand_profiles_version CHECK (version >= 1)
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_brand_profiles_base
    ON geek_workspaces.brand_profiles (workspace_id)
    WHERE kind = 'brand_base';

CREATE TABLE IF NOT EXISTS geek_workspaces.brand_policy_rules (
    id                  uuid         PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id        uuid         NOT NULL,
    brand_profile_id    uuid         NOT NULL,
    rule_type           varchar(32)  NOT NULL,
    platform_scope      varchar(32)  NULL,
    pattern             varchar(500) NOT NULL,
    replacement_or_hint varchar(500) NULL,
    severity            varchar(16)  NOT NULL DEFAULT 'blocker',
    is_active           boolean      NOT NULL DEFAULT true,
    created_at          timestamptz  NOT NULL DEFAULT now(),
    updated_at          timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT fk_brand_policy_rules_workspace
        FOREIGN KEY (workspace_id) REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE,
    CONSTRAINT fk_brand_policy_rules_profile
        FOREIGN KEY (workspace_id, brand_profile_id)
        REFERENCES geek_workspaces.brand_profiles (workspace_id, id) ON DELETE CASCADE,
    CONSTRAINT ck_brand_policy_rules_type CHECK (rule_type IN (
        'banned_regex',
        'banned_phrase',
        'canonical_spelling',
        'approved_url_prefix',
        'mandatory_disclaimer',
        'stylometric_bound'
    )),
    CONSTRAINT ck_brand_policy_rules_platform CHECK (
        platform_scope IS NULL OR platform_scope IN (
            'linkedin', 'facebook', 'instagram', 'youtube', 'google_business', 'meta_ads', 'google_ads'
        )
    ),
    CONSTRAINT ck_brand_policy_rules_pattern CHECK (length(btrim(pattern)) BETWEEN 1 AND 500),
    CONSTRAINT ck_brand_policy_rules_severity CHECK (severity IN ('blocker', 'warning'))
);

CREATE INDEX IF NOT EXISTS ix_brand_policy_rules_ws_active
    ON geek_workspaces.brand_policy_rules (workspace_id, brand_profile_id)
    WHERE is_active = true;

CREATE TABLE IF NOT EXISTS geek_workspaces.brand_facts (
    id                  uuid          PRIMARY KEY DEFAULT gen_random_uuid(),
    workspace_id        uuid          NOT NULL,
    brand_profile_id    uuid          NOT NULL,
    category            varchar(32)   NOT NULL,
    claim_text          text          NOT NULL,
    source_url          varchar(1000) NULL,
    source_crawl_run_id uuid          NULL,
    source_page_id      varchar(128)  NULL,
    source_digest       varchar(128)  NULL,
    status              varchar(16)   NOT NULL DEFAULT 'draft',
    approved_by_user_id uuid          NULL,
    approved_at         timestamptz   NULL,
    expires_at          timestamptz   NULL,
    created_at          timestamptz   NOT NULL DEFAULT now(),
    updated_at          timestamptz   NOT NULL DEFAULT now(),
    CONSTRAINT fk_brand_facts_workspace
        FOREIGN KEY (workspace_id) REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE,
    CONSTRAINT fk_brand_facts_profile
        FOREIGN KEY (workspace_id, brand_profile_id)
        REFERENCES geek_workspaces.brand_profiles (workspace_id, id) ON DELETE CASCADE,
    CONSTRAINT ck_brand_facts_category CHECK (category IN (
        'product_spec', 'pricing', 'metric', 'testimonial', 'faq', 'legal'
    )),
    CONSTRAINT ck_brand_facts_claim_text CHECK (length(btrim(claim_text)) BETWEEN 1 AND 2000),
    CONSTRAINT ck_brand_facts_status CHECK (status IN ('draft', 'approved', 'deprecated'))
);

CREATE INDEX IF NOT EXISTS ix_brand_facts_ws_profile_status
    ON geek_workspaces.brand_facts (workspace_id, brand_profile_id, status);

-- Backfill any existing operator workspace with Geek @ Your Spot LLC's current copy rules so existing behavior never regresses.
INSERT INTO geek_workspaces.brand_profiles (
    workspace_id,
    kind,
    display_name,
    canonical_brand_name,
    canonical_domain,
    primary_cta_text,
    primary_cta_url
)
SELECT
    w.id,
    'brand_base',
    'Geek @ Your Spot',
    'Geek @ Your Spot',
    'geekatyourspot.com',
    'Get Your Free AI Assessment',
    'geekatyourspot.com'
FROM geek_workspaces.workspaces w
WHERE w.operator_since IS NOT NULL
  AND NOT EXISTS (
      SELECT 1
      FROM geek_workspaces.brand_profiles p
      WHERE p.workspace_id = w.id
        AND p.kind = 'brand_base'
  );

INSERT INTO geek_workspaces.brand_policy_rules (
    workspace_id,
    brand_profile_id,
    rule_type,
    pattern,
    replacement_or_hint,
    severity
)
SELECT
    p.workspace_id,
    p.id,
    seed.rule_type,
    seed.pattern,
    seed.replacement_or_hint,
    'blocker'
FROM geek_workspaces.brand_profiles p
JOIN geek_workspaces.workspaces w ON w.id = p.workspace_id
CROSS JOIN (
    VALUES
        ('banned_regex', '\bSMBs?\b', 'Say small businesses.'),
        ('banned_phrase', 'hypothetical', 'Mark a made-up person as an example inside the sentence instead.'),
        ('canonical_spelling', 'geek\s*@\s*your\s*spot|geek\s+at\s+your\s+spot|geekatyourspot(?!\.com\b)', 'Write Geek @ Your Spot, exactly so.'),
        ('approved_url_prefix', 'geekatyourspot.com', 'Approved brand domain.')
) AS seed(rule_type, pattern, replacement_or_hint)
WHERE w.operator_since IS NOT NULL
  AND p.kind = 'brand_base'
  AND NOT EXISTS (
      SELECT 1
      FROM geek_workspaces.brand_policy_rules r
      WHERE r.workspace_id = p.workspace_id
        AND r.brand_profile_id = p.id
        AND r.rule_type = seed.rule_type
        AND r.pattern = seed.pattern
  );
