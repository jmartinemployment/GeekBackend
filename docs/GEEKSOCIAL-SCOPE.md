# GeekSocial scope

GeekSocial is a social media management product for small businesses. It is paid, multi-tenant and multi-platform: never a Facebook-only tool. The scope comes from research into 22 tools, in `docs/market-research-2026-11-18/`. The plan of work, with its phases and open decisions, is `geek-social/plans/geek-social-roadmap-2026-11-18.md` (revision 3, frozen 2026-11-18).

## Requirements

- **Connecting accounts:** GeekSocial owns the app on each network, and a tenant connects by signing in, as the researched tools do. Onboarding is a multi-step setup form.
- **Networks:**
  - Facebook, Instagram, LinkedIn (page and profile), Google Business Profile, X, TikTok, YouTube and Pinterest.
  - Nextdoor: no fully automated publishing exists. Jeff, 2026-11-29: "Nextdoor is an odd ball, because no fully automated workflow exists, only a plug-in." Nextdoor's Publish API is closed beta by application and its form excludes promoting a business, so it may never be granted for GeekSocial's use; the only open route is Nextdoor's Share Plugin, which a person completes. On 2026-11-18 Jeff chose not to use the plugin, expecting an API ("I have no reason to spend money on the plugin option, because an API is forthcoming"). Whether Nextdoor becomes a prepare-and-hand-off flow (GeekSocial writes and approves the post; a person completes it on Nextdoor; it is never shown as published) or is dropped from scope is deferred. Jeff, 2026-11-29: "Because Nextdoor can not be a normal connector, it will be decided after all other social media connectors have been implemented." Nothing is built, and no work on Nextdoor starts before every other connector is implemented.
- **Email:** what Constant Contact and Mailchimp do: subscriber lists, campaigns, sending, and email ↔ social repurposing.
- **Ads:** in scope, added 2026-11-28 at the owner's direction. What ads covers (which networks, whether GeekSocial creates, launches or only reports on them) is not decided. The Meta app already has the Marketing API use case, and its login configuration already requests `ads_management`, `ads_read`, ad accounts, pixels and catalogs; those stay.
- **Billing:** a paid SaaS through PayPal.
- **AI:**
  - **Replaceable provider:** GeekSocial reaches its AI through one interface, and the provider is chosen by configuration: Anthropic, OpenAI, Gemini, Perplexity, Groq or another.
  - **No default in code:** no provider is a default in code. Which one GeekSocial launches with is decided before launch, on cost per reply.
  - **What the AI does:** it drafts replies and post copy.
  - **Call limit:** a comment goes to the model at most twice per reply.
- **Consent:**
  - Today, changing AI provider needs no new consent from tenants.
  - Once GeekSocial is in production, tenants are notified of a provider change and given a choice.
- **Approval, for now:** today a person approves every reply and every post before it is sent, and nothing sends by itself. This is temporary; the goal is autonomous posting (Jeff, 2026-11-28: "For now I approval, the goal is autonomously"; again 2026-12-01). The approval step stays until Jeff says to remove it, and each network's terms are read again before anything sends without it.
- **Data:** comments are purged after 30 days. Content is never aggregated across tenants or used for training.

## Target scope and where it stands (2026-11-18)

| Area | Target | Built |
|---|---|---|
| Networks | The list above | Facebook Pages and Instagram. LinkedIn (page and profile) and the YouTube connect are built and have not yet been run against the real networks |
| Onboarding | Business, plan and payment, AI terms, connect networks, invite team | Business name and AI terms |
| Publishing | Composer with per-network versions, media, scheduling, calendar, queue and time slots, drafts, first comment, RSS | Link, text, picture and video posts by each network's rules, one form for several accounts, posts held and sent at a chosen time, a Planner. No sending of a video to YouTube |
| Content categories and recycling | Categories with time slots, evergreen re-queue, expiry | None |
| Approvals | Autonomous in the end; until then every post and reply approved by a person, multi-step, client approval link | Replies only, one person |
| AI provider | Chosen by configuration; clearance per provider and platform | Anthropic, OpenAI, Gemini, Perplexity and Groq clients behind one interface, chosen by `LlmProviders__DefaultProvider` and that provider's `LlmProviders__{Section}__Model`; GeekSocial's key is its own setting, named `GeekSocial`. Clearance is stored as `provider:platform` pairs. Only the provider whose key is set is proven live |
| AI content | Per-network versions from one source; brand voice; email versions | Suggested copy for one link post, short posts from an article, and a video script from one Content Creator page |
| Inbox | Comments, DMs, mentions, reviews across networks; assignment, saved replies, labels, hide and delete; AI drafts, which a person approves for now | Facebook comments; Like |
| Reviews | Google Business Profile and Facebook | None |
| Email | Lists with consent, sign-up forms, campaigns, drip campaigns, sending, unsubscribes, bounces, reports, email ↔ social | None |
| Analytics | Per-network and cross-network, PDF, scheduled report emails | Each tenant's own counts and failures on Activity; no network analytics |
| Team and agency | Members, roles, invitations; brands later | One owner per tenant |
| Billing | PayPal subscriptions by tier | None |
| Ads | In scope (2026-11-28); what it covers is open | None |
| Listening, link-in-bio | Not planned yet | None |

The "Built" column changes as the roadmap's phases ship. Update it in the same commit as the code.
