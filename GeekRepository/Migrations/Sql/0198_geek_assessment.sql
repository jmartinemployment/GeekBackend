-- 0198: AI Readiness & ROI Assessment (geek_assessment schema).
-- Stores assessment submissions, department/tier recommendation offers (AffiliateTools,
-- ProprietarySaaS, ConsultingAudit), copy-pasteable prompt templates, and idempotent
-- email follow-up delivery records.

CREATE SCHEMA IF NOT EXISTS geek_assessment;

CREATE TABLE IF NOT EXISTS geek_assessment.submissions (
    id                            uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    created_at                    timestamptz NOT NULL DEFAULT now(),
    source_channel                text NOT NULL,
    campaign_or_video_id          text NULL,
    device_type                   text NOT NULL,
    business_name                 text NULL,
    department                    text NOT NULL,
    answers_json                  jsonb NOT NULL DEFAULT '{}'::jsonb,
    readiness_score               integer NOT NULL,
    readiness_tier                text NOT NULL,
    estimated_monthly_savings_usd integer NOT NULL,
    recommended_track             text NOT NULL,
    email                         text NULL,
    email_captured_at             timestamptz NULL,
    unsubscribe_token             uuid NOT NULL DEFAULT gen_random_uuid(),
    unsubscribed_at               timestamptz NULL,
    clicked_cta                   boolean NOT NULL DEFAULT false,
    clicked_offer_slug            text NULL,
    clicked_at                    timestamptz NULL,
    CONSTRAINT ck_submissions_department CHECK (department IN ('CustomerService', 'Marketing', 'Accounting', 'Operations')),
    CONSTRAINT ck_submissions_tier CHECK (readiness_tier IN ('Beginner', 'Intermediate', 'Advanced')),
    CONSTRAINT ck_submissions_track CHECK (recommended_track IN ('AffiliateTools', 'ProprietarySaaS', 'ConsultingAudit')),
    CONSTRAINT ck_submissions_score CHECK (readiness_score >= 0 AND readiness_score <= 100),
    CONSTRAINT ck_submissions_savings CHECK (estimated_monthly_savings_usd >= 0)
);

CREATE UNIQUE INDEX IF NOT EXISTS uq_submissions_unsubscribe_token
    ON geek_assessment.submissions (unsubscribe_token);

CREATE INDEX IF NOT EXISTS ix_submissions_created_at
    ON geek_assessment.submissions (created_at DESC);

CREATE INDEX IF NOT EXISTS ix_submissions_email
    ON geek_assessment.submissions (email)
    WHERE email IS NOT NULL;

CREATE TABLE IF NOT EXISTS geek_assessment.recommendation_offers (
    id             uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    slug           text NOT NULL UNIQUE,
    track          text NOT NULL,
    department     text NOT NULL,
    readiness_tier text NOT NULL,
    title          text NOT NULL,
    summary        text NOT NULL,
    cta_label      text NOT NULL,
    target_url     text NOT NULL,
    sort_order     integer NOT NULL DEFAULT 0,
    is_active      boolean NOT NULL DEFAULT true,
    CONSTRAINT ck_offers_track CHECK (track IN ('AffiliateTools', 'ProprietarySaaS', 'ConsultingAudit')),
    CONSTRAINT ck_offers_department CHECK (department IN ('CustomerService', 'Marketing', 'Accounting', 'Operations')),
    CONSTRAINT ck_offers_tier CHECK (readiness_tier IN ('Beginner', 'Intermediate', 'Advanced'))
);

CREATE INDEX IF NOT EXISTS ix_offers_lookup
    ON geek_assessment.recommendation_offers (track, department, readiness_tier, sort_order)
    WHERE is_active = true;

CREATE TABLE IF NOT EXISTS geek_assessment.prompt_templates (
    id                    uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    slug                  text NOT NULL UNIQUE,
    department            text NOT NULL,
    readiness_tier        text NOT NULL,
    title                 text NOT NULL,
    prompt_text           text NOT NULL,
    recommended_tool_hint text NOT NULL,
    is_on_screen          boolean NOT NULL DEFAULT true,
    sort_order            integer NOT NULL DEFAULT 0,
    is_active             boolean NOT NULL DEFAULT true,
    CONSTRAINT ck_prompts_department CHECK (department IN ('CustomerService', 'Marketing', 'Accounting', 'Operations')),
    CONSTRAINT ck_prompts_tier CHECK (readiness_tier IN ('Beginner', 'Intermediate', 'Advanced'))
);

CREATE INDEX IF NOT EXISTS ix_prompts_lookup
    ON geek_assessment.prompt_templates (department, readiness_tier, is_on_screen, sort_order)
    WHERE is_active = true;

CREATE TABLE IF NOT EXISTS geek_assessment.email_deliveries (
    id                  uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    submission_id       uuid NOT NULL REFERENCES geek_assessment.submissions (id) ON DELETE CASCADE,
    step                integer NOT NULL,
    scheduled_for       timestamptz NOT NULL,
    provider_message_id text NULL,
    status              text NOT NULL,
    created_at          timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT uq_email_deliveries_submission_step UNIQUE (submission_id, step),
    CONSTRAINT ck_email_deliveries_step CHECK (step >= 1)
);

CREATE INDEX IF NOT EXISTS ix_email_deliveries_submission
    ON geek_assessment.email_deliveries (submission_id, step);

-- ============================================================================
-- Seed: recommendation_offers
-- ProprietarySaaS active for CustomerService (Geek-Receptionist) across all 3 tiers.
-- ConsultingAudit active for all 4 departments x 3 tiers.
-- AffiliateTools (2 curated placeholder offers) for all 4 departments x 3 tiers.
-- ============================================================================

INSERT INTO geek_assessment.recommendation_offers
    (slug, track, department, readiness_tier, title, summary, cta_label, target_url, sort_order, is_active)
