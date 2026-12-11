# Sprint 5 Live Verification Runbook & External Platform Submission Packets

**Date:** 2026-12-11
**Scope:** Milestone 1 launch readiness and external review submission packets for Geek-Social (Geek-Social-v2) by Geek @ Your Spot LLC.
**Channels:** YouTube (Project `407646023326`), Meta Facebook Pages & Instagram Professional (App `1952063012160616`), LinkedIn Community Management (App `266799667`).

---

## 0. Pre-Submission Production Smoke Checks (Run First)

Before submitting any of the four external reviews, deploy `GeekBackend` (migrations `0136` through `0139` applied) and `Geek-Social-v2` to production, then verify every public endpoint and readiness probe returns HTTP 200 cleanly.

### 0.1 Public Homepage, Legal Pages, and Crawler Access
Run these checks from any external shell:

```bash
# 1. Public homepage returns HTTP 200 (never 307 to /api/auth/login) and no X-Robots-Tag noindex
curl -sS -D - -o /dev/null https://geek-social.geekatyourspot.com/
curl -sS -D - -o /dev/null https://geek-social.geekatyourspot.com/privacy
curl -sS -D - -o /dev/null https://geek-social.geekatyourspot.com/terms

# 2. Verify Meta and Google verification crawlers receive HTTP 200 with gzip/br encoding
curl -sS -D - -o /dev/null -H "User-Agent: facebookexternalhit/1.1" --compressed https://geek-social.geekatyourspot.com/
curl -sS -D - -o /dev/null -H "User-Agent: meta-externalagent/1.1" --compressed https://geek-social.geekatyourspot.com/privacy
curl -sS -D - -o /dev/null -H "User-Agent: Googlebot/2.1 (+http://www.google.com/bot.html)" --compressed https://geek-social.geekatyourspot.com/

# 3. Verify robots.txt explicitly allows /, /privacy, /terms and blocks app/API/review paths
curl -sS https://geek-social.geekatyourspot.com/robots.txt

# 4. Verify protected routes stay noindex and protected
curl -sS -D - -o /dev/null https://geek-social.geekatyourspot.com/dashboard
curl -sS -D - -o /dev/null https://geek-social.geekatyourspot.com/review/invalid-token
```

Expected results:
- `/`, `/privacy`, `/terms`: HTTP `200`, no `Location` redirect, no `X-Robots-Tag: noindex`.
- `/robots.txt`: allows `/`, `/privacy`, `/terms` for `*`, `Googlebot`, `facebookexternalhit`, and `meta-externalagent`; disallows `/dashboard`, `/planner`, `/accounts`, `/brand`, `/team`, `/post`, `/library`, `/api`, `/review`, `/signed-out`.
- `/dashboard`: HTTP `307` to `/api/auth/login` with `X-Robots-Tag: noindex, nofollow`.
- `/review/invalid-token`: fail-closed invalid link state with `X-Robots-Tag: noindex, nofollow`.

### 0.2 Live Backend Readiness Probe (`GET /api/publishing/readiness`)
Call with a workspace owner/admin GeekOAuth access token carrying `geek-social-v2.manage`:

```bash
curl -sS -H "Authorization: Bearer <GEEK_OAUTH_ACCESS_TOKEN>" \
  https://geek-api.geekatyourspot.com/api/publishing/readiness | jq .
```

Verify every flag before starting live channel proofs:
- `milestone1Ready: true` (or each channel flag `true` for the channel being proven)
- `corePublishingConfigured: true`
- `mediaServer.configured: true`, `mediaServer.reachable: true`, `mediaServer.status: "ready"`
- `dataProtection.repositoryConfigured: true`, `dataProtection.storeReachable: true`, `dataProtection.active: true`
- `tokenProtector.active: true`, `tokenProtector.keyVersioned: true`
- `youTubeQuota.available: true`, `youTubeQuota.quotaDay` matches today's Pacific Time date (`America/Los_Angeles`)

