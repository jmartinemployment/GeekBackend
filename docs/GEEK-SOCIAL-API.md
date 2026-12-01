# GeekSocial API (GeekAPI, `api/social/*`)

The routes the GeekSocial screen calls. Every route below needs a GeekOAuth access token carrying
the scope `geeksocial.manage` (policy `GeekSocialManage`); a token without it gets 403. The webhook
routes under `api/social/webhooks/*` are the platforms' and are not listed here.

**Tenants.** GeekSocial is multi-tenant. A signed-in person owns one tenant, made by `POST /api/social/tenant`
and never on the way past a read. Every route below except the tenant routes answers `403 forbidden`
("Sign up for GeekSocial before using it.") until they have one, and reads and writes only that tenant's
accounts, drafts, comments, posts and audit rows. A row of another tenant answers `404 not_found`, the same
as a row that does not exist. A comment reaches the AI only after the tenant has accepted the AI terms; until
then it is held as `blocked_no_clearance` and is never sent to the model.

**Cross-tenant tests gate every release.** `GeekBackend.Tests/Social/SocialRouteTenantIsolationTests.cs` calls every
route below as one tenant's person with another tenant's ids, over the real services and a store that keeps two
tenants apart as GeekRepository's SQL does. Another tenant's id answers exactly as an id that exists nowhere, nothing of
theirs changes, the store is never asked for their tenant, and nothing reaches the platform or the AI provider. A route
added to `SocialController` fails `Every_route_on_the_controller_is_in_the_route_table_once` until it is put in that
table. Joining a live-update group is tested in `SocialTenantIsolationTests.cs`. The tenant filter in GeekRepository's
own SQL is tested only by the integration tests, which run with `TEST_DATABASE_URL` and not in CI.

**Billing.** GeekSocial is a paid SaaS, and tenants pay through PayPal. Nothing checks payment yet:
`POST /api/social/tenant` creates a tenant for any person whose token carries the scope.

**Platforms.** GeekSocial is multi-platform. In scope:
- Facebook, Instagram, LinkedIn (page and profile), Google Business Profile, X, TikTok, YouTube and Pinterest.
- Nextdoor is not a connector: no fully automated publishing exists (see `GEEKSOCIAL-SCOPE.md`). Whether it becomes a person-completed hand-off or is dropped is deferred until every other connector is implemented (Jeff, 2026-11-29). No route exists for it.

Built: Facebook Pages and Instagram (Meta's sign-in), LinkedIn company Pages, a LinkedIn profile, and the YouTube connect. `platform` is `facebook` in most examples below because the answers have the same shape on every network. LinkedIn and YouTube have not yet been run against the real networks. GeekSocial owns the app on each network, and a tenant connects by signing in. The scope is in `docs/GEEKSOCIAL-SCOPE.md`; the plan of work is `geek-social/plans/geek-social-roadmap-2026-11-18.md`.

**What this page describes.** This page documents the API as built. The AI provider is replaceable, auto-send is removed, status is per tenant, every route checks the tenant, `posts/copy` the AI terms too, the capability matrix is served to the post form, post copy names the tenant's business, and every route has cross-tenant tests (roadmap Phase 0, items 1 to 7, built).

| Route | What it does |
|---|---|
| `GET /api/social/tenant` | The person's tenant `{ id, ownerUserId, name, aiConsentAcceptedAt, createdAt }`, or 404 before sign-up. |
| `POST /api/social/tenant` | Signs up. Body `{ "name": "..." }`. 409 when the person already has a tenant. |
| `POST /api/social/tenant/ai-terms` | Records that the tenant accepted the AI terms. The first acceptance stands. |

Not built yet: the check that the person has a confirmed email and phone before connecting an account (it needs
GeekOAuth to say so).

JSON is camelCase. Times are UTC ISO 8601. Every failure is answered with

```json
{ "error": "what went wrong, for a person to read", "code": "a SocialFailureCodes value" }
```

and this status: `invalid_request` 400, `forbidden` 403, `not_found` 404, `conflict` 409,
`not_supported` 422, `rate_limited` 429, `token_invalid` 409, `clearance_required` 409, anything else
503. A Reviewer refusal is 422 with code `review_refused` and the rules broken:

```json
{ "error": "The text breaks: em_dash, unapproved_link.", "code": "review_refused", "violations": ["em_dash", "unapproved_link"] }
```

No route ever returns a token. Comment text and commenter names appear only in the comment views,
and are null once their retention has run out.

## Status

`GET api/social/status`, for the signed-in person's tenant (403 before sign-up, like every other route).

```json
{
  "comments": { "undecided": 0, "replyNeeded": 0, "noReplyNeeded": 0, "blockedNoClearance": 0, "failed": 0 },
  "drafts": { "pending": 0, "approved": 0, "sending": 0, "sent": 0, "failed": 0, "rejected": 0 },
  "failures": [ { "step": "create a draft", "code": "store_unavailable", "at": "...", "forEveryTenant": false } ],
  "aiProvider": { "id": "anthropic", "name": "Anthropic", "model": "<model>", "apiKeySet": true },
  "clearedPlatforms": ["facebook"],
  "metaConfigured": true,
  "sendLimits": { "repliesPerAccountPerHour": 30, "coolDownMinutes": 15 }
}
```

`comments` and `drafts` count the rows GeekRepository holds for this tenant and no other: comments by what triage
decided (`undecided` is waiting for it), drafts by status. `failures` are the steps GeekSocial could not complete,
newest first, at most 50, kept 30 days in `geek_social.step_failures` (migration 0073) and deleted by the retention
purge: this tenant's own, and those that belong to no one tenant (`forEveryTenant`: startup recovery, the purge, a
list across tenants), which carry only the step, the code and the time. `code` is a failure code, `unexpected_error`
for a step that threw (the log has the exception), or `unknown` for a failure that came back without a code. A
failure the store could not keep is logged as an error of its own. A status read the store cannot answer fails
(503); it is never answered with zero counts.