VALUES
    -- ProprietarySaaS: CustomerService (Geek-Receptionist)
    (
        'cs-beginner-geek-receptionist',
        'ProprietarySaaS',
        'CustomerService',
        'Beginner',
        'Geek-Receptionist — 24/7 AI Phone & SMS Front Desk',
        'Answer every inbound call, capture lead details, and book appointments automatically in under 15 minutes with zero coding.',
        'Start Geek-Receptionist Setup',
        'https://geekatyourspot.com/receptionist/onboarding?tier=beginner',
        1,
        true
    ),
    (
        'cs-intermediate-geek-receptionist',
        'ProprietarySaaS',
        'CustomerService',
        'Intermediate',
        'Geek-Receptionist — Automated Booking & CRM Sync',
        'Turn missed calls and after-hours texts into booked calendar slots and structured CRM leads with instant follow-up.',
        'Launch Geek-Receptionist',
        'https://geekatyourspot.com/receptionist/onboarding?tier=intermediate',
        1,
        true
    ),
    (
        'cs-advanced-geek-receptionist',
        'ProprietarySaaS',
        'CustomerService',
        'Advanced',
        'Geek-Receptionist — Multi-Line AI Reception & Escalation',
        'Deploy custom call-routing rules, live warm transfers, and CRM-connected qualification scripts across your support lines.',
        'Configure Geek-Receptionist',
        'https://geekatyourspot.com/receptionist/onboarding?tier=advanced',
        1,
        true
    ),

    -- ConsultingAudit: CustomerService
    (
        'cs-beginner-consulting-audit',
        'ConsultingAudit',
        'CustomerService',
        'Beginner',
        'Done-For-You Customer Service AI Starter Audit',
        'Our team maps your top 10 repetitive inquiries, installs your first AI response system, and trains your staff in 14 days.',
        'Book Your Free Audit Call',
        'https://geekatyourspot.com/contact?source=ai-assessment&department=CustomerService&tier=Beginner',
        1,
        true
    ),
    (
        'cs-intermediate-consulting-audit',
        'ConsultingAudit',
        'CustomerService',
        'Intermediate',
        'Customer Support Automation & CRM Integration Sprint',
        'We connect your phone, inbox, and CRM so routine tickets resolve themselves while urgent VIP issues escalate cleanly.',
        'Schedule Your Automation Audit',
        'https://geekatyourspot.com/contact?source=ai-assessment&department=CustomerService&tier=Intermediate',
        1,
        true
    ),
    (
        'cs-advanced-consulting-audit',
        'ConsultingAudit',
        'CustomerService',
        'Advanced',
        'Custom Omnichannel AI Support Architecture Review',
        'Hands-on engineering review to cut handle time, add QA scoring, and deploy autonomous voice + ticket triage.',
        'Book Architecture Review',
        'https://geekatyourspot.com/contact?source=ai-assessment&department=CustomerService&tier=Advanced',
        1,
        true
    ),

    -- ConsultingAudit: Marketing
    (
        'mkt-beginner-consulting-audit',
        'ConsultingAudit',
        'Marketing',
        'Beginner',
        'Done-For-You AI Content & Lead Engine Audit',
        'We build a repeatable weekly content calendar and lead follow-up workflow tailored to your brand voice.',
        'Book Your Marketing Audit',
        'https://geekatyourspot.com/contact?source=ai-assessment&department=Marketing&tier=Beginner',
        1,
        true
    ),
    (
        'mkt-intermediate-consulting-audit',
        'ConsultingAudit',
        'Marketing',
        'Intermediate',
        'AI Campaign Repurposing & Funnel Automation Build',
        'Turn one weekly video or call into 15+ multi-channel assets and automated nurture sequences built for you.',
        'Schedule Your Funnel Audit',
        'https://geekatyourspot.com/contact?source=ai-assessment&department=Marketing&tier=Intermediate',
        1,
        true
    ),
    (
        'mkt-advanced-consulting-audit',
        'ConsultingAudit',
        'Marketing',
        'Advanced',
        'Autonomous Outbound & Attribution Engineering Sprint',
        'Custom AI enrichment, dynamic landing-page testing, and closed-loop ROI attribution wired directly into your CRM.',
        'Book Growth Systems Review',
        'https://geekatyourspot.com/contact?source=ai-assessment&department=Marketing&tier=Advanced',
        1,
        true
    ),

    -- ConsultingAudit: Accounting
    (
        'acc-beginner-consulting-audit',
        'ConsultingAudit',
        'Accounting',
        'Beginner',
        'Bookkeeping & Receipt Automation Starter Audit',
        'Eliminate manual receipt chasing and monthly close bottlenecks with a clean, audit-friendly AI bookkeeping workflow.',
        'Book Your Finance Audit',
        'https://geekatyourspot.com/contact?source=ai-assessment&department=Accounting&tier=Beginner',
        1,
        true
    ),
    (
        'acc-intermediate-consulting-audit',
        'ConsultingAudit',
        'Accounting',
        'Intermediate',
        'AP/AR & Cash-Flow Automation Implementation Sprint',
        'We automate invoice matching, overdue reminders, and weekly owner cash-flow snapshots without disrupting your CPA.',
        'Schedule Your Finance Sprint',
        'https://geekatyourspot.com/contact?source=ai-assessment&department=Accounting&tier=Intermediate',
        1,
        true
    ),
    (
        'acc-advanced-consulting-audit',
        'ConsultingAudit',
        'Accounting',
        'Advanced',
        'Custom Financial Ops & Anomaly Detection Build',
        'Connect ERP, bank feeds, and job-costing data into automated variance alerts and executive margin dashboards.',
        'Book Financial Ops Review',
        'https://geekatyourspot.com/contact?source=ai-assessment&department=Accounting&tier=Advanced',
        1,
        true
    ),

    -- ConsultingAudit: Operations
    (
        'ops-beginner-consulting-audit',
        'ConsultingAudit',
        'Operations',
        'Beginner',
        'SOP & Workflow Bottleneck AI Audit',
        'We shadow your highest-friction weekly process, document it into clean SOPs, and automate the repetitive handoffs.',
        'Book Your Operations Audit',
        'https://geekatyourspot.com/contact?source=ai-assessment&department=Operations&tier=Beginner',
        1,
        true
    ),
    (
        'ops-intermediate-consulting-audit',
        'ConsultingAudit',
        'Operations',
        'Intermediate',
        'Cross-App Workflow Automation & Reporting Build',
        'Stop copy-pasting between spreadsheets, forms, and email — we wire reliable automations with human-in-the-loop checks.',
        'Schedule Your Ops Build Call',
        'https://geekatyourspot.com/contact?source=ai-assessment&department=Operations&tier=Intermediate',
        1,
        true
    ),
    (
        'ops-advanced-consulting-audit',
        'ConsultingAudit',
        'Operations',
        'Advanced',
        'Custom Internal AI Agent & Systems Integration Sprint',
        'Design and ship private AI agents connected to your internal APIs, scheduling tools, and inventory systems.',
        'Book Systems Architecture Call',
        'https://geekatyourspot.com/contact?source=ai-assessment&department=Operations&tier=Advanced',
        1,
        true
    ),

    -- AffiliateTools: CustomerService
    (
        'cs-beginner-tidio-ai',
        'AffiliateTools',
        'CustomerService',
        'Beginner',
        'Tidio Lyro AI Helpdesk',
        'Drop-in website chat and FAQ assistant that answers common customer questions automatically from your existing pages.',
        'Try Tidio Free',
        'https://geekatyourspot.com/go/tidio',
        1,
        true
    ),
    (
        'cs-beginner-calendly',
        'AffiliateTools',
        'CustomerService',
        'Beginner',
        'Calendly Automated Booking & Reminders',
        'Eliminate back-and-forth scheduling emails and cut no-shows with automatic SMS and email reminders.',
        'Explore Calendly',
        'https://geekatyourspot.com/go/calendly',
        2,
        true
    ),
    (
        'cs-intermediate-intercom-fin',
        'AffiliateTools',
        'CustomerService',
        'Intermediate',
        'Intercom Fin AI Agent',
        'Resolve frontline support tickets across chat and email using your help center docs with clean human handoff.',
        'See Intercom Fin',
        'https://geekatyourspot.com/go/intercom',
        1,
        true
    ),
    (
        'cs-intermediate-zapier-cs',
        'AffiliateTools',
        'CustomerService',
        'Intermediate',
        'Zapier Support & CRM Automations',
        'Auto-tag tickets, alert Slack on urgent VIP messages, and log every customer interaction to your CRM.',
        'Start with Zapier',
        'https://geekatyourspot.com/go/zapier',
        2,
        true
    ),
    (
        'cs-advanced-zendesk-ai',
        'AffiliateTools',
        'CustomerService',
        'Advanced',
        'Zendesk AI Agents & Triage',
        'Intelligent intent routing, sentiment detection, and autonomous multi-step ticket resolution at scale.',
        'Explore Zendesk AI',
        'https://geekatyourspot.com/go/zendesk-ai',
        1,
        true
    ),
    (
        'cs-advanced-make-cs',
        'AffiliateTools',
        'CustomerService',
        'Advanced',
        'Make.com Multi-Channel Escalation Flows',
        'Build custom webhook-driven AI triage, QA scoring, and CRM sync pipelines without maintaining custom servers.',
        'Try Make.com',
        'https://geekatyourspot.com/go/make',
        2,
        true
    ),

    -- AffiliateTools: Marketing
    (
        'mkt-beginner-canva-magic',
        'AffiliateTools',
        'Marketing',
        'Beginner',
        'Canva Magic Studio',
        'Turn one rough idea into on-brand social graphics, short-form clips, and ad variations in minutes.',
        'Try Canva Magic Studio',
        'https://geekatyourspot.com/go/canva-magic',
        1,
        true
    ),
    (
        'mkt-beginner-beehiiv',
        'AffiliateTools',
        'Marketing',
        'Beginner',
        'beehiiv AI Newsletter & Lead Capture',
        'Launch a weekly customer newsletter with built-in AI writing helpers, referral loops, and clean deliverability.',
        'Start on beehiiv',
        'https://geekatyourspot.com/go/beehiiv',
        2,
        true
    ),
    (
        'mkt-intermediate-jasper',
        'AffiliateTools',
        'Marketing',
        'Intermediate',
        'Jasper Brand Voice Content Engine',
        'Train an AI workspace on your exact brand tone and product facts to draft campaigns, emails, and landing pages faster.',
        'Explore Jasper',
        'https://geekatyourspot.com/go/jasper',
        1,
        true
    ),
    (
        'mkt-intermediate-hubspot',
        'AffiliateTools',
        'Marketing',
        'Intermediate',
        'HubSpot Marketing Hub AI',
        'Connect lead forms, email sequences, and AI-assisted campaign reporting in one CRM-backed growth stack.',
        'See HubSpot AI',
        'https://geekatyourspot.com/go/hubspot-marketing',
        2,
        true
    ),
    (
        'mkt-advanced-clay',
        'AffiliateTools',
        'Marketing',
        'Advanced',
        'Clay AI Outbound Enrichment',
        'Waterfall-enrich prospect lists from 75+ data sources and generate hyper-relevant first-line personalization at scale.',
        'Try Clay',
        'https://geekatyourspot.com/go/clay',
        1,
        true
    ),
    (
        'mkt-advanced-make-mkt',
        'AffiliateTools',
        'Marketing',
        'Advanced',
        'Make.com Content Repurposing Pipeline',
        'Automatically transcribe new videos, draft platform-native posts, and queue approvals in Slack or Notion.',
        'Build with Make.com',
        'https://geekatyourspot.com/go/make',
        2,
        true
    ),

    -- AffiliateTools: Accounting
    (
        'acc-beginner-dext',
        'AffiliateTools',
        'Accounting',
        'Beginner',
        'Dext Receipt & Invoice Capture',
        'Snap photos or forward vendor emails to extract line items and push clean entries directly into your books.',
        'Try Dext',
        'https://geekatyourspot.com/go/dext',
        1,
        true
    ),
    (
        'acc-beginner-quickbooks',
        'AffiliateTools',
        'Accounting',
        'Beginner',
        'QuickBooks Online Smart Bookkeeping',
        'Automate bank-feed rules, recurring invoices, and payment reminders so month-end takes hours instead of days.',
        'Explore QuickBooks',
        'https://geekatyourspot.com/go/quickbooks-ai',
        2,
        true
    ),
    (
        'acc-intermediate-ramp',
        'AffiliateTools',
        'Accounting',
        'Intermediate',
        'Ramp AI Expense & Bill Pay',
        'Auto-collect receipts via SMS, flag duplicate SaaS subscriptions, and sync coded expenses to your ledger in real time.',
        'See Ramp',
        'https://geekatyourspot.com/go/ramp',
        1,
        true
    ),
    (
        'acc-intermediate-fathom',
        'AffiliateTools',
        'Accounting',
        'Intermediate',
        'Fathom Cash-Flow & KPI Reporting',
        'Generate visual monthly board packs, 13-week cash forecasts, and margin alerts directly from QuickBooks or Xero.',
        'Try Fathom',
        'https://geekatyourspot.com/go/fathom-hq',
        2,
        true
    ),
    (
        'acc-advanced-bill',
        'AffiliateTools',
        'Accounting',
        'Advanced',
        'BILL Intelligent AP/AR Automation',
        'Automate multi-step invoice approvals, 3-way PO matching, and scheduled ACH payouts with full audit trails.',
        'Explore BILL',
        'https://geekatyourspot.com/go/bill-com',
        1,
        true
    ),
    (
        'acc-advanced-puzzle',
        'AffiliateTools',
        'Accounting',
        'Advanced',
        'Puzzle Automated Accrual Accounting',
        'Real-time revenue recognition, automated prepaid schedules, and anomaly detection built for modern finance teams.',
        'See Puzzle',
        'https://geekatyourspot.com/go/puzzle-io',
        2,
        true
    ),

    -- AffiliateTools: Operations
    (
        'ops-beginner-notion-ai',
        'AffiliateTools',
        'Operations',
        'Beginner',
        'Notion AI SOP & Knowledge Hub',
        'Turn rough meeting notes into searchable SOPs, onboarding checklists, and team Q&A in one workspace.',
        'Try Notion AI',
        'https://geekatyourspot.com/go/notion-ai',
        1,
        true
    ),
    (
        'ops-beginner-loom-ai',
        'AffiliateTools',
        'Operations',
        'Beginner',
        'Loom AI Video-to-SOP Generator',
        'Record your screen once while doing a task and let Loom AI turn it into a step-by-step written guide automatically.',
        'Try Loom AI',
        'https://geekatyourspot.com/go/loom-ai',
        2,
        true
    ),
    (
        'ops-intermediate-zapier-ops',
        'AffiliateTools',
        'Operations',
        'Intermediate',
        'Zapier Cross-App Operations Automation',
        'Connect forms, calendars, Slack, and spreadsheets so new orders and handoffs trigger automatically.',
        'Start with Zapier',
        'https://geekatyourspot.com/go/zapier',
        1,
        true
    ),
    (
        'ops-intermediate-airtable-ai',
        'AffiliateTools',
        'Operations',
        'Intermediate',
        'Airtable AI Operations Hub',
        'Replace messy spreadsheets with live project trackers that auto-summarize status updates and flag overdue tasks.',
        'Explore Airtable AI',
        'https://geekatyourspot.com/go/airtable-ai',
        2,
        true
    ),
    (
        'ops-advanced-make-ops',
        'AffiliateTools',
        'Operations',
        'Advanced',
        'Make.com End-to-End Ops Orchestration',
        'Visual API orchestration with branching logic, error queues, and LLM classification steps for complex workflows.',
        'Try Make.com',
        'https://geekatyourspot.com/go/make',
        1,
        true
    ),
    (
        'ops-advanced-n8n',
        'AffiliateTools',
        'Operations',
        'Advanced',
        'n8n Self-Hosted AI Workflow Engine',
        'Run private, code-extensible AI agent workflows with full data control and direct webhook/database nodes.',
        'Explore n8n',
        'https://geekatyourspot.com/go/n8n',
        2,
        true
    )