### 0.3 Retired v1 Content Endpoints (`410 Gone`)
Verify the 4 retired legacy v1 endpoints respond `410 Gone` (`legacy_social_content_retired`):
- `GET /api/social/content/sources` -> `410`
- `GET /api/social/content/profile` -> `410`
- `GET /api/social/content/ctas` -> `410`
- `POST /api/social/content/articles/short-posts` -> `410`

---

## 1. Google OAuth Sensitive-Scope Verification (`youtube.force-ssl`, Project `407646023326`)

**Console:** Google Cloud Console -> Project `geekatyourspot-geek-social` (`407646023326`) -> Google Auth Platform -> Verification Center.

### 1.1 Pre-Flight Checklist
- [ ] **Google Search Console domain ownership verified** for top private domain `geekatyourspot.com` (DNS TXT record) under the same Google account that owns Project `407646023326`.
- [ ] **Authorized domains** on OAuth Consent Screen contains `geekatyourspot.com`.
- [ ] **Application home page:** `https://geek-social.geekatyourspot.com/` (static HTTP 200, no login redirect, describes Geek-Social and links Privacy Policy and Terms of Service on the same domain).
- [ ] **Application privacy policy link:** `https://geek-social.geekatyourspot.com/privacy` (contains exact Google API Services User Data Policy + Limited Use statement, plus links to Google Privacy Policy, Google Security Settings revocation page, and YouTube Terms of Service).
- [ ] **Application terms of service link:** `https://geek-social.geekatyourspot.com/terms` (states users agree to be bound by the YouTube Terms of Service).
- [ ] **Authorized redirect URI:** `https://geek-social.geekatyourspot.com/connect/youtube/callback`.
- [ ] **Requested scope (only one):** `https://www.googleapis.com/auth/youtube.force-ssl`.

### 1.2 Copy-Pasteable Scope Justification Text
Paste directly into the Google OAuth Verification form for `https://www.googleapis.com/auth/youtube.force-ssl`:

> Geek-Social (operated by Geek @ Your Spot LLC) is a multi-channel content planning and publishing application for small businesses and marketing teams. Users explicitly connect a YouTube channel they own or manage in order to publish human-approved YouTube Shorts and videos, schedule future publish times (publishAt), upload custom thumbnails, and verify upload completion on their channel.
>
> We request the single scope https://www.googleapis.com/auth/youtube.force-ssl because YouTube Data API v3 requires it to read the authenticated user's owned channel metadata (channels.list mine=true), upload user-approved videos and Shorts (videos.insert), attach custom thumbnails (thumbnails.set), and verify published video status (videos.list). Every upload requires explicit human review and approval inside the user's workspace before any API write occurs; Geek-Social never posts automatically without user approval, never aggregates customer data across workspaces, and never uses YouTube or Google user data to train AI models.
>
> Refresh tokens are encrypted at rest with workspace-bound AES-256-GCM and immediately revoked via https://oauth2.googleapis.com/revoke when a user disconnects their channel. Users may also revoke access at any time via Google Security Settings (https://security.google.com/settings/security/permissions).