`aiProvider` is the provider GeekAPI is set to call, or `null` when none is set. `model` is `null` when no
model is set; the key is never returned, only whether it is set. `clearedPlatforms` are the platforms cleared
to send comment text to that provider, so it is empty when no provider is set.

## Accounts

`GET api/social/accounts` returns a list of accounts:

```json
{ "id": "uuid", "platform": "facebook", "platformAccountId": "1234", "displayName": "Geek @ Your Spot",
  "status": "connected | reconnect_required", "sendsDisabled": false,
  "tokenExpiresAt": null, "connectedAt": "..." }
```

`PUT api/social/accounts/{id}/settings` with `{ "sendsDisabled": true }` pauses (or with `false` resumes) every send
from the account, and returns the account. It is the account's only setting: nothing sends by itself today, and a person
approves every reply (temporary: see "Approval, for now" in `GEEKSOCIAL-SCOPE.md`). A body with any other field, such as the removed `autoSendCategories`, is refused (400)
rather than half-applied.

`POST api/social/accounts/{id}/resync` reads the comments under the account's stored posts and stores
any the webhooks missed. Returns `{ "postsRead": 3, "commentsRead": 40, "stored": 2 }`. For a LinkedIn Page this is the
only way comments arrive (see the LinkedIn section).

`DELETE api/social/accounts/{id}` disconnects the account. Meta is told to stop sending the Page's events first,
while GeekSocial still holds a token to say so with; then, in one transaction, the account's action rows, reply
drafts, comments and posts are deleted, and the account with its encrypted token. Nothing is kept. Returns
`{ "accountId", "displayName", "platform", "subscriptionRemoved", "subscriptionNote", "accessRevoked", "accessNote",
"deleted": { "replyDrafts", "comments", "posts", "actionRows" } }`. When Meta did not confirm the removal (the account
needed reconnecting, the token could not be used, Meta refused or was unreachable), the deletion still happens and
`subscriptionRemoved` is `false` with `subscriptionNote` saying why. An account that was never subscribed (Instagram, a
LinkedIn Page, a YouTube channel) has `subscriptionRemoved` `true` with `subscriptionNote` saying nothing was subscribed;
no platform is called for it. `accessRevoked` is `null` except for a YouTube channel, whose Google sign-in is revoked
(`POST https://oauth2.googleapis.com/revoke`, token in the form body) before the deletion, as YouTube's Developer
Policies require: `true` when Google confirmed, `false` with `accessNote` when it did not, when the channel needed
reconnecting, or when another connected channel of the same customer holds the same Google sign-in (revoking it would
cut that channel off, so it is kept and named). A deletion that fails is `503` and leaves everything as it was. Another
tenant's account is `404`. The Meta deauthorize and data-deletion callbacks are in the next section.
callback addresses and a way to find a tenant from a Meta user id.

## Meta deauthorize and data deletion

Public routes Meta calls; `ApiKeyMiddleware` lets exactly these paths through and the `signed_request` in each POST
(form-encoded) is checked against `GEEK_SOCIAL_META_APP_SECRET` (HMAC-SHA256, constant-time) before it is read.
A request that fails the check deletes nothing: `403` for a bad signature, `400` for a malformed one, `503` when the
app secret is not set.

- `POST api/social/webhooks/meta/data-deletion` deletes every account (Facebook Pages and Instagram accounts) the named Meta user authorized, for every tenant,
  with its comments, drafts, posts, action rows and token, and answers Meta's JSON `{ "url", "confirmation_code" }`.
- `POST api/social/webhooks/meta/deauthorize` does the same when a person removes the app, with no code.
- `GET api/social/webhooks/meta/data-deletion-status?code=...` shows `status` (`completed` or `nothing_found`),
  `requested_at` and `accounts_removed`. It holds no user id, tenant or name, and the record is deleted after 30 days.

Meta names the person only by an app-scoped user id. At connect GeekSocial reads that id from Meta's `debug_token` for
the login and stores it on each account (`social_accounts.platform_user_id`, migration 0096). An account connected before
that has no id, and a callback cannot find it. A callback that finds nothing is never answered as a deletion: the
status is `nothing_found` and a step failure `no_account_for_meta_user` is recorded for the status page, because the
owner then has to disconnect that account from the Accounts page.

**Unverified:** that the `user_id` in Meta's callbacks is the same id `debug_token` returns for a Facebook Login for
Business token. Meta's pages describe `user_id` as the app-scoped id; nothing has been run against a real login. The
first real connect and a test deletion from the Meta dashboard settle it.

**To do in the Meta app dashboard (Jeff):** set the Data Deletion Request URL to the data-deletion route and the
Deauthorize Callback URL to the deauthorize route, on the deployed GeekAPI host.

## Connecting a Facebook Page

1. `POST api/social/connect/meta/start` with `{ "redirectUri": "https://geek-social.geekatyourspot.com/connect/meta/callback" }`
   returns `{ "authorizationUrl": "https://www.facebook.com/..." }`. Send the browser there. A person who has not
   signed up is refused 403, as on every route, so a connect cannot start with nowhere to put the account.
2. Meta sends the browser back to `redirectUri` with `?code=...&state=...` (or `?error=...`).
3. `POST api/social/connect/meta/complete` with `{ "code": "...", "state": "...", "redirectUri": "<the same address>" }`
   returns `{ "accounts": [ <account>, ... ], "subscriptions": [ { "accountId": "uuid", "active": true } ], "notices": [ "..." ] }`.

