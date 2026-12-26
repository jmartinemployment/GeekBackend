using Dapper;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using GeekRepository.Repositories.ContentCreator.MultiAgent;
using Npgsql;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.Publishing;

/// <summary>
/// geek_publishing.posts over Dapper, one workspace at a time: a post is written scheduled, as a copy of a draft, and deleted when it is
/// unscheduled or failed. A scheduled post is sent only by the sender (<see cref="PostSendingRepository"/>). A delete is compare-and-set on
/// the post's state, so a post the sender took a moment ago is never deleted under it.
/// </summary>
public sealed class PostRepository(IDbConnectionFactory db, ILogger<PostRepository> logger) : IPostStore
{
    internal const string Columns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        draft_id AS DraftId,
        platform AS Platform,
        post_type AS PostType,
        title AS Title,
        body_text AS BodyText,
        media_id AS MediaId,
        carousel_slides::text AS CarouselSlides,
        hashtags::text AS Hashtags,
        status AS Status,
        scheduled_for AS ScheduledFor,
        published_at AS PublishedAt,
        error_message AS ErrorMessage,
        created_at AS CreatedAt,
        updated_at AS UpdatedAt,
        account_id AS AccountId,
        platform_media_id AS PlatformMediaId,
        prepared_at AS PreparedAt,
        platform_post_id AS PlatformPostId,
        claim_id AS ClaimId,
        claimed_until AS ClaimedUntil,
        youtube_privacy AS YouTubePrivacy,
        youtube_made_for_kids AS YouTubeMadeForKids,
        youtube_altered_content AS YouTubeAlteredContent,
        link_url AS LinkUrl,
        failure_kind AS FailureKind,
        first_comment_text AS FirstCommentText,
        first_comment_platform_id AS FirstCommentPlatformId,
        first_comment_status AS FirstCommentStatus,
        utm_params_json::text AS UtmParamsJson,
        validation_content_hash AS ValidationContentHash,
        media_preflight_json::text AS MediaPreflightJson,
        slide_media_ids::text AS SlideMediaIds
        """;

    public async Task<Result<IReadOnlyList<Post>>> ListAsync(Guid workspaceId, string? status, int limit, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<Post>>("A workspace is required.");
        if (status is not null && !PostStatuses.All.Contains(status))
            return Invalid<IReadOnlyList<Post>>($"A status is one of {string.Join(", ", PostStatuses.All)}.");
        if (LimitProblem(limit) is { } problem) return Invalid<IReadOnlyList<Post>>(problem);

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<PostRow>(new CommandDefinition($"""
            SELECT {Columns}
              FROM geek_publishing.posts
             WHERE workspace_id = @workspaceId
               AND (@status::text IS NULL OR status = @status)
             ORDER BY scheduled_for DESC, id
             LIMIT @limit;
            """, new { workspaceId, status, limit }, cancellationToken: ct));
        return Result<IReadOnlyList<Post>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    public async Task<Result<Post>> GetAsync(Guid workspaceId, Guid postId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || postId == Guid.Empty) return Invalid<Post>("A workspace and a post are required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await ReadAsync(conn, workspaceId, postId, ct);
        return row is null ? NotFound<Post>("No post has that id.") : Result<Post>.Success(row.ToModel());
    }

    /// <summary>
    /// Writes a scheduled post from a copy of a draft, through a connected account of the post's network at a time still ahead. The draft
    /// must still be there and be the kind, network, file and link the copy says; a YouTube Short is scheduled only with YouTube's three answers and
    /// words YouTube takes, and any other post is refused with answers. The draft and the account are both locked shared until the post
    /// is written, so neither can be deleted under it.
    /// </summary>
    public async Task<Result<Post>> CreateAsync(Guid workspaceId, NewPostCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<Post>("A workspace is required.");
        if (NewPostProblem(command) is { } problem) return Invalid<Post>(problem);

        var youTubeVideo = PostTypes.IsYouTubeVideo(command.PostType, command.Platform);
        if (youTubeVideo)
        {
            if (command.YouTube is null) return Invalid<Post>(YouTubeShortRules.PrivacyQuestion);
            if (YouTubeShortRules.AnswersProblem(command.YouTube.Privacy, command.YouTube.MadeForKids, command.YouTube.AlteredContent) is { } answerProblem)
                return Invalid<Post>(answerProblem);
            if (YouTubeShortRules.WordsProblem(command.Title, command.BodyText) is { } wordsProblem) return Invalid<Post>(wordsProblem);
        }
        else if (command.YouTube is not null)
        {
            return Invalid<Post>($"Only a YouTube video is asked YouTube's questions; this post is a {command.PostType} for {command.Platform}.");
        }

        try
        {
            await using var conn = await OpenAsync(db, ct);
            await using var tx = await conn.BeginTransactionAsync(ct);

            // Shared, so a draft delete (which locks the draft for update) waits for this post or this post finds the draft gone.
            var draft = await conn.QuerySingleOrDefaultAsync<DraftKind>(new CommandDefinition("""
                SELECT platform AS Platform, post_type AS PostType, media_id AS MediaId, link_url AS LinkUrl, run_id AS RunId,
                       picture_media_id AS PictureMediaId
                  FROM content_creator.agent_run_drafts
                 WHERE id = @DraftId AND workspace_id = @workspaceId
                   FOR KEY SHARE;
                """, new { workspaceId, command.DraftId }, tx, cancellationToken: ct));
            if (draft is null) return NotFound<Post>("No draft has that id.");
            // An Ad drawn for this post's account carries its own file, drawn from what the draft keeps; every other post the draft's.
            var sameMedia = command.DrawnForAccount
                ? draft.PostType == PostTypes.Graphic && draft.PictureMediaId is not null && command.MediaId is not null
                : draft.MediaId == command.MediaId;
            if (draft.Platform != command.Platform || draft.PostType != command.PostType || !sameMedia
                || !string.Equals(draft.LinkUrl, command.LinkUrl, StringComparison.Ordinal))
                return Invalid<Post>("The post is not a copy of its draft: the draft's network, kind, media or link differ.");

            // Shared, so a disconnect (which deletes the account) waits for this post or this post waits for it.
            var account = await conn.QuerySingleOrDefaultAsync<AccountState>(new CommandDefinition("""
                SELECT platform AS Platform, status AS Status, status_reason AS StatusReason,
                       refresh_token IS NOT NULL AS Renewable, access_expires_at AS AccessExpiresAt
                  FROM geek_publishing.social_accounts
                 WHERE id = @AccountId AND workspace_id = @workspaceId
                   FOR SHARE;
                """, new { workspaceId, command.AccountId }, tx, cancellationToken: ct));
            if (account is null) return NotFound<Post>("No connected account has that id.");
            if (account.Status != SocialAccountStatuses.Connected)
                return Conflict<Post>($"The account must be connected again: {account.StatusReason}");
            if (SocialAccountPlatforms.Network(account.Platform) != command.Platform)
                return Invalid<Post>($"A {command.Platform} post is not sent through a {account.Platform} account.");

            // A failed send of this draft to this account, of any kind, is replaced by scheduling the draft again (Jeff, 16 Dec 2026: a
            // LinkedIn post refused with 403 before the Page was connected again blocked its draft for good). The account is connected
            // (checked above), and scheduling again is a person's approval or Schedule, so the draft never has two posts to that account.
            var failures = (await conn.QueryAsync<FailedSend>(new CommandDefinition("""
                SELECT id AS Id, error_message AS ErrorMessage, failure_kind AS FailureKind
                  FROM geek_publishing.posts
                 WHERE workspace_id = @workspaceId AND draft_id = @DraftId AND account_id = @AccountId AND status = 'failed'
                 ORDER BY scheduled_for DESC;
                """, new { workspaceId, command.DraftId, command.AccountId }, tx, cancellationToken: ct))).ToList();
            if (failures.Count > 0)
            {
                await conn.ExecuteAsync(new CommandDefinition("""
                    DELETE FROM geek_publishing.posts
                     WHERE id = ANY(@Ids) AND status = 'failed';
                    """, new { Ids = failures.Select(f => f.Id).ToArray() }, tx, cancellationToken: ct));
            }

            var scheduledFor = command.ScheduledFor.ToUniversalTime();
            if (!account.Renewable && Utc(account.AccessExpiresAt) is { } accessEnds && scheduledFor >= accessEnds)
                return Invalid<Post>(
                    $"The account's access ends {accessEnds:yyyy-MM-dd HH:mm} UTC and {command.Platform} gave no way to renew it. Schedule the post before then, or connect the account again.");
            var reel = PostTypes.IsReel(command.PostType, command.Platform);
            var lead = reel ? PostTypes.ReelLead : TimeSpan.Zero;

            var firstComment = Blank(command.FirstCommentText) ? null : command.FirstCommentText!.Trim();
            var firstCommentStatus = firstComment is null ? null : FirstCommentStatuses.Pending;
            var validationHash = Blank(command.ValidationContentHash) ? null : command.ValidationContentHash!.Trim();
            var slideMediaIdsJson = command.SlideMediaIds is { Count: > 0 }
                ? System.Text.Json.JsonSerializer.Serialize(command.SlideMediaIds)
                : null;

            // Serialize concurrent schedule requests targeting the same account so rapid double-submits
            // creating two separate drafts cannot insert two identical active posts in the same minute.
            await conn.ExecuteAsync(new CommandDefinition(
                "SELECT pg_advisory_xact_lock(hashtext(@LockKey));",
                new { LockKey = $"{workspaceId:N}:{command.AccountId:N}" },
                tx, cancellationToken: ct));

            var duplicateExists = await conn.ExecuteScalarAsync<bool>(new CommandDefinition("""
                SELECT EXISTS (
                    SELECT 1
                      FROM geek_publishing.posts
                     WHERE workspace_id = @workspaceId
                       AND account_id = @AccountId
                       AND status IN ('scheduled', 'publishing')
                       AND post_type = @PostType
                       AND body_text = @BodyText
                       AND media_id IS NOT DISTINCT FROM @MediaId
                       AND slide_media_ids IS NOT DISTINCT FROM @SlideMediaIds::jsonb
                       AND ABS(EXTRACT(EPOCH FROM (scheduled_for - @ScheduledFor))) < 60
                );
                """,
                new
                {
                    workspaceId,
                    command.AccountId,
                    command.PostType,
                    command.BodyText,
                    command.MediaId,
                    SlideMediaIds = slideMediaIdsJson,
                    ScheduledFor = scheduledFor,
                },
                tx, cancellationToken: ct));
            if (duplicateExists)
                return Conflict<Post>("An identical post is already scheduled or being sent through that account for that time.");

            var row = await conn.QuerySingleOrDefaultAsync<PostRow>(new CommandDefinition($"""
                INSERT INTO geek_publishing.posts (
                    workspace_id, draft_id, platform, post_type, title, body_text, media_id, carousel_slides, hashtags, account_id, status,
                    scheduled_for, youtube_privacy, youtube_made_for_kids, youtube_altered_content, link_url,
                    first_comment_text, first_comment_status, utm_params_json, validation_content_hash, media_preflight_json, slide_media_ids)
                SELECT @workspaceId, @DraftId, @Platform, @PostType, @Title, @BodyText, @MediaId, @CarouselSlides::jsonb, @Hashtags::jsonb,
                       @AccountId, 'scheduled', @ScheduledFor, @YouTubePrivacy, @YouTubeMadeForKids, @YouTubeAlteredContent, @LinkUrl,
                       @FirstCommentText, @FirstCommentStatus, @UtmParamsJson::jsonb, @ValidationContentHash, @MediaPreflightJson::jsonb, @SlideMediaIds::jsonb
                 WHERE @ScheduledFor > now() + @lead
                RETURNING {Columns};
                """,
                new
                {
                    workspaceId,
                    command.DraftId,
                    command.Platform,
                    command.PostType,
                    Title = Blank(command.Title) ? null : command.Title!.Trim(),
                    command.BodyText,
                    command.MediaId,
                    CarouselSlides = JsonText(command.CarouselSlides),
                    Hashtags = JsonText(command.Hashtags),
                    command.AccountId,
                    ScheduledFor = scheduledFor,
                    lead,
                    YouTubePrivacy = youTubeVideo ? command.YouTube!.Privacy : null,
                    YouTubeMadeForKids = youTubeVideo ? command.YouTube!.MadeForKids : (bool?)null,
                    YouTubeAlteredContent = youTubeVideo ? command.YouTube!.AlteredContent : (bool?)null,
                    command.LinkUrl,
                    FirstCommentText = firstComment,
                    FirstCommentStatus = firstCommentStatus,
                    UtmParamsJson = JsonText(command.UtmParamsJson),
                    ValidationContentHash = validationHash,
                    MediaPreflightJson = JsonText(command.MediaPreflightJson),
                    SlideMediaIds = slideMediaIdsJson,
                },
                tx, cancellationToken: ct));
            if (row is null)
                return Invalid<Post>(reel
                    ? $"A Reel is scheduled at least {PostTypes.ReelLead.TotalMinutes:0} minutes ahead, so Meta has time to prepare it."
                    : "That time has passed.");

            // The Ad drawn for this account is marked stored only here, in the write that has its post name it, as a draft's files are.
            if (command.DrawnForAccount
                && !await AgentRunDraftRepository.MarkDrawnFileStoredAsync(
                    conn, tx, workspaceId, command.MediaId!.Value, MediaFileKinds.Image, draft.RunId, ct))
            {
                await tx.RollbackAsync(ct);
                return Conflict<Post>("The Ad drawn for this account is not one drawn for this draft and waiting for its post. Nothing was written.");
            }

            await tx.CommitAsync(ct);
            return Result<Post>.Success(row.ToModel());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Conflict<Post>("This draft already has a post scheduled or being sent through that account. Unschedule it first, or choose another account.");
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
        {
            logger.LogWarning("A new post was refused by a check: constraint {Constraint}.", ex.ConstraintName);
            return Invalid<Post>("The post was refused by the database.");
        }
    }

    /// <summary>What an approved draft whose scheduled post was removed in the Planner says.</summary>
    public const string UnscheduledNote = "Its post was removed in the Planner, so it is not scheduled. Schedule it in the Planner to post it.";

    public async Task<Result<Post>> DeleteAsync(Guid workspaceId, Guid postId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || postId == Guid.Empty) return Invalid<Post>("A workspace and a post are required.");

        await using var conn = await OpenAsync(db, ct);
        // A scheduled post removed by a person is unscheduled on purpose: the approved draft that named it no longer reads as scheduled,
        // and GeekAPI's look at drafts whose post is gone (which schedules them again) leaves it alone. A failed or not sent post's draft
        // keeps naming it, and that look settles it (missed once its slot has passed).
        var row = await conn.QuerySingleOrDefaultAsync<PostRow>(new CommandDefinition($"""
            WITH gone AS (
                DELETE FROM geek_publishing.posts
                 WHERE id = @postId
                   AND workspace_id = @workspaceId
                   AND status IN ('scheduled', 'failed', 'not_sent')
                RETURNING *
            ), unscheduled AS (
                UPDATE content_creator.agent_run_drafts d
                   SET publish_state = NULL,
                       post_id = NULL,
                       publish_note = @unscheduledNote,
                       updated_at = now()
                  FROM gone
                 WHERE gone.status = 'scheduled'
                   AND d.post_id = gone.id
                   AND d.workspace_id = gone.workspace_id
                   AND d.publish_state = 'scheduled'
                RETURNING d.id
            )
            SELECT {Columns} FROM gone;
            """, new { workspaceId, postId, unscheduledNote = UnscheduledNote }, cancellationToken: ct));
        if (row is not null) return Result<Post>.Success(row.ToModel());

        var current = await ReadAsync(conn, workspaceId, postId, ct);
        return current is null
            ? NotFound<Post>("No post has that id.")
            : Conflict<Post>($"The post is {current.Status}; only a scheduled, a failed or a not sent post is deleted.");
    }

    /// <summary>
    /// Reschedules a scheduled, failed, or not-sent post to a new future date/time in one transaction, verifying account health,
    /// token expiry, and Reel lead time, resetting failed/not_sent status back to scheduled and clearing stale preparation/error fields.
    /// </summary>
    public async Task<Result<Post>> RescheduleAsync(Guid workspaceId, Guid postId, ReschedulePostCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || postId == Guid.Empty)
            return Invalid<Post>("A workspace and a post are required.");
        if (command is null || command.ScheduledFor == default)
            return Invalid<Post>("A new date and time are required.");

        var scheduledFor = command.ScheduledFor.ToUniversalTime();
        try
        {
            await using var conn = await OpenAsync(db, ct);
            await using var tx = await conn.BeginTransactionAsync(ct);

            var current = await conn.QuerySingleOrDefaultAsync<PostRow>(new CommandDefinition(
                $"SELECT {Columns} FROM geek_publishing.posts WHERE id = @postId AND workspace_id = @workspaceId FOR UPDATE;",
                new { workspaceId, postId }, tx, cancellationToken: ct));
            if (current is null) return NotFound<Post>("No post has that id.");

            if (current.Status is not (PostStatuses.Scheduled or PostStatuses.Failed or PostStatuses.NotSent))
                return Conflict<Post>($"The post is {current.Status}; only a scheduled, failed, or not-sent post can be rescheduled.");

            if (current.AccountId is { } accountId)
            {
                var account = await conn.QuerySingleOrDefaultAsync<AccountState>(new CommandDefinition("""
                    SELECT platform AS Platform, status AS Status, status_reason AS StatusReason,
                           refresh_token IS NOT NULL AS Renewable, access_expires_at AS AccessExpiresAt
                      FROM geek_publishing.social_accounts
                     WHERE id = @accountId AND workspace_id = @workspaceId
                       FOR SHARE;
                    """, new { workspaceId, accountId }, tx, cancellationToken: ct));
                if (account is null)
                    return Conflict<Post>("The account for this post is no longer connected. Reconnect it before rescheduling.");
                if (account.Status != SocialAccountStatuses.Connected)
                    return Conflict<Post>($"The account must be connected again: {account.StatusReason}");
                if (!account.Renewable && Utc(account.AccessExpiresAt) is { } accessEnds && scheduledFor >= accessEnds)
                    return Invalid<Post>(
                        $"The account's access ends {accessEnds:yyyy-MM-dd HH:mm} UTC and {current.Platform} gave no way to renew it. Schedule the post before then, or connect the account again.");
            }

            var reel = PostTypes.IsReel(current.PostType, current.Platform);
            var lead = reel ? PostTypes.ReelLead : TimeSpan.Zero;

            var updated = await conn.QuerySingleOrDefaultAsync<PostRow>(new CommandDefinition($"""
                UPDATE geek_publishing.posts
                   SET scheduled_for = @scheduledFor,
                       status = 'scheduled',
                       error_message = NULL,
                       failure_kind = NULL,
                       claim_id = NULL,
                       claimed_until = NULL,
                       platform_media_id = NULL,
                       prepared_at = NULL,
                       updated_at = now()
                 WHERE id = @postId
                   AND workspace_id = @workspaceId
                   AND status IN ('scheduled', 'failed', 'not_sent')
                   AND @scheduledFor > now() + @lead
                RETURNING {Columns};
                """, new { workspaceId, postId, scheduledFor, lead }, tx, cancellationToken: ct));

            if (updated is null)
                return Invalid<Post>(reel
                    ? $"A Reel is scheduled at least {PostTypes.ReelLead.TotalMinutes:0} minutes ahead, so Meta has time to prepare it."
                    : "Choose a future date and time.");

            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE content_creator.agent_run_drafts
                   SET publish_state = 'scheduled',
                       publish_at = @scheduledFor,
                       publish_note = NULL,
                       updated_at = now()
                 WHERE workspace_id = @workspaceId
                   AND post_id = @postId;
                """, new { workspaceId, postId, scheduledFor }, tx, cancellationToken: ct));

            await tx.CommitAsync(ct);
            return Result<Post>.Success(updated.ToModel());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Conflict<Post>("This draft already has another post scheduled or being sent through that account.");
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
        {
            logger.LogWarning("Rescheduling post {PostId} was refused by a check: constraint {Constraint}.", postId, ex.ConstraintName);
            return Invalid<Post>("The new schedule time was refused by the database.");
        }
    }

    private static Task<PostRow?> ReadAsync(NpgsqlConnection conn, Guid workspaceId, Guid postId, CancellationToken ct) =>
        conn.QuerySingleOrDefaultAsync<PostRow>(new CommandDefinition(
            $"SELECT {Columns} FROM geek_publishing.posts WHERE id = @postId AND workspace_id = @workspaceId;",
            new { workspaceId, postId }, cancellationToken: ct));

    /// <summary>A new post as Publishing sends it, checked here before the database's own checks see it.</summary>
    public static string? NewPostProblem(NewPostCommand? post)
    {
        if (post is null) return "A post is required.";
        if (post.DraftId == Guid.Empty) return "A draft is required.";
        if (post.AccountId == Guid.Empty) return "An account is required.";
        if (post.ScheduledFor == default) return "A time is required.";
        if (PostPlatforms.CopiedOut(post.Platform) is { } copiedOut) return copiedOut;
        if (!PostPlatforms.Posted.Contains(post.Platform)) return $"A network is one of {string.Join(", ", PostPlatforms.Posted)}.";
        if (!PostTypes.Publishable.Contains(post.PostType))
            return $"A {post.PostType} is not published; it is copied from the planner. A post is one of {string.Join(", ", PostTypes.Publishable)}.";
        if (!PostTypes.Fits(post.PostType, post.Platform)) return $"A {post.PostType} is not sent to {post.Platform}.";
        if (Blank(post.BodyText)) return "A post's text is required.";
        if (post.BodyText.Contains('\0')) return "A post's text cannot hold a NUL character.";
        if (AgentRunDraftRepository.TitleProblem(post.Title) is { } titleProblem) return titleProblem;
        var isCarousel = PostTypes.IsCarousel(post.PostType);
        if (!isCarousel)
        {
            if ((post.CarouselSlides is { } nonCarouselSlides && IsJson(nonCarouselSlides)) || post.SlideMediaIds is { Count: > 0 })
                return "Only a carousel has slides.";
        }
        else
        {
            if (post.CarouselSlides is { } cs && IsJson(cs) && !IsJsonArray(cs))
                return "A carousel's slides are a JSON array.";
            if (post.PostType == PostTypes.CarouselPdf)
            {
                if (!IsJsonArray(post.CarouselSlides) && post.MediaId is null)
                    return "A carousel names its PDF on the media server. Edit its slides to draw one, then schedule it.";
            }
            else if (post.PostType == PostTypes.CarouselImages)
            {
                if (post.SlideMediaIds is { Count: > 0 } slideIds)
                {
                    if (slideIds.Count is < 2 or > 10)
                        return "A photo carousel takes 2 to 10 slide images.";
                    if (slideIds.Any(id => id == Guid.Empty))
                        return "Every carousel slide media id must be a non-empty UUID.";
                }
                else if (!IsJsonArray(post.CarouselSlides))
                {
                    return "A carousel requires 2 to 10 slide images or slide text.";
                }
            }
        }
        if (post.Hashtags is { } tags && IsJson(tags))
        {
            if (!PostTypes.TakesHashtags(post.PostType, post.Platform)) return "Only a LinkedIn post has hashtags.";
            if (PostHashtags.Problem(tags) is { } tagProblem) return tagProblem;
        }
        if (post.MediaId == Guid.Empty) return "A media id cannot be empty.";
        if (post.PostType == PostTypes.ShortVideo && post.MediaId is null) return "A Short names its file on the media server.";
        if (post.PostType == PostTypes.VideoLongForm && post.MediaId is null) return "A YouTube video names its file on the media server.";
        if (post.PostType == PostTypes.Graphic && post.MediaId is null) return "A graphic names its file on the media server.";
        if (PostLinks.Problem(post.LinkUrl) is { } linkProblem) return linkProblem;
        // A LinkedIn PDF carousel is sent as the PDF its draft names; nothing draws one at send time.
        // An Instagram multi-image carousel renders 2..10 JPEGs from its slides.
        if (post.PostType == PostTypes.CarouselPdf && post.MediaId is null) return "A carousel names its PDF on the media server. Edit its slides to draw one, then schedule it.";
        if (!Blank(post.FirstCommentText))
        {
            if (!FirstCommentStatuses.SupportedForPlatform(post.Platform))
                return "First comments are supported on LinkedIn and Facebook posts only.";
            if (post.FirstCommentText!.Contains('\0'))
                return "A first comment cannot hold a NUL character.";
            if (post.FirstCommentText.Trim().Length > 3000)
                return "A first comment is at most 3000 characters.";
        }
        if (post.UtmParamsJson is { } utm && IsJson(utm) && utm.ValueKind != System.Text.Json.JsonValueKind.Object)
            return "UTM parameters must be a JSON object.";
        if (post.MediaPreflightJson is { } preflight && IsJson(preflight) && preflight.ValueKind != System.Text.Json.JsonValueKind.Object)
            return "Media preflight report must be a JSON object.";
        if (!Blank(post.ValidationContentHash) && post.ValidationContentHash!.Trim().Length > 128)
            return "Validation content hash is at most 128 characters.";
        return null;
    }

    internal sealed class PostRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public Guid? DraftId { get; init; }
        public string Platform { get; init; } = "";
        public string PostType { get; init; } = "";
        public string? Title { get; init; }
        public string BodyText { get; init; } = "";
        public Guid? MediaId { get; init; }
        public string? CarouselSlides { get; init; }
        public string? Hashtags { get; init; }
        public string Status { get; init; } = "";
        public DateTime ScheduledFor { get; init; }
        public DateTime? PublishedAt { get; init; }
        public string? ErrorMessage { get; init; }
        public DateTime CreatedAt { get; init; }
        public DateTime UpdatedAt { get; init; }
        public Guid? AccountId { get; init; }
        public string? PlatformMediaId { get; init; }
        public DateTime? PreparedAt { get; init; }
        public string? PlatformPostId { get; init; }
        public string? ClaimId { get; init; }
        public DateTime? ClaimedUntil { get; init; }
        public string? YouTubePrivacy { get; init; }
        public bool? YouTubeMadeForKids { get; init; }
        public bool? YouTubeAlteredContent { get; init; }
        public string? LinkUrl { get; init; }
        public string? FailureKind { get; init; }
        public string? FirstCommentText { get; init; }
        public string? FirstCommentPlatformId { get; init; }
        public string? FirstCommentStatus { get; init; }
        public string? UtmParamsJson { get; init; }
        public string? ValidationContentHash { get; init; }
        public string? MediaPreflightJson { get; init; }
        public string? SlideMediaIds { get; init; }

        public Post ToModel() => new(
            Id, WorkspaceId, DraftId, Platform, PostType, Title, BodyText, MediaId, ParseJson(CarouselSlides), ParseJson(Hashtags), Status,
            Utc(ScheduledFor), Utc(PublishedAt), ErrorMessage, Utc(CreatedAt), Utc(UpdatedAt), AccountId, PlatformMediaId, Utc(PreparedAt),
            PlatformPostId, ClaimId, Utc(ClaimedUntil), YouTubePrivacy, YouTubeMadeForKids, YouTubeAlteredContent, LinkUrl, FailureKind,
            FirstCommentText, FirstCommentPlatformId, FirstCommentStatus, ParseJson(UtmParamsJson), ValidationContentHash, ParseJson(MediaPreflightJson),
            ParseGuidList(SlideMediaIds));

        private static IReadOnlyList<Guid>? ParseGuidList(string? json) =>
            string.IsNullOrWhiteSpace(json) ? null : System.Text.Json.JsonSerializer.Deserialize<List<Guid>>(json);
    }

    private sealed class FailedSend
    {
        public Guid Id { get; init; }
        public string? ErrorMessage { get; init; }
        public string? FailureKind { get; init; }
    }

    private sealed class DraftKind
    {
        public string Platform { get; init; } = "";
        public string PostType { get; init; } = "";
        public Guid? MediaId { get; init; }
        public string? LinkUrl { get; init; }
        public Guid? RunId { get; init; }
        public Guid? PictureMediaId { get; init; }
    }

    private sealed class AccountState
    {
        public string Platform { get; init; } = "";
        public string Status { get; init; } = "";
        public string? StatusReason { get; init; }
        public bool Renewable { get; init; }
        public DateTime? AccessExpiresAt { get; init; }
    }
}