### 1.3 Demo Video Shot List (Unlisted YouTube Video for Google Trust & Safety Reviewer)
Record in 1080p, English narration or clear on-screen captions, no jump cuts during OAuth:
1. **Shot 1 (0:00-0:20) Public Homepage & Legal Pages:** Open `https://geek-social.geekatyourspot.com/` in an incognito browser, show the public product description (no redirect), click `Privacy Policy` (`/privacy`) and scroll to the Google Limited Use disclosure + Google Security Settings link, then show `Terms of Service` (`/terms`).
2. **Shot 2 (0:20-0:45) Sign In & Accounts Page:** Click `Sign in`, complete GeekOAuth login, open `/accounts`, and click `Connect YouTube channel`.
3. **Shot 3 (0:45-1:30) OAuth Consent Screen (URL Bar Clearly Visible):** Show the full `accounts.google.com` browser address bar containing `client_id=...`, `redirect_uri=https://geek-social.geekatyourspot.com/connect/youtube/callback`, and `scope=https://www.googleapis.com/auth/youtube.force-ssl`. Click through the unverified-app warning (if shown), grant permission, and land back on `/connect/youtube/callback` -> `/accounts` showing the connected channel name.
4. **Shot 4 (1:30-2:30) Human-Approved Short Upload:** Open `/planner`, select an approved `short_video` draft, review the YouTube title, description, explicit `Made for Kids` (`false`) and `Altered/Synthetic Content` disclosures, and privacy status (`private` or `unlisted` / scheduled `publishAt`), then schedule/release it. Show the live upload appearing in YouTube Studio on that exact channel.
5. **Shot 5 (2:30-3:00) Disconnect & Revocation:** Return to `/accounts`, click `Disconnect` on the YouTube channel, confirm the channel is removed from Geek-Social and show `https://security.google.com/settings/security/permissions` confirming Geek-Social's Google access is revoked.

---

## 2. YouTube API Services Compliance Audit & Quota Extension Form

**Form:** YouTube API Services - Audit and Quota Extension Form (Project `407646023326`).

### 2.1 Live Proof Checklist (Complete Before Submitting Audit Form)
- [ ] **Public video upload:** Schedule/release an approved Short with `privacy = public`, verify YouTube watch URL is returned and stored in `geek_publishing.posts.platform_post_id`.
- [ ] **Scheduled `publishAt` upload:** Schedule an approved Short with future UTC `publishAt` (sent to YouTube as `privacyStatus: "private"` + `publishAt`), verify YouTube Studio displays it as Scheduled at the exact timestamp.
- [ ] **Custom thumbnail upload:** Verify `thumbnails.set` succeeds for a channel-verified YouTube account via `POST /api/social/accounts/{id}/videos/thumbnail` (JPEG/PNG <= 50 MB).
- [ ] **Shared quota ledger proof:** Verify `GET /api/publishing/readiness` increments `youTubeQuota.projectUploadsUsed` and `youTubeQuota.projectUnitsUsed` (+1,600 units per upload) on the Pacific Time `quotaDay`, and confirm fail-closed refusal `PLATFORM_DAILY_QUOTA_REACHED` when cap is reached.