**Instagram comes with the Page login.** For each Page the login granted, GeekAPI reads the Instagram professional
account linked to it (`GET /{page-id}?fields=instagram_business_account{id,username}`, with the Page's token) and, when
there is one, stores it as a second account with `platform` `instagram` and the Page's token. This needs the login to
grant `instagram_basic` and `instagram_content_publish`. A login that does not grant them still connects its Pages, and
`notices` says, in words, that no Instagram account was connected and which permission is missing. A Page with no linked
Instagram account is connected, and `notices` names the Page and says to link the account in Meta and connect again. A Page whose Instagram link Meta would not read is connected
without it, and `notices` names the Page and why. `notices` is empty when nothing was left out. An Instagram account's
subscription is `active: false`: GeekSocial reads Page notifications only, and no Instagram event is subscribed.

The state is valid for 15 minutes and only for the signed-in user who started it. The redirect
address must be listed under "Valid OAuth Redirect URIs" in the Meta app.

## Connecting a LinkedIn company Page

Built and unit-tested against LinkedIn's documented answers; **not yet proven against LinkedIn**. The app exists
(2026-12-01: verified by the Geek @ Your Spot LLC Page, Community Management Development tier requested, waiting for
LinkedIn) and GeekAPI has its two keys; connecting works only once LinkedIn grants access. While GeekAPI lacks `GEEK_SOCIAL_LINKEDIN_CLIENT_ID` and
`GEEK_SOCIAL_LINKEDIN_CLIENT_SECRET`, both routes answer `not_configured`, naming the missing variables.

1. `POST api/social/connect/linkedin/start` with `{ "redirectUri": "https://geek-social.geekatyourspot.com/connect/linkedin/callback" }`
   returns `{ "authorizationUrl": "https://www.linkedin.com/oauth/v2/authorization?..." }`. It asks for
   `w_organization_social`, `rw_organization_admin`, `r_organization_social_feed` and `w_organization_social_feed` (the
   last two are the scopes LinkedIn's Comments and Reactions pages name; the LinkedIn app must be granted all four).
2. LinkedIn sends the browser back to `redirectUri` with `?code=...&state=...` (or `?error=...`).
3. `POST api/social/connect/linkedin/complete` with `{ "code": "...", "state": "...", "redirectUri": "<the same address>" }`
   answers as the Facebook connect does. Each company Page the person is an approved ADMINISTRATOR of
   (`GET /rest/organizationAcls?q=roleAssignee&role=ADMINISTRATOR&state=APPROVED`) is stored as an account with `platform`
   `linkedin_organization`, its numeric organization id and its `localizedName`, holding the person's token.

- A sign-in whose token answer does not grant all four scopes is refused `forbidden`, naming the missing ones.
- A login that administers no Page is refused `forbidden`.
- A Page LinkedIn will not describe (403 or 404) is left out, and `notices` names it. So is a role on something that is not
  a company Page (a brand, for one). A role with no id that can be read stops the connect.
- A refused call is named by its HTTP status, LinkedIn's fixed word (`ACCESS_DENIED`) and its `serviceErrorCode`, never by the
  text LinkedIn wrote.
- Every subscription is `active: false`: LinkedIn sends Page events only to apps with Standard access, and nothing is subscribed.
- The token lasts 60 days and is not renewed (GeekSocial keeps no LinkedIn refresh token), so the Page asks to be
  reconnected when it expires.
- Posting: text, link, picture and video posts, `POST /rest/posts` as the Page (`urn:li:organization:{id}`), public,
  main feed, created `PUBLISHED`; the post id is the URN LinkedIn returns in `x-restli-id`. The text is escaped for
  LinkedIn's "little text" format, so `#`, `@`, brackets and the like appear as typed (a `#` is not a hashtag link). A
  link post carries the article's address, title (required), description and, when `imageUrl` is given, a thumbnail.
  LinkedIn takes a picture or video only as bytes uploaded to it, so GeekSocial fetches the file from the public https
  address given (`imageUrl` for a picture or thumbnail: JPG, PNG or GIF up to 4 MB; `videoUrl` for a video: MP4
  from 75 KB to 4 MB, which is one LinkedIn video part). The file is held in memory only, never written to disk, and
  uploaded first: a picture through `POST /rest/images?action=initializeUpload` and a
  PUT of the bytes with the token, a video through `POST /rest/videos?action=initializeUpload`, each part PUT without
  the token, and `finalizeUpload` with the parts' ETags. The fetch connects only to addresses on the public internet
  (an address on a private or local network, written or resolved, is refused), follows at most three redirects, and is
  abandoned after 5 minutes; the token goes only to an upload address on linkedin.com. A failure at any of these steps
  means nothing was posted, and says so. Not proven against LinkedIn, and LinkedIn's pages do not say whether a post may
  name a video still processing: the post is sent right after the finalize step and LinkedIn's answer is reported.
  LinkedIn has no scheduling field; GeekSocial holds the post (with its `videoUrl`) and sends it at its time.
- Comments: Resync reads the comments under the Page's stored posts, `GET /rest/socialActions/{postUrn}/comments`, each
  keyed by its `commentUrn` (stored once however often it is read). LinkedIn's comment carries the commenter's URN and
  no name, so no name is stored. LinkedIn's page shows no paging object; when an answer carries one the next page is
  read, and when it carries none the answer is the whole list. Replies listed under a comment's own URN are not read.
  The comment text is kept 48 hours, as LinkedIn's terms allow. LinkedIn webhooks are not taken: LinkedIn sends them
  only to apps with webhook access and its page contradicts itself on whether a comment notification carries the text,
  so there is no LinkedIn webhook route.
- Replies and reactions, as the Page: a reply is `POST /rest/socialActions/{commentUrn}/comments` with `actor` (the
  Page), `object` (the post), `message.text` and `parentComment`, its id read from `x-restli-id`; a reaction is
  `POST /rest/reactions?actor={Page URN}` with `root` (a comment or post URN) and `reactionType` (LIKE, PRAISE, EMPATHY,
  INTEREST, APPRECIATION or ENTERTAINMENT; MAYBE is refused), its id read from the body. For now a person approves every
  reply first, as on Facebook. Not proven against LinkedIn.
- The app's Accounts page has "Connect a LinkedIn Page"; LinkedIn returns to `/connect/linkedin/callback`.

The redirect address must be listed under the LinkedIn app's Auth tab, Authorized redirect URLs.

## Connecting a LinkedIn profile

The signed-in person's own profile. As built it uses a second LinkedIn app, with Share on LinkedIn and Sign In with
LinkedIn using OpenID Connect, both self-serve, because an app with those two cannot also have Community Management.
LinkedIn's Community Management request form also offers Profile management (seen 2026-12-01), so the Page app may be
able to post to a profile too; which permissions that grants is not known, and this code does not use it. Order
(Jeff, 2026-12-01): the company Page first, the personal profile second. Built and unit-tested; **not yet proven against LinkedIn**. Until GeekAPI has
`GEEK_SOCIAL_LINKEDIN_MEMBER_CLIENT_ID` and `GEEK_SOCIAL_LINKEDIN_MEMBER_CLIENT_SECRET`, both routes answer
`not_configured`, naming the missing variables.

1. `POST api/social/connect/linkedin-profile/start` with
   `{ "redirectUri": "https://geek-social.geekatyourspot.com/connect/linkedin-profile/callback" }` returns the sign-in
   address. It asks for `openid`, `profile` and `w_member_social`.
2. `POST api/social/connect/linkedin-profile/complete` with `{ "code", "state", "redirectUri" }` stores one account with
   `platform` `linkedin_member`, the id and name from `GET /v2/userinfo` (`sub`, `name`), and the person's token.

- A sign-in that did not grant `w_member_social` is refused `forbidden`. A profile without a usable id or a name is refused
  `platform_rejected`.
- The token lasts 60 days and is not renewed; the profile then asks to be reconnected.
- Posting: text, link and picture posts, exactly as a company Page's and through the same code, with
  `urn:li:person:{sub}` as the author and as the picture's owner. Video is not sent to a profile yet. LinkedIn's Share on
  LinkedIn page still shows `/v2/ugcPosts`, which its Posts API page says it replaces; the first real post settles whether
  a self-serve app's token is taken at `/rest/posts`.
- Nothing is read: LinkedIn lets no new app read a profile's comments (`r_member_social` is closed). No subscription is
  made, and Resync is not offered.

The redirect address must be listed under this app's own Auth tab, Authorized redirect URLs.

## Connecting a YouTube channel

Built and unit-tested against Google's documented answers; **proven against Google on 2026-12-01**: a brand
channel was connected. The Google Cloud project has the YouTube Data API v3 on, is External and In production, with scope
`youtube.force-ssl`, which Google lists as sensitive, so an unverified-app warning shows and 100 people in all can connect
until Google verifies it. While GeekAPI lacks `GEEK_SOCIAL_YOUTUBE_CLIENT_ID` and
`GEEK_SOCIAL_YOUTUBE_CLIENT_SECRET`, both routes answer `not_configured`, naming the missing variables.

1. `POST api/social/connect/youtube/start` with `{ "redirectUri": "https://geek-social.geekatyourspot.com/connect/youtube/callback" }`
   returns `{ "authorizationUrl": "https://accounts.google.com/o/oauth2/v2/auth?..." }`. It asks for
   `https://www.googleapis.com/auth/youtube.force-ssl` only, with `access_type=offline` and `prompt=consent` so Google
   returns a refresh token every time.
2. Google sends the browser back to `redirectUri` with `?code=...&state=...` (or `?error=...`).
3. `POST api/social/connect/youtube/complete` with `{ "code": "...", "state": "...", "redirectUri": "<the same address>" }`
   answers as the Facebook connect does. Each channel the Google login owns (`GET /youtube/v3/channels?part=snippet&mine=true`)
   is stored as an account with `platform` `youtube`, its channel id and its `snippet.title`.

- What is stored as the channel's token is Google's refresh token. Each call to YouTube first trades it for an access
  token (which lasts about an hour and is never stored). It is not renewed; when Google stops accepting it
  (`invalid_grant`: unused for six months, revoked, or replaced past Google's per-login limit), the call fails
  `token_invalid` and the channel is reconnected.
- A sign-in whose token answer does not grant the scope is refused `forbidden`. A sign-in with no refresh token is refused
  `platform_rejected`. A login with no channel is refused `forbidden`.
- Failures name the HTTP status and Google's fixed error word (`invalid_grant`, `quotaExceeded`, `insufficientPermissions`),
  never Google's text. `invalid_client` and `unauthorized_client` are `not_configured`: GeekSocial's own client id or secret
  is wrong, and no channel is asked to reconnect for it. `quotaExceeded` is `rate_limited`: the quota is the Cloud project's, shared by every customer.
- Every subscription is `active: false`: YouTube pushes uploads, titles and descriptions only, never comments.
- Posting to YouTube is not built, and GeekSocial's post kinds (link, picture, text) do not exist there: a channel takes
  videos only. The post writer refuses to write for `youtube`, saying so.
- Disconnecting a channel revokes the Google sign-in, unless another connected channel holds the same one (see
  `DELETE api/social/accounts/{id}`).
- While the Google project's consent screen is in "Testing", Google's refresh tokens last 7 days.

### Sending a finished video to YouTube

`POST api/social/accounts/{id}/videos/start` with `title`, `description`, `fileBytes`, `contentType` (`video/...`),
`madeForKids` and `syntheticMedia` (both required; YouTube asks for them), `privacy` (`public`, `unlisted` or `private`;
private when left out), `publishAt` (UTC, public only, 1 minute to 60 days ahead) and `page` (`{ projectId, pageId }` or
null) opens one upload and answers `{ "uploadUrl" }`. The browser then `PUT`s the file to that address: the file never
reaches GeekAPI or Vercel and is kept on neither.

- A privacy is always sent: Google's default for a missing one is public. A video with a time is sent private with
  `publishAt`, the one way Google publishes at a time; a time already past when the file arrives publishes at once.
  Subscribers are told of a public video and of no other.
- The Reviewer passes the title and description first (422 `review_refused`). The words may carry the address of the page
  they are written from, which GeekAPI finds itself, and no other.
- Before opening, Google is asked which channel the sign-in is for; anything but exactly this channel is 403 `forbidden`.
- The address must be Google's own upload path at `https://www.googleapis.com`; any other is 503 `platform_rejected`.
- A network with no video upload is 422 `not_supported`. 429 `rate_limited` for `uploadLimitExceeded` or `quotaExceeded`
  (100 uploads a day for the whole Google project).
- Opening an upload puts nothing on YouTube, so nothing is stored and no audit row is written.
- `POST api/social/accounts/{id}/videos/finish` with `{ "videoId" }`, after the file is sent: GeekAPI asks Google for the
  video, takes it only when it is on exactly this channel and was not refused, writes the audit, and records a post of kind
  `video` from Google's own answer (`text` is the title and the description, `linkUrl` the watch address, `scheduledFor` its
  time, `publishedAt` only when public). Asked twice it answers the post already kept. 404 when YouTube has no such video
  here; 409 `outcome_unknown` when it is on YouTube and could not be recorded: never send it again.
- `POST api/social/accounts/{id}/videos/thumbnail` with `{ "videoId", "fileBytes", "contentType" }` (JPEG or PNG, at most
  50 MB) opens a thumbnail's upload for a video on this channel and answers `{ "uploadUrl" }`.
- **Proven 2026-12-01:** Jeff's browser (Safari) sent a private video with no `Authorization` header and YouTube kept it.
  **Not proven yet:** a thumbnail sent the same way (Google's discovery document lists the resumable protocol for it, its
  reference page does not show it), a public video, and a video with a time. Google's `videos.insert` page says videos from
  unverified projects are not restricted to private (read 2026-12-01).
- GeekSocial makes no video (Jeff, 2026-12-01: "DO NOT BUILD THE VIDEO CREATION INSIDE THIS PROJECT").

The app's Accounts page has "Connect a YouTube channel"; Google returns to `/connect/youtube/callback`, which must be
listed under the OAuth client's Authorized redirect URIs in the Google Cloud console.

## Inbox (reply drafts)

A draft view:

```json
{
  "id": "uuid", "accountId": "uuid", "platform": "facebook", "category": "question",
  "draftText": "Thanks for asking...", "needsHumanReason": null, "reviewRefusal": null,
  "status": "pending | approved | rejected | sending | sent | failed",
  "sentPlatformCommentId": null, "failureCode": null,
  "createdAt": "...", "decidedAt": null, "sendingStartedAt": null,
  "comment": { "eventId": "uuid", "text": "the comment, or null once scrubbed", "authorDisplayName": "or null",
               "authorExpiresAt": "or null", "platformPostId": "...", "platformCommentId": "...", "occurredAt": "..." }
}
```

- `GET api/social/drafts?status=pending&accountId=<uuid>&limit=50`: newest first. `status` and
  `accountId` are optional; `limit` is 1 to 200, default 50.
- `GET api/social/drafts/{id}`
- `PUT api/social/drafts/{id}` with `{ "draftText": "..." }`: only a pending draft. The Reviewer checks
  the new text first; a refusal is 422 `review_refused` and nothing is saved. Returns the draft view.
- `POST api/social/drafts/{id}/approve`: a pending draft with text that passes the Reviewer is
  approved and sent at once. Returns `{ "draft": <draft view>, "send": <send outcome> }`.
- `POST api/social/drafts/{id}/send`: sends an approved draft that a limit held back. Returns
  `{ "draft": <draft view>, "send": <send outcome> }`.
- `POST api/social/drafts/{id}/reject`: pending or approved to rejected. Returns the draft view.

A send outcome:

```json
{ "sent": true, "held": false, "code": null, "error": null, "retryAfter": null }
```

`held` is true when a limit kept an approved draft back (`code` is `rate_limited`, `retryAfter` says
when). The draft stays approved and is sent at the next wake, or by `send`. A send that reached the
platform and failed leaves the draft `failed` with its code, and it is never sent again.

## Comments

A comment view:

```json
{ "id": "uuid", "accountId": "uuid", "platform": "facebook", "kind": "comment_created",
  "platformPostId": "...", "platformCommentId": "...", "authorDisplayName": "or null", "authorExpiresAt": "or null",
  "text": "or null", "occurredAt": "...", "triageOutcome": "blocked_no_clearance", "triageFailureCode": null, "triagedAt": "..." }
```
`authorExpiresAt` is when the commenter's name must be gone (LinkedIn: 24 hours), or null where no limit applies. A null
name with a null `authorExpiresAt` was never given by the network (a LinkedIn comment names no commenter); a null name
with a past `authorExpiresAt` was removed after its retention period.

- `GET api/social/comments?state=blocked_no_clearance&accountId=<uuid>&limit=50`: `state` is one of
  `untriaged`, `reply_needed`, `no_reply_needed`, `blocked_no_clearance`, `failed` (required).
- `POST api/social/comments/{id}/rerun`: runs Triage again on a held or failed comment. Returns
  `{ "outcome": "reply_needed" }` (or the outcome it reached).
- `POST api/social/comments/{id}/react` with `{ "reactionType": "LIKE" }`: Facebook takes `LIKE` only.
  Returns `{ "platformReactionId": null }`.

## Posts

- `GET api/social/posts?accountId=<uuid>&limit=50` returns stored posts (newest first). `accountId` is required:
  `{ "id", "accountId", "platform", "platformPostId", "kind", "text", "linkUrl", "imageUrl", "scheduledFor", "publishedAt", "createdAt" }`.
  `imageUrl` is the public address the picture was published from; only the address is kept. It is null for a post with
  no picture and for a post stored before 2026-11-30.
- `GET api/social/platforms` returns what a post may carry on each platform, from the capability matrix
  (`SocialPlatformCapabilities`): `[ { "platform": "facebook", "publishKinds": ["link"], "linkPostNeedsTitle": false,
  "linkPostTakesPreview": false, "linkPostTakesPicture": false, "postNeedsImageUrl": false, "canSchedulePosts": true, "canHoldPosts": true }, ... ]`, one row per platform. `canSchedulePosts` is whether the network schedules natively; `canHoldPosts` is whether GeekSocial can hold a post for it, which does not depend on the network.
  `linkPostTakesPreview` false means the platform reads a link's title, description and picture from the linked page,
  and a post that carries any of them is refused 422 `not_supported`. `linkPostTakesPicture` false where the platform
  takes a link's title and description but not a picture (a LinkedIn profile); a link post carrying one is refused 422
  `not_supported`. A LinkedIn Page's is true: GeekSocial uploads the picture as the article's thumbnail. `publishKinds`
  lists `video` only for a LinkedIn Page. The post form offers only these fields.
- `POST api/social/posts/copy` with
  `{ "articleUrl": "https://...", "articleTitle": "...", "articleSummary": "...", "platforms": ["facebook"], "imageUrl": null }`
  returns `{ "copies": [ { "platform": "facebook", "post": { "kind": "link", "text": "...", "linkUrl": "...",
  "linkTitle": "...", "linkDescription": "...", "imageUrl": null, "scheduledFor": null } } ] }`. A suggestion
  only: nothing is stored or posted. The article goes to the AI provider, with the tenant's name as the business
  sharing it, only once the tenant has accepted the AI terms; until then the route answers 403 `forbidden` and
  nothing is sent.
- `POST api/social/posts` with `{ "accountId": "uuid", "post": { "kind": "link", "text": "...", "linkUrl": "...",
  "linkTitle": null, "linkDescription": null, "imageUrl": null, "videoUrl": null, "scheduledFor": null } }` checks the text
  with the Reviewer (422 `review_refused`), publishes it once and returns the stored post.
  An Instagram account takes `{ "kind": "image", "text": "<caption>", "imageUrl": "https://..." }` instead: a caption is
  required, the image must be a public https address Instagram can fetch, and there is no link, text-only or scheduled
  Instagram post. Publishing reads the account's `content_publishing_limit` first and refuses in words (`rate_limited`)
  when it is spent, makes a media container, reads the container's status every 10 seconds up to 30 times until it is
  `FINISHED` (`ERROR`, `EXPIRED` and a container still in progress after the last read are refusals and publish nothing),
  then publishes once. An answer to that last call that does not prove Meta refused it is `outcome_unknown`; it is never
  sent again. Instagram's API cannot delete a post, so a published post is removed in Instagram.
- `POST api/social/posts` with `post.scheduledFor` set (a UTC time) does not publish. GeekSocial holds the post and
  sends it at that time, the same way on every network: Facebook's own scheduling is not used, and an Instagram picture
  post can be held although Instagram's API cannot schedule. The time must be at least 1 minute and at most 60 days ahead
  (400 `invalid_request` otherwise, nothing held). The same checks as a post sent now run first (the account is connected
  and not paused, the post is the shape the network takes, the Reviewer passes the text: 422 `review_refused`) and run
  again when the time comes. The answer is the held post: `{ "id", "tenantId", "text", "imageUrl", "videoUrl", "linkUrl", "publishAt",
  "status": "queued", "targets": [ { "id", "accountId", "platform", "kind", "status": "queued" } ] }`. A post goes to one
  account per call.
  With `"page": { "projectId", "pageId" }` beside `post`, the words may carry that page's published address on any kind of
  post, a picture post too. GeekAPI finds the address itself (`GET .../target` below), keeps it with a held post
  (`held_posts.approved_link`, migration 0102) and never reads one from the request. 404 when the project or page is not
  the caller's; 503 when the address could not be read, with nothing posted.
- `GET api/social/held-posts?limit=50` returns the tenant's held posts, newest first, each with its accounts. A post is
  `queued`, `processing`, `published` (every account), `partly_published`, `failed`, `missed` or `cancelled`; an account
  is `queued`, `processing`, `published` (with `platformPostId`), `refused`, `outcome_unknown`, `missed` or `cancelled`,
  with `failureCode` and `failureText` for any that did not publish. A finished post is deleted after 30 days.
- `DELETE api/social/held-posts/{id}` cancels a post that has not started and returns it. If its time has come and it is
  already being sent the answer is `409 conflict` ("This post is already being sent and can no longer be cancelled.") and
  it goes out; it is never answered as cancelled when it was not.

**How a held post is sent.** GeekAPI keeps one in-memory timer per queued post. There is no polling. The store is the
source of truth: GeekAPI loads the queued posts and arms their timers once when it starts, retrying for about ten seconds if
GeekRepository is not answering yet and then reporting it loudly (the step is kept on the status page and
`schedulerHydrated` is false on `GET api/social/status`; the next scheduled post tries again). When a timer fires, the store
moves the post from `queued` to `processing` in one statement, so two containers during a deploy cannot both send it. A post
claimed more than 15 minutes after its time is `missed` and nothing is sent. Each account is marked `processing` before
anything is sent to it, then sent once through the same path as a post sent now. Only a failure proven to be before anything
reached the platform (`platform_unavailable`) is tried again, three attempts at most; `outcome_unknown` is final and is never
sent again. A claim older than 5 minutes found at start was cut off by a restart: its accounts that had begun become
`outcome_unknown` and the rest `missed`, and nothing is sent again. If GeekAPI is down at the chosen time the post is late;
nothing goes out at a time the person did not choose.

## Content sources and short posts

- `POST api/social/content/sources` with `{ "url": "https://...", "title": "...", "text": "..." }` adds a long-form source
  the business owns. `title` and `text` are optional together: with a text the source is `ready` at once; without one it is
  `pending_extraction`, and reading a page from its address is not connected. A text needs a title; a text over 100,000
  characters, or a title over 300, is refused 400 and never cut. A second source with the same address is 409 `conflict`.
- `GET api/social/content/sources?limit=50` lists the tenant's sources, newest first.
- `POST api/social/content/sources/{id}/short-posts` with `{ "count": 3 }` (1 to 5) returns
  `{ "sourceId", "sourceTitle", "linkUrl", "posts": [ { "hook", "body", "text" } ] }`. A proposal only: nothing is stored or
  posted. The source's text and the business profile go to the AI provider, only once the tenant has accepted the AI terms
  (403 `forbidden` until then). A source with no text is 409. Every proposal is checked in code: distinct hooks, a hook of at
  most 140 characters, no number the article does not contain, and the Reviewer's rules. One that fails stops the call,
  502 `model_failed`, with the reason. The caller attaches `linkUrl`; the text never carries a link.

## Content (a person's own Content Creator projects and articles)

Every route reads only what the signed-in person owns; another person's project is 404.

- `GET api/social/content/projects` lists the projects the person created or whose Brief they saved: `{ "projects": [...] }`.
- `GET api/social/content/projects/{id}` is one project: its saved Brief, its `version`, and the pages something can be
  written from (pillar, blog, tool pages).
- `GET api/social/content/projects/{id}/research` says which of the project's crawls (`site`, `partner`, `competitor`) the
  index can be read from now, and why not where it cannot. Nothing is crawled.
- `GET api/social/content/projects/{id}/pages/{pageId}` is the page's video script, if one is saved, with the newest run in
  `run` when it wrote a script, and the newest post written for each network in `posts`
  (`{ "network", "versionId", "writtenAt", "body": { "text" } }`), with the newest run in `postsRun` when it wrote posts.
- `GET api/social/content/projects/{id}/pages/{pageId}/target` is `{ "url": "..." }`, the page's published address found in
  the crawl of the site, or null when no one page is it.
- `POST api/social/content/projects/{id}/pages/{pageId}/video-script` with
  `{ "provider", "length", "shape", "onCamera", "research": [...], "imagePrompts" }` writes the script through Content
  Creator's Repurpose and replaces the one saved under the page. 202 with `jobId`; the screen is told when it ends
  (`contentChanged`). 403 until the AI terms are accepted.
- `POST api/social/content/projects/{id}/pages/{pageId}/posts` with `{ "provider", "networks": ["facebook"] }` writes one
  post for each network named (`facebook`, `instagram`, `linkedin`; LinkedIn's serves a Page and a profile) with Content
  Creator's own writer and replaces the ones saved under the page for those networks. Nothing is posted. 202 with `jobId`,
  as the video script; 400 for a network no post is written for.
- `PUT api/social/content/projects/{id}/pages/{pageId}/video-script` with `{ "versionId", "title", "scenes", "caption" }`
  saves a person's edits as a new version; 409 when a newer one exists.
- `PUT api/social/content/projects/{id}/brief` with `{ "version", "changes" }` saves the Brief through Content Creator's own
  save; a save over a newer one is refused. The keyword is not changed from here.
- `GET api/social/content/articles` lists the blog and use case pages in the person's own finished crawls.
- `POST api/social/content/articles/short-posts` with `{ "runId", "pageId", "count" }` proposes short posts from one article,
  as `sources/{id}/short-posts` does from a stored source.
- `GET` and `PUT api/social/content/profile` read and save the six business-profile fields; `GET` and `POST
  api/social/content/ctas` list and add calls to action. (Settled 2026-12-01: the profile, the stored sources and the short
  posts are to be removed; they are still live.)

## Audit

`GET api/social/audit?accountId=<uuid>&limit=50` returns one row per call that changed something on a platform:

```json
{ "id": "uuid", "accountId": "uuid", "platform": "facebook", "action": "reply", "outcome": "succeeded | failed | outcome_unknown",
  "platformObjectId": "...", "replyDraftId": "uuid", "failureCode": null, "failureDetail": null,
  "actorUserId": "sub of the person, or null when an approved draft a limit held back went later", "occurredAt": "..." }
```

## Live updates (SignalR)

Hub: `/hubs/social-realtime` on GeekAPI. Connect with the access token (`accessTokenFactory`); the
hub requires the same scope. Messages carry ids and states only, never text. Read the text through
the routes above. A connection joins the group of its own tenant and receives that tenant's messages only;
the hub refuses a connection from a person who has not signed up (`HubException`: "Sign up for GeekSocial
before connecting.").

| Message | Body |
|---|---|
| `draftChanged` | `{ "draftId": "uuid", "accountId": "uuid", "status": "pending" }` |
| `commentChanged` | `{ "eventId": "uuid", "accountId": "uuid", "outcome": "blocked_no_clearance" }` |
| `accountChanged` | `{ "accountId": "uuid", "status": "connected" }` |
| `heldPostChanged` | `{ "heldPostId": "uuid", "status": "queued" }` |
| `contentChanged` | `{ "projectId": "uuid", "pageId": "uuid" }` |

## Settings on GeekAPI (Railway)

| Variable | What it is | When it is missing |
|---|---|---|
| `GEEK_SOCIAL_ENCRYPTION_KEY` | 32 random bytes, base64. Encrypts each Page token before GeekRepository stores it. | Connecting and sending fail `encryption_unavailable`. |
| `GEEK_SOCIAL_META_APP_ID` | The Meta app's id. | Connecting fails `not_configured`. |
| `GEEK_SOCIAL_META_APP_SECRET` | The Meta app's secret. Signs every webhook delivery. | Deliveries are refused and connecting fails `not_configured`. |
| `GEEK_SOCIAL_META_VERIFY_TOKEN` | Any string, typed into the Meta app's webhook form as well. | The webhook handshake is refused. |
| `GEEK_SOCIAL_META_LOGIN_CONFIG_ID` | The Facebook Login for Business configuration (user access token type) that grants `pages_show_list`, `pages_manage_metadata`, `pages_read_engagement`, `pages_read_user_content`, `pages_manage_posts`, `pages_manage_engagement`. | Connecting fails `not_configured`; a configuration missing a permission fails `forbidden` and names it. |
| `GEEK_SOCIAL_LINKEDIN_CLIENT_ID`, `GEEK_SOCIAL_LINKEDIN_CLIENT_SECRET` | The LinkedIn app with the Community Management product, for company Pages. | Connecting a LinkedIn Page fails `not_configured`. |
| `GEEK_SOCIAL_LINKEDIN_MEMBER_CLIENT_ID`, `GEEK_SOCIAL_LINKEDIN_MEMBER_CLIENT_SECRET` | The LinkedIn app with Share on LinkedIn and Sign In with LinkedIn using OpenID Connect, for a profile. | Connecting a LinkedIn profile fails `not_configured`. |
| `GEEK_SOCIAL_YOUTUBE_CLIENT_ID`, `GEEK_SOCIAL_YOUTUBE_CLIENT_SECRET` | The Google Cloud project's OAuth web client, with the YouTube Data API on. | Connecting a YouTube channel, and every call to one, fails `not_configured`. |
| `LlmProviders__DefaultProvider` | The AI provider for Triage, the drafter and the post writer: `anthropic`, `openai`, `gemini`, `perplexity` or `groq`, in any case. Content Creator and the receptionist read this setting too. GeekSocial takes no default when it is unset. | Every GeekSocial AI call fails `not_configured` and nothing is sent; the rest of GeekAPI runs. A value that names no provider stops GeekAPI. |
| `LlmProviders__{Section}__Model` | The chosen provider's model. `{Section}` is `Anthropic`, `OpenAi`, `Gemini`, `Perplexity` or `Groq`. | Every GeekSocial AI call fails `not_configured` and nothing is sent. |
| `GeekSocial` | GeekSocial's own API key for the chosen provider, a setting named `GeekSocial`, as the receptionist's is named `receptionist`. No provider-wide key and not `ANTHROPIC_API_KEY` stands in for it. Optional per section: `LlmProviders__{Section}__BaseUrl`, `__TimeoutSeconds` (default 120). | Each call fails `not_configured`; the log line names the setting, the message shown does not. |
| `GEEK_SOCIAL_AI_CLEARED_PLATFORMS` | Comma list of `provider:platform` pairs whose comment text may be sent, e.g. `anthropic:facebook`. A pair is named once that platform's terms and that provider's agreement allow it (M4, I6, L5 in `PLATFORM-CAPABILITIES.md`). | Every comment is held `blocked_no_clearance`, and after a change of provider every comment is held until the new provider's pair is named. An entry that is not a pair stops GeekAPI. |
| `GEEK_SOCIAL_CLAUDE_CLEARED_PLATFORMS` | Retired: it cleared platforms for Claude alone. | When it is still set, GeekAPI stops at startup and names `GEEK_SOCIAL_AI_CLEARED_PLATFORMS`. Remove it. |

**How each provider is called.** One attempt, no retry, and no second provider when a call fails. The answer is
held to a JSON schema by each provider's own mechanism, checked against its documentation on 2026-11-18:
- Anthropic: the Messages API with one forced tool.
- OpenAI and Groq: Chat Completions with a strict `json_schema` response format. Groq enforces strict schemas only on some of its models; with another model Groq refuses the call and the call fails.
- Gemini: `models/{model}:generateContent` with `responseMimeType` `application/json` and `responseJsonSchema`.
- Perplexity: the Agent API (`/v1/agent`), with a `model` and no tools. Perplexity searches the web only when the `web_search` tool or an `effort` level is sent, so neither is sent, and a response that holds search results or any other tool output fails and nothing from it is used.

## In the Meta app

- Webhooks, object Page: callback `https://api.geekatyourspot.com/api/social/webhooks/meta`, the verify
  token above, field `feed`. Connecting a Page subscribes it; the callback itself is set here once.
- Facebook Login for Business, "Valid OAuth Redirect URIs": `https://geek-social.geekatyourspot.com/connect/meta/callback`
  (and `http://localhost:3006/connect/meta/callback` for testing).

## Limits

A send is one attempt and is never retried. An account sends at most 30 replies in any hour, and
sends nothing for 15 minutes after a send of its was throttled, failed on Meta's side or may not
have landed. A draft a limit holds stays approved and goes at the next event taken in, or with Send.
For now nothing is sent without a person's approval; nothing sends by itself. A comment the Page
itself wrote is never triaged.