ON CONFLICT (slug) DO NOTHING;

-- ============================================================================
-- Seed: prompt_templates
-- 4 departments x 3 tiers x 4 prompts (2 is_on_screen = true, 2 is_on_screen = false) = 48 prompts.
-- Every prompt is concrete, copy-pasteable, interview-style or small-first-task,
-- and yields an immediate visible result when pasted into ChatGPT, Claude, or Gemini.
-- ============================================================================

INSERT INTO geek_assessment.prompt_templates
    (slug, department, readiness_tier, title, prompt_text, recommended_tool_hint, is_on_screen, sort_order, is_active)
VALUES
    -- ==================== CustomerService / Beginner ====================
    (
        'cs-beg-top10-faq-interview',
        'CustomerService',
        'Beginner',
        'Build Your Instant Top-10 Customer Reply Cheat Sheet',
        'You are a customer support operations specialist for a local service business. Before writing any templates, interview me with 4 short questions (one at a time) about: (1) my business type, (2) our hours and booking method, (3) our top 3 policies (cancellation, pricing, warranty), and (4) the tone we want (warm, crisp, or formal). Once I answer, output a ready-to-paste Cheat Sheet of the 10 most common customer questions with 2-sentence SMS/email replies and a [FILL-IN] bracket anywhere a staff member must personalize.',
        'ChatGPT or Claude',
        true,
        1,
        true
    ),
    (
        'cs-beg-deescalate-review',
        'CustomerService',
        'Beginner',
        'Turn an Angry Message or 1-Star Review Into a Calm, Trust-Building Reply',
        'Act as a seasoned customer retention manager. I am going to paste an upset customer email or negative review below. Give me: (1) a 1-sentence diagnosis of what the customer is actually afraid of or frustrated by, (2) a public/email reply under 90 words that acknowledges the issue without sounding defensive or admitting legal fault, and (3) a clear offline next step with a direct contact line. Wait for me to paste the message—ask only one clarifying question if you need context on what actually happened.',
        'ChatGPT or Claude',
        true,
        2,
        true
    ),
    (
        'cs-beg-bonus-missed-call-sms',
        'CustomerService',
        'Beginner',
        'Bonus: 60-Second Missed-Call Text-Back Script Pack',
        'Create 5 short missed-call text-back messages (under 160 characters each) for my [BUSINESS TYPE] so callers do not dial a competitor when we cannot pick up. Include one version for business hours, one for after-hours, one for weekends, one with a booking link placeholder [BOOKING_URL], and one that asks a single qualifying question to start an SMS conversation.',
        'ChatGPT, Claude, or Gemini',
        false,
        3,
        true
    ),
    (
        'cs-beg-bonus-followup-checkin',
        'CustomerService',
        'Beginner',
        'Bonus: Post-Service Check-In & 5-Star Review Request Sequence',
        'Write a 2-message follow-up sequence for customers 24 hours after we complete a [SERVICE TYPE]: Message 1 is a short SMS checking that everything went smoothly (no link yet); Message 2 is the reply to send if they say "yes" that warmly asks for a Google review at [REVIEW_LINK]. Keep both under 45 words and human-sounding—zero corporate jargon.',
        'ChatGPT or Claude',
        false,
        4,
        true
    ),

    -- ==================== CustomerService / Intermediate ====================
    (
        'cs-int-ticket-triage-rubric',
        'CustomerService',
        'Intermediate',
        'Build an AI Ticket-Triage & Auto-Tagging Rubric From 10 Real Messages',
        'You are a support automation architect. I will paste 5 to 10 recent customer emails or texts (with personal info removed). Analyze them and output a markdown table with columns: Intent Category, Urgency (P1/P2/P3), Can AI Auto-Reply? (Yes/Draft-Only/Human-Only), Required CRM Field to Capture, and Suggested Macro Name. Then give me the exact 5-line prompt I can drop into Zapier or Make to classify future messages automatically. Ask me to paste the sample messages now.',
        'Claude or ChatGPT',
        true,
        1,
        true
    ),
    (
        'cs-int-phone-intake-flow',
        'CustomerService',
        'Intermediate',
        'Design a 5-Question AI Receptionist Call Script',
        'Help me design a natural-sounding phone intake script for an AI receptionist at my [BUSINESS TYPE]. First ask me 3 quick questions: our top 2 services people call about, our service area or qualification rule, and what calendar/CRM info we need to book them. Then output: (1) a greeting under 15 words, (2) a branching 5-question qualification tree, (3) 3 graceful handoff triggers for transferring to a human, and (4) a structured JSON summary format for logging the call.',
        'Claude (Projects) or ChatGPT',
        true,
        2,
        true
    ),
    (
        'cs-int-bonus-kb-gap-finder',
        'CustomerService',
        'Intermediate',
        'Bonus: Turn Resolved Tickets Into Help-Center Articles in 3 Minutes',
        'I am going to paste 3 back-and-forth customer support threads we already solved. For each thread, extract: (1) the exact question in the customer''s own words, (2) a clean 4-step help article with bold UI/action labels, (3) a 2-sentence macro reply linking to it, and (4) one product or process fix that would prevent this ticket from happening again. Ready for me to paste?',
        'Claude or ChatGPT',
        false,
        3,
        true
    ),
    (
        'cs-int-bonus-vip-escalation',
        'CustomerService',
        'Intermediate',
        'Bonus: Churn-Risk Alert & Executive Save Playbook',
        'Build a 5-signal checklist that flags when an existing customer in [INDUSTRY] is about to churn based on their support emails or call transcripts. For each signal, write: (1) the exact keyword/tone trigger to watch for, (2) the Slack alert format to send to the owner, and (3) a 4-sentence personal outreach email from the founder that saves the account without offering an unnecessary discount.',
        'ChatGPT or Claude',
        false,
        4,
        true
    ),

    -- ==================== CustomerService / Advanced ====================
    (
        'cs-adv-qa-scorecard-grader',
        'CustomerService',
        'Advanced',
        'Automated Call & Ticket QA Grader (Paste Transcript -> Instant Score)',
        'You are a support QA auditor. I will paste a call transcript or chat log below. Grade it out of 100 across 5 weighted criteria: Empathy & Tone (20), Accuracy (25), First-Contact Resolution (25), Next-Step Clarity (15), and Upsell/Retention Awareness (15). Output: (1) a JSON score block, (2) the exact quote where the agent gained or lost the most trust, and (3) a 2-sentence coaching tip I can paste directly into Slack. Ask me for the first transcript.',
        'Claude or ChatGPT',
        true,
        1,
        true
    ),
    (
        'cs-adv-ai-agent-guardrails',
        'CustomerService',
        'Advanced',
        'Draft Production Guardrails & Red-Team Tests for Your AI Support Agent',
        'Act as an AI safety and CX engineer. First ask me what tools our AI support agent can access (e.g., booking, refunds, order lookup) and our biggest compliance or reputation risk. Then produce: (1) a concise System Policy block covering hard refusals, PII handling, and escalation thresholds, and (2) 8 adversarial red-team test prompts (angry refund demand, prompt injection, policy loophole) with the exact expected pass/fail behavior for each.',
        'Claude or ChatGPT',
        true,
        2,
        true
    ),
    (
        'cs-adv-bonus-deflection-roi',
        'CustomerService',
        'Advanced',
        'Bonus: Weekly Support Deflection & Root-Cause Executive Brief',
        'I will paste a CSV or summary of this week''s support tickets (category, channel, handle time, resolution). Produce an executive 1-page brief with: (1) top 3 ticket drivers ranked by total staff hours consumed, (2) which single workflow automation would reclaim the most hours next week, and (3) a 5-bullet update ready to send to leadership.',
        'ChatGPT (Data Analysis) or Claude',
        false,
        3,
        true
    ),
    (
        'cs-adv-bonus-multilingual-macros',
        'CustomerService',
        'Advanced',
        'Bonus: Culturally Natural Bilingual Support Macro Localizer',
        'Translate and culturally localize my top 5 support macros below from English into [TARGET LANGUAGE]. Do not do a literal word-for-word translation—preserve warmth, politeness norms, and clarity. Return a side-by-side table with English, Localized Version, and a 1-line note explaining any phrasing adjustments.',
        'Claude or ChatGPT',
        false,
        4,
        true
    ),

    -- ==================== Marketing / Beginner ====================
    (
        'mkt-beg-30day-content-interview',
        'Marketing',
        'Beginner',
        'Interview-to-Content: Generate 12 Local Authority Posts in 5 Minutes',
        'You are a small-business content strategist. Do NOT write any posts yet. First ask me 4 quick questions one at a time: (1) what my business sells and where we are located, (2) the #1 expensive mistake customers make before hiring us, (3) a recent customer win we are proud of, and (4) the single action we want readers to take. After I answer, output 12 ready-to-post ideas (4 educational, 4 story/proof, 4 direct offer) with a scroll-stopping hook, 3-sentence caption, and visual shot suggestion for each.',
        'ChatGPT or Claude',
        true,
        1,
        true
    ),
    (
        'mkt-beg-offer-rewrite',
        'Marketing',
        'Beginner',
        'Upgrade Your Homepage Headline & Offer in 3 Clear Variations',
        'Act as a direct-response copywriter. I will paste my current website headline, subheadline, and main call-to-action (or describe what we do in 2 sentences). Rewrite them into 3 distinct options: (1) Speed & Convenience angle, (2) Trust & Local Proof angle, and (3) Cost-Savings / ROI angle. For each option, keep the headline under 10 words, the subheadline under 22 words, and give a specific CTA button label that avoids generic "Learn More" wording. Ask me for my current copy now.',
        'Claude or ChatGPT',
        true,
        2,
        true
    ),
    (
        'mkt-beg-bonus-gbp-weekly',
        'Marketing',
        'Beginner',
        'Bonus: 4 Google Business Profile Posts That Drive Calls',
        'Write 4 Google Business Profile updates (100–130 words each) for my [BUSINESS TYPE] in [CITY] targeting [PRIMARY SERVICE]. Include one seasonal tip, one FAQ answer, one customer spotlight template, and one limited-time offer. End each post with a clear call-to-action and 3 natural local search phrases—no keyword stuffing.',
        'ChatGPT or Gemini',
        false,
        3,
        true
    ),
    (
        'mkt-beg-bonus-short-video-hook',
        'Marketing',
        'Beginner',
        'Bonus: 30-Second Talking-Head Video Script (Zero Teleprompter Needed)',
        'Turn this customer question—"[PASTE COMMON CUSTOMER QUESTION]"—into a 30-second vertical video script for Reels/TikTok/Shorts. Format it as 4 bullet beat cards (Hook 0–3s, Myth/Problem 3–12s, Clear Fix 12–24s, CTA 24–30s) with bold 3-word on-screen text overlays so I can film it in one take on my phone.',
        'ChatGPT or Claude',
        false,
        4,
        true
    ),

    -- ==================== Marketing / Intermediate ====================
    (
        'mkt-int-repurpose-engine',
        'Marketing',
        'Intermediate',
        '1-to-7 Content Multiplier (Paste 1 Transcript -> Full Week of Assets)',
        'Act as my content repurposing producer. I am going to paste a raw transcript, voice memo, or newsletter draft below. Turn it into 7 publish-ready assets without inventing facts: (1) 1 LinkedIn/Facebook authority post, (2) 1 45-second short-form video script, (3) 3 punchy X/Threads insights, (4) 1 value-first email to my list with 3 subject line options, and (5) 1 visual carousel outline (6 slides, max 12 words per slide). Ask me to paste the source material now.',
        'Claude or ChatGPT',
        true,
        1,
        true
    ),
    (
        'mkt-int-brand-voice-guide',
        'Marketing',
        'Intermediate',
        'Extract a Reusable 1-Page Brand Voice Prompt From Your Best Writing',
        'You are a brand strategist. I will paste 3 samples of emails, posts, or website pages that sound like our best self. Analyze our sentence rhythm, vocabulary, humor, and perspective, then output a reusable "Brand Voice System Prompt" (under 250 words) with: Do Rules, Never-Use Cliché List, Reading Level, and 2 Before/After rewrite examples so every future AI draft sounds unmistakably like us. Ready for my 3 samples?',
        'Claude (Projects) or ChatGPT',
        true,
        2,
        true
    ),
    (
        'mkt-int-bonus-lead-nurture',
        'Marketing',
        'Intermediate',
        'Bonus: 5-Email Lead-Magnet Nurture Sequence Blueprint',
        'Create a 5-email nurture sequence for someone who just downloaded or completed [LEAD MAGNET / ASSESSMENT] for my [BUSINESS TYPE]. Map out Day 0 (deliver + quick win), Day 2 (case study), Day 5 (common objection), Day 8 (behind-the-scenes breakdown), and Day 12 (direct consultation invite). Write the full copy for Email 1 and Email 2 right now, plus subject lines and 2-bullet outlines for Emails 3–5.',
        'Claude or ChatGPT',
        false,
        3,
        true
    ),
    (
        'mkt-int-bonus-ad-variants',
        'Marketing',
        'Intermediate',
        'Bonus: 6 Paid-Ad Creative Angles Matrix for Meta or Google',
        'Build a 6-row ad-testing matrix for [OFFER] targeting [IDEAL CUSTOMER]. Columns: Angle (Pain, Proof, Curiosity, Speed, Contrarian, Guarantee), Primary Hook (<=12 words), Body Copy (<=45 words), Visual/B-Roll Concept, and Headline. Keep claims specific and compliant with Meta/Google ad policies.',
        'ChatGPT or Claude',
        false,
        4,
        true
    ),

    -- ==================== Marketing / Advanced ====================
    (
        'mkt-adv-outbound-personalizer',
        'Marketing',
        'Advanced',
        'Build a Signal-Based Outbound Personalization Prompt for Clay/CRM',
        'You are a B2B growth engineer. First ask me: (1) our ideal customer profile, (2) 2 public buying signals we can scrape (e.g., job postings, reviews, tech stack), and (3) our core offer. Then write a strict, low-hallucination LLM prompt template (with input variables like {{company_name}} and {{signal_snippet}}) that outputs a 2-sentence hyper-relevant opener + a JSON confidence score (1–5) so low-confidence rows automatically fall back to a safe default.',
        'Claude or ChatGPT',
        true,
        1,
        true
    ),
    (
        'mkt-adv-funnel-conversion-audit',
        'Marketing',
        'Advanced',
        'Paste Funnel Metrics -> Ranked 3-Experiment Conversion Roadmap',
        'Act as a conversion rate optimization lead. I will paste our last 30 days of funnel numbers (traffic, landing-page opt-in %, booked-call %, show rate, close rate, average deal value). Calculate where the single biggest dollar leak is, estimate the monthly revenue upside of a realistic 20% lift at that step, and propose 3 concrete A/B experiments ranked by Effort vs. Impact with exact hypothesis statements. Ask me for my funnel numbers now.',
        'ChatGPT (Data Analysis) or Claude',
        true,
        2,
        true
    ),
    (
        'mkt-adv-bonus-seo-aeo-brief',
        'Marketing',
        'Advanced',
        'Bonus: AI-Search (AEO/GEO) Answer-Ready Page Brief',
        'Create an answer-engine-optimized content brief for the buyer question: "[TARGET BUYER QUESTION]". Include: (1) a 50-word direct answer block formatted for AI citations, (2) 6 H2/H3 sub-questions real buyers ask next, (3) a comparison table schema to include, and (4) 3 original data points or real-world examples our team should add so AI assistants cite us over generic blogs.',
        'Claude or ChatGPT',
        false,
        3,
        true
    ),
    (
        'mkt-adv-bonus-winloss-miner',
        'Marketing',
        'Advanced',
        'Bonus: Sales-Call Win/Loss Objection & Messaging Miner',
        'I will paste notes or transcripts from 3 recent sales calls (won and lost). Extract a structured table of: Exact Buyer Phrase, Hidden Objection, Competitor Mentioned, Winning Counter-Proof, and New Landing-Page Headline Idea. Highlight any phrase that appeared in more than one call.',
        'Claude or ChatGPT',
        false,
        4,
        true
    ),

    -- ==================== Accounting / Beginner ====================
    (
        'acc-beg-expense-categorizer',
        'Accounting',
        'Beginner',
        'Clean & Categorize a Messy Bank-Statement CSV in 2 Minutes',
        'You are a small-business bookkeeper. I am going to paste 20–50 anonymized bank/credit-card transaction lines (Date, Vendor Description, Amount—no account numbers). Return a clean markdown table with: Original Vendor, Clean Vendor Name, Suggested Chart-of-Accounts Category, Likely Tax-Deductible? (Yes/Review/Personal), and Flag (Duplicate / Subscription / Needs Receipt). Highlight the top 3 recurring subscriptions I should verify. Ask me to paste the rows now.',
        'ChatGPT (Data Analysis) or Claude',
        true,
        1,
        true
    ),
    (
        'acc-beg-overdue-invoice-pack',
        'Accounting',
        'Beginner',
        'Polite-to-Firm Overdue Invoice Collection Email Sequence',
        'Write a 4-step overdue invoice reminder sequence for my [BUSINESS TYPE] that gets us paid faster without damaging good client relationships: (1) Friendly 3-day-overdue nudge, (2) Clear 10-day reminder with payment link [PAY_URL], (3) Direct 21-day check-in offering a quick call to resolve any billing issue, and (4) Firm 35-day pause-of-service notice. Keep every email under 110 words with clear subject lines and [INVOICE_NUMBER] / [AMOUNT] placeholders.',
        'ChatGPT or Claude',
        true,
        2,
        true
    ),
    (
        'acc-beg-bonus-month-end-checklist',
        'Accounting',
        'Beginner',
        'Bonus: 1-Page Monthly Bookkeeping Close Checklist',
        'Interview me with 3 short questions about our accounting software, whether we carry inventory or payroll, and how we bill clients. Then build a repeatable 12-item Month-End Close Checklist split into: Pre-Close (Day 1–2), Reconcile (Day 3–4), and Owner Review (Day 5), including the exact 3 numbers the owner should verify in 5 minutes.',
        'ChatGPT or Claude',
        false,
        3,
        true
    ),
    (
        'acc-beg-bonus-cpa-prep-packet',
        'Accounting',
        'Beginner',
        'Bonus: Turn Raw Notes Into a Clean CPA Question Email',
        'I will paste my messy notes about a tax or bookkeeping question (e.g., vehicle purchase, contractor vs. employee, equipment deduction). Rewrite it into a crisp, bulleted email to my CPA that includes the key dates, dollar amounts, and 3 specific yes/no questions so I get a fast answer instead of a $300 back-and-forth.',
        'ChatGPT or Claude',
        false,
        4,
        true
    ),

    -- ==================== Accounting / Intermediate ====================
    (
        'acc-int-pnl-plain-english',
        'Accounting',
        'Intermediate',
        'Turn Your Monthly P&L Into a 5-Minute Executive Action Brief',
        'Act as a fractional CFO for a small business. I will paste my anonymized Profit & Loss summary for this month vs. last month (or vs. same month last year). Output: (1) Gross Margin and Net Margin percentages with change in basis points, (2) the top 3 expense lines that grew faster than revenue, (3) 3 specific questions to investigate before next month, and (4) a plain-English 5-bullet summary I can read in 60 seconds. Ask me to paste the P&L numbers now.',
        'Claude or ChatGPT (Data Analysis)',
        true,
        1,
        true
    ),
    (
        'acc-int-13week-cashflow',
        'Accounting',
        'Intermediate',
        'Build a 13-Week Cash-Flow Forecast Template & Formula Sheet',
        'Help me set up a simple 13-week rolling cash-flow tracker in Google Sheets or Excel. First ask me 3 quick questions: our current cash buffer, our payroll frequency, and our biggest monthly fixed bills. Then generate: (1) the exact column/row layout I can paste into a spreadsheet, (2) the exact Excel/Sheets formulas for Beginning Cash, Net Cash Flow, Ending Cash, and Minimum-Buffer Alert, and (3) a 10-minute Friday ritual to keep it updated.',
        'ChatGPT or Gemini in Sheets',
        true,
        2,
        true
    ),
    (
        'acc-int-bonus-vendor-audit',
        'Accounting',
        'Intermediate',
        'Bonus: SaaS & Vendor Spend Leak Detector + Renegotiation Script',
        'I will paste a list of our recurring software and vendor charges from the last 90 days. Group overlapping tools by category, flag any price jumps or annual renewals, estimate realistic 15–25% savings targets, and draft a polite 4-sentence email script I can send to the top 2 vendors to request a loyalty or annual-prepay discount.',
        'Claude or ChatGPT',
        false,
        3,
        true
    ),
    (
        'acc-int-bonus-job-margin',
        'Accounting',
        'Intermediate',
        'Bonus: Service/Job Profitability Breakdown Formula',
        'Design a simple job-costing scorecard for a [BUSINESS TYPE] that compares Quoted Hours vs. Actual Hours, Direct Materials, Subcontractors, and Overhead Allocation. Give me the spreadsheet headers, formulas, and a red/yellow/green margin threshold rule so we immediately see which jobs make money and which ones lose money.',
        'ChatGPT or Gemini in Sheets',
        false,
        4,
        true
    ),

    -- ==================== Accounting / Advanced ====================
    (
        'acc-adv-anomaly-rules',
        'Accounting',
        'Advanced',
        'Automated AP/GL Anomaly & Duplicate-Invoice Detection Spec',
        'You are a financial systems controller. I want to run an automated weekly check on our AP bills and GL entries exported from [QUICKBOOKS / XERO / NETSUITE]. Design 8 concrete anomaly rules (duplicate invoice number/amount within 14 days, weekend/round-dollar manual journal entries, vendor bank-change alerts, >20% unit-price variance) and output: (1) the exact SQL or Python/pandas logic for each rule, and (2) the Slack/email exception report layout for our controller.',
        'Claude or ChatGPT',
        true,
        1,
        true
    ),
    (
        'acc-adv-pricing-scenario-model',
        'Accounting',
        'Advanced',
        'Run a 3-Scenario Pricing & Hiring Sensitivity Model',
        'Act as an FP&A advisor. First ask me for: current monthly revenue, gross margin %, fixed monthly overhead, and the fully-loaded cost of a planned hire or price change. Then compute a 3-scenario sensitivity table (Conservative, Base, Upside) showing break-even revenue, payback months, and net margin impact, plus the 2 leading KPIs that tell us within 30 days which scenario we are tracking.',
        'ChatGPT (Data Analysis) or Claude',
        true,
        2,
        true
    ),
    (
        'acc-adv-bonus-board-pack',
        'Accounting',
        'Advanced',
        'Bonus: Automated Monthly Financial Narrative for Lenders or Partners',
        'I will paste our key monthly metrics (Revenue, COGS, OpEx, EBITDA, Cash, AR Aging >60d, AP). Draft a crisp 1-page lender/partner financial narrative with: Highlights, Variance Explanations (flagging any missing context I need to fill in), Cash & Liquidity Outlook, and Next-Month Priorities.',
        'Claude or ChatGPT',
        false,
        3,
        true
    ),
    (
        'acc-adv-bonus-3way-match',
        'Accounting',
        'Advanced',
        'Bonus: 3-Way PO / Receipt / Invoice Variance Prompt',
        'I will paste a Purchase Order, Receiving Log, and Vendor Invoice (text or CSV). Compare line-by-line quantity and unit price, calculate exact dollar variances, flag any unauthorized surcharges or short-ships, and draft a 3-sentence credit-memo request email to the vendor referencing the mismatched line items.',
        'Claude or ChatGPT',
        false,
        4,
        true
    ),

    -- ==================== Operations / Beginner ====================
    (
        'ops-beg-messy-notes-to-sop',
        'Operations',
        'Beginner',
        'Turn Messy Brain-Dump Notes Into a Clean Step-by-Step SOP',
        'You are an operations documentation specialist. I am going to paste a messy brain dump (or voice-memo transcript) of how we perform a recurring task in our business. Turn it into a clean, employee-ready SOP with: (1) Purpose & Trigger (when to run this), (2) Tools & Logins Needed, (3) Numbered Steps (one action per step, bolding exact buttons/fields), (4) Common Mistakes to Avoid, and (5) a 3-item Definition of Done checklist. Ask me to paste my notes now.',
        'ChatGPT or Claude',
        true,
        1,
        true
    ),
    (
        'ops-beg-meeting-action-extractor',
        'Operations',
        'Beginner',
        'Paste Meeting Notes -> Instant Decisions, Owners & Deadlines Table',
        'Act as an executive operations assistant. I will paste raw meeting notes or a call transcript below. Extract ONLY what matters: (1) Key Decisions Made (max 5 bullets), (2) Action Items table with columns [Task, Owner, Due Date, Blocker/Dependency], (3) Open Questions that still need an owner, and (4) a 4-line Slack/email recap message ready to paste to the team. Ready for my notes?',
        'ChatGPT, Claude, or Gemini',
        true,
        2,
        true
    ),
    (
        'ops-beg-bonus-onboarding-plan',
        'Operations',
        'Beginner',
        'Bonus: First-Week New-Hire Onboarding Checklist Generator',
        'Interview me with 3 short questions: the role we are hiring for, the 3 tools they will use daily, and the first small win we want them to complete by Day 5. Then output a clean Day 1 through Day 5 onboarding checklist with a 15-minute daily manager check-in prompt.',
        'ChatGPT or Claude',
        false,
        3,
        true
    ),
    (
        'ops-beg-bonus-delegation-brief',
        'Operations',
        'Beginner',
        'Bonus: 60-Second Crystal-Clear Task Delegation Brief',
        'I am about to hand off a task—"[DESCRIBE TASK IN 2 SENTENCES]"—to a team member. Rewrite it into a crisp delegation brief with: Desired Outcome, Non-Negotiable Constraints, Example of "Great", Check-In Milestone, and Deadline so it gets done right on the first try.',
        'ChatGPT or Claude',
        false,
        4,
        true
    ),

    -- ==================== Operations / Intermediate ====================
    (
        'ops-int-zapier-blueprint',
        'Operations',
        'Intermediate',
        'Map a Manual Copy-Paste Workflow Into a Build-Ready Zapier/Make Spec',
        'You are a no-code automation engineer. First ask me 3 quick questions: (1) what triggers the repetitive task today, (2) which apps we copy data between (e.g., Gmail, Sheets, CRM, Slack), and (3) what edge case usually breaks it. Then output a build-ready Zapier/Make blueprint: Trigger, Filter conditions, Step-by-step field mappings, Error-notification step, and a 5-minute test checklist so I can wire it today.',
        'Claude or ChatGPT',
        true,
        1,
        true
    ),
    (
        'ops-int-bottleneck-audit',
        'Operations',
        'Intermediate',
        'Find Your #1 Weekly Time-Sink With a 5-Question Ops Bottleneck Audit',
        'Act as a lean operations consultant. Ask me 5 rapid-fire questions (one at a time) about where work stalls between intake, scheduling, delivery, and billing in my business. After question 5, output a ranked "Top 3 Automation Quick Wins" table showing: Bottleneck, Weekly Hours Lost, Recommended Fix (Prompt vs. No-Code Automation vs. Template), Setup Time, and First Step to Take Tomorrow Morning.',
        'Claude or ChatGPT',
        true,
        2,
        true
    ),
    (
        'ops-int-bonus-vendor-rfq',
        'Operations',
        'Intermediate',
        'Bonus: Side-by-Side Vendor Quote & SLA Comparison Table',
        'I will paste 2 or 3 vendor proposals/quotes below. Build a side-by-side comparison table across: Total 12-Month Cost, Hidden/Overages Fees, Onboarding Time, Cancellation Terms, and Risk Flags. End with 3 sharp negotiation questions to ask our top choice before signing.',
        'Claude or ChatGPT',
        false,
        3,
        true
    ),
    (
        'ops-int-bonus-weekly-scorecard',
        'Operations',
        'Intermediate',
        'Bonus: 6-Metric Weekly Operations Scorecard Setup',
        'Design a 6-metric weekly operations scorecard for a [BUSINESS TYPE] (covering Lead Response Time, On-Time Delivery, Rework/Error Rate, Capacity Utilization, Cash Collected, and Customer Satisfaction). Give me the exact formula, green/yellow/red target ranges, and a 3-sentence Monday morning review agenda.',
        'ChatGPT or Claude',
        false,
        4,
        true
    ),

    -- ==================== Operations / Advanced ====================
    (
        'ops-adv-agent-architecture',
        'Operations',
        'Advanced',
        'Design a Human-in-the-Loop Internal AI Ops Agent Specification',
        'Act as a principal automation architect. First ask me which internal workflow we want an AI agent to run, what APIs/databases it touches, and what mistakes would be costly. Then output a concise Engineering Spec: (1) Event Trigger & Payload Schema, (2) Deterministic Code Steps vs. LLM Reasoning Steps, (3) Human-Approval Checkpoint design, (4) Idempotency & Retry strategy, and (5) Logging/Alerting metrics to monitor in production.',
        'Claude or ChatGPT',
        true,
        1,
        true
    ),
    (
        'ops-adv-exception-classifier',
        'Operations',
        'Advanced',
        'Build a Structured JSON Exception-Routing Prompt for Make/n8n/APIs',
        'I need an LLM classification step inside an automated operations pipeline for [DESCRIBE INCOMING EVENT OR EMAIL]. Write a production-ready system prompt + strict JSON Schema output (category, priority, confidence_0_to_1, extracted_entities, recommended_action, requires_human_review) plus 5 concrete edge-case test payloads so I can validate deterministic routing before turning it live.',
        'Claude or ChatGPT',
        true,
        2,
        true
    ),
    (
        'ops-adv-bonus-capacity-model',
        'Operations',
        'Advanced',
        'Bonus: Staff Capacity & Demand-Spike Scheduling Formula',
        'I will paste our weekly job/order volume by day-of-week and average labor hours per job. Build a capacity-utilization model that flags overload days (>85% capacity), calculates the exact overtime or contractor hours needed, and outputs a spreadsheet formula set we can reuse every week.',
        'ChatGPT (Data Analysis) or Claude',
        false,
        3,
        true
    ),
    (
        'ops-adv-bonus-incident-postmortem',
        'Operations',
        'Advanced',
        'Bonus: Blameless 1-Page Ops Incident Postmortem & Prevention Checklist',
        'I will paste our timeline notes from an operational miss (late delivery, missed handoff, or system outage). Turn it into a blameless 1-page postmortem: Root Cause (5 Whys), Customer Impact, Immediate Containment, and 3 Permanent System Fixes (with owners and verification tests) so the same failure cannot recur.',
        'Claude or ChatGPT',
        false,
        4,
        true
    )
ON CONFLICT (slug) DO NOTHING;
