using Dapper;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Repurposing.RepurposingDb;

namespace GeekRepository.Repositories.Repurposing;

/// <summary>
/// geek_repurposing.held_posts over Dapper, one tenant at a time: the planner reads, edits, deletes, schedules and unschedules posts
/// here. Drafts are written only by a workflow's completion (<see cref="RepurposeWorkflowRepository.CompleteWithHeldPostsAsync"/>),
/// and a scheduled post is sent only by the sender (<see cref="HeldPostSendingRepository"/>). An edit or delete is compare-and-set on
/// the post's state, so a post that was scheduled a moment ago is never edited or deleted under the scheduler.
/// </summary>
public sealed class HeldPostRepository(IDbConnectionFactory db, ILogger<HeldPostRepository> logger) : IHeldPostStore
{
    internal const string Columns = """
        id AS Id,
        tenant_id AS TenantId,
        workflow_id AS WorkflowId,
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
        youtube_altered_content AS YouTubeAlteredContent
        """;

    public async Task<Result<IReadOnlyList<HeldPost>>> ListAsync(Guid tenantId, string? status, int limit, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty) return Invalid<IReadOnlyList<HeldPost>>("A tenant is required.");
        if (status is not null && !HeldPostStatuses.All.Contains(status))
            return Invalid<IReadOnlyList<HeldPost>>($"A status is one of {string.Join(", ", HeldPostStatuses.All)}.");
        if (LimitProblem(limit) is { } problem) return Invalid<IReadOnlyList<HeldPost>>(problem);

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<HeldPostRow>(new CommandDefinition($"""
            SELECT {Columns}
              FROM geek_repurposing.held_posts
             WHERE tenant_id = @tenantId
               AND (@status::text IS NULL OR status = @status)
             ORDER BY created_at DESC, id
             LIMIT @limit;
            """, new { tenantId, status, limit }, cancellationToken: ct));
        return Result<IReadOnlyList<HeldPost>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    public async Task<Result<HeldPost>> GetAsync(Guid tenantId, Guid heldPostId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || heldPostId == Guid.Empty) return Invalid<HeldPost>("A tenant and a post are required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<HeldPostRow>(new CommandDefinition(
            $"SELECT {Columns} FROM geek_repurposing.held_posts WHERE id = @heldPostId AND tenant_id = @tenantId;",
            new { tenantId, heldPostId }, cancellationToken: ct));
        return row is null ? NotFound<HeldPost>("No post has that id.") : Result<HeldPost>.Success(row.ToModel());
    }

    public async Task<Result<HeldPost>> UpdateDraftAsync(Guid tenantId, Guid heldPostId, UpdateHeldPostDraftCommand command, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || heldPostId == Guid.Empty) return Invalid<HeldPost>("A tenant and a post are required.");
        if (command is null) return Invalid<HeldPost>("An edit is required.");
        if (Blank(command.BodyText)) return Invalid<HeldPost>("A post's text is required.");
        if (command.BodyText.Contains('\0')) return Invalid<HeldPost>("A post's text cannot hold a NUL character.");
        if (TitleProblem(command.Title) is { } titleProblem) return Invalid<HeldPost>(titleProblem);
        if (command.CarouselSlides is { } slides && IsJson(slides) && !IsJsonArray(slides))
            return Invalid<HeldPost>("A carousel's slides are a JSON array.");
        if (command.Hashtags is { } tags && IsJson(tags) && HeldPostHashtags.Problem(tags) is { } tagProblem)
            return Invalid<HeldPost>(tagProblem);

        try
        {
            await using var conn = await OpenAsync(db, ct);
            var row = await conn.QuerySingleOrDefaultAsync<HeldPostRow>(new CommandDefinition($"""
                UPDATE geek_repurposing.held_posts
                   SET title = @Title,
                       body_text = @BodyText,
                       carousel_slides = COALESCE(@CarouselSlides::jsonb, carousel_slides),
                       hashtags = COALESCE(@Hashtags::jsonb, hashtags)
                 WHERE id = @heldPostId
                   AND tenant_id = @tenantId
                   AND status = 'draft'
                   AND (@CarouselSlides::jsonb IS NULL OR post_type = 'carousel_pdf')
                   AND (@Hashtags::jsonb IS NULL OR post_type = 'authority_post')
                RETURNING {Columns};
                """,
                new
                {
                    tenantId,
                    heldPostId,
                    Title = Blank(command.Title) ? null : command.Title!.Trim(),
                    command.BodyText,
                    CarouselSlides = JsonText(command.CarouselSlides),
                    Hashtags = JsonText(command.Hashtags),
                },
                cancellationToken: ct));
            if (row is not null) return Result<HeldPost>.Success(row.ToModel());

            var current = await ReadAsync(conn, tenantId, heldPostId, ct);
            if (current is null) return NotFound<HeldPost>("No post has that id.");
            if (current.Status != HeldPostStatuses.Draft) return Conflict<HeldPost>($"The post is {current.Status}; only a draft is edited.");
            return Invalid<HeldPost>(command.CarouselSlides is { } sent && IsJson(sent) ? "Only a carousel has slides." : "Only a LinkedIn post has hashtags.");
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
        {
            logger.LogWarning("A draft edit was refused by a check: constraint {Constraint}.", ex.ConstraintName);
            return Invalid<HeldPost>("The edit was refused by the database.");
        }
    }

    /// <summary>
    /// Schedules a draft, moves a scheduled post, or schedules a failed post again (its failure, and anything a send left on it, cleared),
    /// through a connected account of the post's network at a time still ahead. A YouTube Short is scheduled only with YouTube's three
    /// answers and words YouTube takes; any other post is refused with answers.
    /// </summary>
    public async Task<Result<HeldPost>> ScheduleAsync(Guid tenantId, Guid heldPostId, ScheduleHeldPostCommand command, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || heldPostId == Guid.Empty) return Invalid<HeldPost>("A tenant and a post are required.");
        if (command is null || command.AccountId == Guid.Empty) return Invalid<HeldPost>("An account is required.");
        if (command.ScheduledFor == default) return Invalid<HeldPost>("A time is required.");
        if (command.YouTube is { } given && YouTubeShortRules.AnswersProblem(given.Privacy, given.MadeForKids, given.AlteredContent) is { } answerProblem)
            return Invalid<HeldPost>(answerProblem);

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var post = await conn.QuerySingleOrDefaultAsync<HeldPostRow>(new CommandDefinition(
            $"SELECT {Columns} FROM geek_repurposing.held_posts WHERE id = @heldPostId AND tenant_id = @tenantId FOR UPDATE;",
            new { tenantId, heldPostId }, tx, cancellationToken: ct));
        if (post is null) return NotFound<HeldPost>("No post has that id.");
        if (!HeldPostTypes.Publishable.Contains(post.PostType))
            return Invalid<HeldPost>($"A {post.PostType} is not published; it is copied from the planner.");
        if (post.Status is not (HeldPostStatuses.Draft or HeldPostStatuses.Scheduled or HeldPostStatuses.Failed))
            return Conflict<HeldPost>($"The post is {post.Status}; only a draft, a scheduled or a failed post is scheduled.");

        var youTubeShort = HeldPostTypes.IsYouTubeShort(post.PostType, post.Platform);
        if (youTubeShort)
        {
            if (command.YouTube is null) return Invalid<HeldPost>(YouTubeShortRules.PrivacyQuestion);
            if (YouTubeShortRules.WordsProblem(post.Title, post.BodyText) is { } wordsProblem) return Invalid<HeldPost>(wordsProblem);
        }
        else if (command.YouTube is not null)
        {
            return Invalid<HeldPost>($"Only a YouTube Short is asked YouTube's questions; this post is a {post.PostType} for {post.Platform}.");
        }

        // Shared, so a disconnect (which deletes the account) waits for this schedule or this schedule waits for it.
        var account = await conn.QuerySingleOrDefaultAsync<AccountState>(new CommandDefinition("""
            SELECT platform AS Platform, status AS Status, status_reason AS StatusReason,
                   refresh_token IS NOT NULL AS Renewable, access_expires_at AS AccessExpiresAt
              FROM geek_repurposing.social_accounts
             WHERE id = @AccountId AND tenant_id = @tenantId
               FOR SHARE;
            """, new { tenantId, command.AccountId }, tx, cancellationToken: ct));
        if (account is null) return NotFound<HeldPost>("No connected account has that id.");
        if (account.Status != SocialAccountStatuses.Connected)
            return Conflict<HeldPost>($"The account must be connected again: {account.StatusReason}");
        if (SocialAccountPlatforms.Network(account.Platform) != post.Platform)
            return Invalid<HeldPost>($"A {post.Platform} post is not sent through a {account.Platform} account.");
        var scheduledFor = command.ScheduledFor.ToUniversalTime();
        if (!account.Renewable && Utc(account.AccessExpiresAt) is { } accessEnds && scheduledFor >= accessEnds)
            return Invalid<HeldPost>(
                $"The account's access ends {accessEnds:yyyy-MM-dd HH:mm} UTC and {post.Platform} gave no way to renew it. Schedule the post before then, or connect the account again.");
        var reel = HeldPostTypes.IsReel(post.PostType, post.Platform);
        var lead = reel ? HeldPostTypes.ReelLead : TimeSpan.Zero;

        var row = await conn.QuerySingleOrDefaultAsync<HeldPostRow>(new CommandDefinition($"""
            UPDATE geek_repurposing.held_posts
               SET status = 'scheduled',
                   account_id = @AccountId,
                   scheduled_for = @ScheduledFor,
                   platform_media_id = NULL,
                   prepared_at = NULL,
                   platform_post_id = NULL,
                   published_at = NULL,
                   error_message = NULL,
                   youtube_privacy = @YouTubePrivacy,
                   youtube_made_for_kids = @YouTubeMadeForKids,
                   youtube_altered_content = @YouTubeAlteredContent
             WHERE id = @heldPostId
               AND tenant_id = @tenantId
               AND status IN ('draft', 'scheduled', 'failed')
               AND @ScheduledFor > now() + @lead
            RETURNING {Columns};
            """,
            new
            {
                tenantId,
                heldPostId,
                command.AccountId,
                ScheduledFor = scheduledFor,
                lead,
                YouTubePrivacy = youTubeShort ? command.YouTube!.Privacy : null,
                YouTubeMadeForKids = youTubeShort ? command.YouTube!.MadeForKids : (bool?)null,
                YouTubeAlteredContent = youTubeShort ? command.YouTube!.AlteredContent : (bool?)null,
            },
            tx, cancellationToken: ct));
        if (row is null)
            return Invalid<HeldPost>(reel
                ? $"A Reel is scheduled at least {HeldPostTypes.ReelLead.TotalMinutes:0} minutes ahead, so Meta has time to prepare it."
                : "That time has passed.");

        await tx.CommitAsync(ct);
        return Result<HeldPost>.Success(row.ToModel());
    }

    public async Task<Result<HeldPost>> UnscheduleAsync(Guid tenantId, Guid heldPostId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || heldPostId == Guid.Empty) return Invalid<HeldPost>("A tenant and a post are required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<HeldPostRow>(new CommandDefinition($"""
            UPDATE geek_repurposing.held_posts
               SET status = 'draft',
                   account_id = NULL,
                   scheduled_for = NULL,
                   platform_media_id = NULL,
                   prepared_at = NULL,
                   youtube_privacy = NULL,
                   youtube_made_for_kids = NULL,
                   youtube_altered_content = NULL
             WHERE id = @heldPostId
               AND tenant_id = @tenantId
               AND status = 'scheduled'
            RETURNING {Columns};
            """, new { tenantId, heldPostId }, cancellationToken: ct));
        if (row is not null) return Result<HeldPost>.Success(row.ToModel());

        var current = await ReadAsync(conn, tenantId, heldPostId, ct);
        return current is null
            ? NotFound<HeldPost>("No post has that id.")
            : Conflict<HeldPost>($"The post is {current.Status}; only a scheduled post is unscheduled.");
    }

    public async Task<Result<bool>> DeleteAsync(Guid tenantId, Guid heldPostId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || heldPostId == Guid.Empty) return Invalid<bool>("A tenant and a post are required.");

        await using var conn = await OpenAsync(db, ct);
        var deleted = await conn.ExecuteAsync(new CommandDefinition("""
            DELETE FROM geek_repurposing.held_posts
             WHERE id = @heldPostId
               AND tenant_id = @tenantId
               AND status IN ('draft', 'failed');
            """, new { tenantId, heldPostId }, cancellationToken: ct));
        if (deleted == 1) return Result<bool>.Success(true);

        var current = await ReadAsync(conn, tenantId, heldPostId, ct);
        return current is null
            ? NotFound<bool>("No post has that id.")
            : Conflict<bool>($"The post is {current.Status}; only a draft or a failed post is deleted.");
    }

    private static Task<HeldPostRow?> ReadAsync(NpgsqlConnection conn, Guid tenantId, Guid heldPostId, CancellationToken ct) =>
        conn.QuerySingleOrDefaultAsync<HeldPostRow>(new CommandDefinition(
            $"SELECT {Columns} FROM geek_repurposing.held_posts WHERE id = @heldPostId AND tenant_id = @tenantId;",
            new { tenantId, heldPostId }, cancellationToken: ct));

    /// <summary>A draft as the planner step writes it, checked here before the database's own checks see it.</summary>
    internal static string? NewPostProblem(NewHeldPost? post)
    {
        if (post is null) return "A draft is required.";
        if (!HeldPostPlatforms.All.Contains(post.Platform)) return $"A network is one of {string.Join(", ", HeldPostPlatforms.All)}.";
        if (!HeldPostTypes.All.Contains(post.PostType)) return $"A post type is one of {string.Join(", ", HeldPostTypes.All)}.";
        if (!HeldPostTypes.Fits(post.PostType, post.Platform)) return $"A {post.PostType} is not held for {post.Platform}.";
        if (Blank(post.BodyText)) return "A draft's text is required.";
        if (post.BodyText.Contains('\0')) return "A draft's text cannot hold a NUL character.";
        if (TitleProblem(post.Title) is { } titleProblem) return titleProblem;
        var isCarousel = post.PostType == HeldPostTypes.CarouselPdf;
        if (isCarousel != IsJsonArray(post.CarouselSlides))
            return isCarousel ? "A carousel's slides are a JSON array." : "Only a carousel has slides.";
        if (post.Hashtags is { } tags && IsJson(tags))
        {
            if (post.PostType != HeldPostTypes.AuthorityPost) return "Only a LinkedIn post has hashtags.";
            if (HeldPostHashtags.Problem(tags) is { } tagProblem) return tagProblem;
        }
        if (post.MediaId == Guid.Empty) return "A media id cannot be empty.";
        if (post.PostType == HeldPostTypes.ShortVideo && post.MediaId is null) return "A Short names its file on the media server.";
        return null;
    }

    private static string? TitleProblem(string? title)
    {
        if (title is null) return null;
        if (title.Trim().Length > 255) return "A title is at most 255 characters.";
        if (HasControl(title)) return "A title cannot hold control characters.";
        return null;
    }

    internal sealed class HeldPostRow
    {
        public Guid Id { get; init; }
        public Guid TenantId { get; init; }
        public Guid? WorkflowId { get; init; }
        public string Platform { get; init; } = "";
        public string PostType { get; init; } = "";
        public string? Title { get; init; }
        public string BodyText { get; init; } = "";
        public Guid? MediaId { get; init; }
        public string? CarouselSlides { get; init; }
        public string? Hashtags { get; init; }
        public string Status { get; init; } = "";
        public DateTime? ScheduledFor { get; init; }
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

        public HeldPost ToModel() => new(
            Id, TenantId, WorkflowId, Platform, PostType, Title, BodyText, MediaId, ParseJson(CarouselSlides), ParseJson(Hashtags), Status,
            Utc(ScheduledFor), Utc(PublishedAt), ErrorMessage, Utc(CreatedAt), Utc(UpdatedAt), AccountId, PlatformMediaId, Utc(PreparedAt),
            PlatformPostId, ClaimId, Utc(ClaimedUntil), YouTubePrivacy, YouTubeMadeForKids, YouTubeAlteredContent);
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