### 2.2 Shared Quota Ledger Documentation (Attach/Summarize in Audit Form)
- **Single Cloud Project:** All workspaces share Google Cloud Project `407646023326` (we never create extra projects to bypass quota).
- **Atomic Ledger:** `geek_publishing.youtube_quota_ledger` (SQL migration `0139_publishing_polish_and_quota.sql`) tracks `uploads_used` and `units_used` keyed by `(quota_day, workspace_id)` using the `America/Los_Angeles` Pacific Time day boundary (matching YouTube's midnight PT reset).
- **Fail-Closed Pre-Upload Reservation:** `YouTubeQuotaGuard.ReserveUploadAsync` atomically reserves `1` upload and `1,600` units before `YouTubeShortPublisher` opens a Google resumable upload session.
- **Default Caps:** Project-wide `100` uploads/day and `10,000` units/day; per-workspace fair-share cap `20` uploads/day and `3,200` units/day so one customer cannot starve other tenants.
- **Requested Quota Extension Target:** Start with `50,000` units/day (supports ~30 uploads/day + status/channel reads across active Milestone 1 workspaces) and scale with verified customer count.

### 2.3 Copy-Pasteable Compliance Audit Answers
- **Data Storage & Refresh/Purge Policy:** Geek-Social stores only the YouTube channel ID, channel title, encrypted refresh token, and user-created post metadata (title, description, video ID, scheduled/published timestamps). Connected engagement/log rows are automatically purged on a rolling 30-day schedule via `RetentionPurgeWork` (single-shot daily job on `Scheduler.cs`; zero polling). Refresh tokens are never shared and are immediately revoked via `https://oauth2.googleapis.com/revoke` on channel disconnect.
- **Required Disclosures:** `https://geek-social.geekatyourspot.com/privacy` explicitly discloses YouTube API Services usage, adheres to the Google API Services User Data Policy (Limited Use), links to Google's Privacy Policy, YouTube's Terms of Service, and Google Security Settings (`https://security.google.com/settings/security/permissions`), and informs users that deleting Geek-Social data does not delete YouTube data. `https://geek-social.geekatyourspot.com/terms` binds users to the YouTube Terms of Service (`https://www.youtube.com/t/terms`).
- **No Unapproved Derived Data / Zero AI Training:** YouTube API data is strictly isolated per workspace, never aggregated across customers, never resold, and never used to train AI models.
- **Required Minimum Functionality (RMF):** Every upload exposes explicit user-selectable YouTube title (1-100 chars, `<`/`>` blocked), description (<= 5,000 chars), privacy status (`public` / `unlisted` / `private`), optional `publishAt`, `madeForKids` boolean, and `alteredContent` (synthetic media) boolean before upload.

---

## 3. Meta Business Verification + App Review (Advanced Access) + Data Use Checkup

**App:** `geekatyourspot-app` (Meta App ID `1952063012160616`, Graph API v27.0, Facebook Login for Business, Geek @ Your Spot LLC Business Portfolio).

### 3.1 App Dashboard Settings Checklist
- [ ] **Business Verification:** Complete Geek @ Your Spot LLC verification in Meta Business Portfolio.
- [ ] **App Domains:** `geek-social.geekatyourspot.com`, `geek-api.geekatyourspot.com`.
- [ ] **Site URL:** `https://geek-social.geekatyourspot.com/`.
- [ ] **Privacy Policy URL:** `https://geek-social.geekatyourspot.com/privacy`.
- [ ] **Terms of Service URL:** `https://geek-social.geekatyourspot.com/terms` (required to switch to Live Mode).
- [ ] **Data Deletion Request URL:** `https://geek-api.geekatyourspot.com/api/social/webhooks/meta/data-deletion` (fallback instructions anchor: `https://geek-social.geekatyourspot.com/privacy#delete`).
- [ ] **Deauthorize Callback URL:** `https://geek-api.geekatyourspot.com/api/social/webhooks/meta/deauthorize`.
- [ ] **Valid OAuth Redirect URI:** `https://geek-social.geekatyourspot.com/connect/meta/callback`.
- [ ] **Facebook Login for Business Configuration:** Verify `PUBLISHING_META_LOGIN_CONFIG_ID` is a user-access-token configuration granting only the permissions actually requested and used (requesting any unused permission fails App Review!).
- [ ] **App Icon (1024x1024), Business Email, Category:** Set in App Basic Settings.

### 3.2 Live Proof Checklist (Run in Development Mode with App Role Account First)
- [ ] **Facebook Page Connect & Task Check:** Connect a test Facebook Page via `/accounts`; verify `MetaPagesConnector` checks `CREATE_CONTENT` task and stores `platform_user_id` from `debug_token`.
- [ ] **Facebook Page Text Post + First Comment:** Approve & release a text post with `first_comment_text`; verify main post ID and chained comment (`POST /{postId}/comments`) both appear on the Page and `first_comment_status = published`.
- [ ] **Facebook Page Graphic Post:** Approve & release a JPEG/PNG graphic (`<= 10 MB`).
- [ ] **Facebook Page Reel:** Approve & release a `short_video` Reel via `ReelPrepareWork` + `FacebookReelPublisher`.
- [ ] **Instagram Professional Graphic Post:** Approve & release a JPEG (`<= 8 MB`, aspect `0.8..1.91`, no caption URLs).
- [ ] **Instagram Professional Reel:** Approve & release a Reel scheduled `>= 30 min` ahead.
- [ ] **Instagram Multi-Image Carousel (`carousel_images`):** Approve & release a 2-10 slide carousel; verify `content_publishing_limit` check runs first, child containers (`is_carousel_item=true`) + parent `CAROUSEL` container complete within max 5 checks, and carousel publishes live.
- [ ] **Live Meta Data Deletion & Deauthorize Callback Proof:**
  1. Connect a test Page + linked Instagram Professional account.
  2. Trigger "Remove App" / Data Deletion from Facebook Settings -> Business Integrations (or Meta App Dashboard test tool).
  3. Confirm `POST /api/social/webhooks/meta/data-deletion` verifies `X-Hub-Signature` / `signed_request` HMAC-SHA256, matches `user_id` against `social_accounts.platform_user_id` (settling the `debug_token` vs callback `user_id` parity check!), deletes both `geek_social` AND `geek_publishing` rows (`accounts_removed > 0`, NOT `nothing_found`), and returns `{ url, confirmation_code }`.
  4. Open `GET https://geek-api.geekatyourspot.com/api/social/webhooks/meta/data-deletion-status?code=<confirmation_code>` and verify `status: "completed"` with `accounts_removed >= 1`.
- [ ] **Open Checks M1-M5 & I6:**
  - **M1:** Confirm replying as the Page works on live Graph API v27.0 (Milestone 3 engagement prep).
  - **M2:** Confirm which exact permission (`pages_read_engagement` vs `pages_read_user_content`) reads Page comments.
  - **M3:** Confirm whether `feed` webhook delivers in Development mode or requires Live mode.
  - **M4 / I6 (AI Service Provider Agreement):** Execute / retain zero-training Data Processing Agreements (DPAs) with every configured LLM provider before sending any Meta user comment text to an AI provider; until verified, keep comment AI triage cleared only for explicitly consented workspaces.
  - **M5:** Confirm whether removing a Page admin role invalidates the Page token (and confirm `needs_reconnect` triggers on Meta error codes 10, 190, 200-299).

### 3.3 App Review Screencast Shot List (Advanced Access)
Note: Provide a dedicated **non-personal** Geek-Social reviewer account (never personal Facebook credentials) and ensure at least one successful API call per requested permission within the last 30 days.

| Permission | Screencast Requirement |
|---|---|
| `public_profile` | Required for Facebook Login for Business in Live Mode: show clicking `Connect Facebook / Instagram` in `/accounts` and completing Meta Login. |
| `pages_show_list` | Show the Page selection dialog listing the Pages the reviewer manages after OAuth callback. |
| `pages_manage_posts` | Show approving a draft in `/planner`, publishing text + graphic + Reel + first comment to the selected Page, and viewing the live post on Facebook. |
| `pages_manage_metadata` | Show Page webhook subscription on connect and clean unsubscription on Disconnect in `/accounts`. |
| `pages_read_engagement` & `pages_manage_engagement` | Only include in Milestone 1 submission if used for first-comment chaining / engagement; drop any permission not exercised in the screencast so review is not rejected for unused permissions. |
| `instagram_basic` | Show discovering and linking the Professional Instagram account attached to the Facebook Page during connect. |
| `instagram_content_publish` | Show publishing a graphic and a multi-image carousel (`carousel_images`) from `/planner` to the linked Instagram Professional account and verifying it live on Instagram. |
| `business_management` | Show Business Portfolio / Page asset discovery during Facebook Login for Business connect. |

### 3.4 Annual Data Use Checkup & Data Protection Assessment
- Schedule recurring calendar reminders (60-day completion window once Meta enrolls the app).
- Confirm zero-retention/30-day purge (`RetentionPurgeWork`), live Data Deletion callback health, and zero cross-tenant aggregation remain green.

---

## 4. LinkedIn Community Management Dev Proof & Standard Tier Application (App `266799667`)

**App:** LinkedIn App `266799667` (Verified by Geek @ Your Spot LLC Company Page Super Admin; Community Management API is the sole product; `Linkedin-Version: 202610`, `X-Restli-Protocol-Version: 2.0.0`).

### 4.1 Live Development Tier Proof Checklist (Run Immediately Once Dev Tier Approves)
- [ ] **Company Page Connect:** Connect the Geek @ Your Spot LLC LinkedIn Page via `/accounts` (`https://geek-social.geekatyourspot.com/connect/linkedin/callback`). Verify `organizationAcls` (`role=ADMINISTRATOR`, `state=APPROVED`) returns the org URN and name.
- [ ] **Org Page Text Post + First Comment Chaining:** Approve & release an `authority_post` with `first_comment_text` and UTM-tagged `link_url`. Verify `POST /rest/posts` returns `x-restli-id` (`urn:li:share:...` or `urn:li:ugcPost:...`) and chained `POST /rest/socialActions/{postUrn}/comments` posts the first comment (`first_comment_status = published`).
- [ ] **Org Page Graphic Post:** Approve & release a graphic via binary image upload (`POST /rest/images?action=initializeUpload` + PUT bytes + `POST /rest/posts`).
- [ ] **Org Page PDF Carousel:** Approve & release a `carousel_pdf` (<= 100 MB, <= 300 pages) via `LinkedInDocumentUploader` (`POST /rest/documents?action=initializeUpload`) + `POST /rest/posts`.
- [ ] **Member Profile Publish:** Connect a personal LinkedIn profile (`/connect/linkedin-profile/callback`, `openid profile w_member_social`) and publish a text post + graphic post as `urn:li:person:{sub}`. Confirm `/rest/posts` accepts the member token cleanly.
- [ ] **L4 Refresh Token Check:** Inspect the live OAuth token exchange response (redacted metadata only: `expires_in`, presence of `refresh_token`, `refresh_token_expires_in`). Confirm whether LinkedIn Community Management issues a 365-day refresh token or 60-day access token only; confirm `needs_reconnect` surfaces cleanly on `401`/`403` token invalidation.
- [ ] **L5 Compliance Hold for Comments:** Confirm `RetentionPurgeWork` enforces the 48-hour LinkedIn comment text purge and 24-hour commenter profile purge, and keep LinkedIn comment text blocked from third-party AI providers until Standard Tier and legal review confirm compliance.

### 4.2 Standard Tier Application & Downloadable Screen Recording Checklist
Important: LinkedIn does not allow a rejected Community Management app to reapply on the same app ID. Verify every item below before submitting Standard Tier:

- [ ] **Valid Privacy Policy URL:** `https://geek-social.geekatyourspot.com/privacy` (HTTP 200, explicitly states LinkedIn 48h comment / 24h commenter profile retention purge and zero cross-tenant aggregation).
- [ ] **Verified Organization Website & Domain:** `https://geek-social.geekatyourspot.com/` and `https://geekatyourspot.com/` (owned by Geek @ Your Spot LLC, zero LinkedIn or Microsoft logos/names in our app name or branding).
- [ ] **Reviewer Test Credentials:** Dedicated non-personal Geek-Social workspace account credentials provided in the application notes.
- [ ] **Downloadable Screen Recording (MP4, 1080p, no watermarks, direct download link or upload):**
  1. **Use Case 1 - Page Management:** Sign in -> `/accounts` -> Connect LinkedIn Company Page (full OAuth flow) -> `/brand` (show Brand Brain copy guardrails) -> `/planner` (show approval workflow: Submit for Review -> Approve) -> publish text + graphic + PDF carousel + first comment -> show published posts live on the LinkedIn Company Page -> show Disconnect in `/accounts`.
  2. **Use Case 2 - Profile Management:** Connect LinkedIn Member Profile (`w_member_social`) -> approve and publish a profile post -> show the published post live on the member's LinkedIn profile -> show Disconnect in `/accounts`.
  3. **Use Case 3 - Data Retention & Human Control:** Briefly show approval audit log and note that every post requires explicit human approval and LinkedIn comment/profile retention is automatically purged on 48h/24h timers.
