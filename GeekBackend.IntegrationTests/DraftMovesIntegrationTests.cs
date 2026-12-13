extern alias GeekRepo;

using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekRepo::GeekRepository.Infrastructure;
using GeekRepo::GeekRepository.Repositories.ContentCreator.MultiAgent;
using GeekRepo::GeekRepository.Repositories.Workspaces;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace GeekBackend.IntegrationTests;

/// <summary>
/// The Planner's moves and edits against a real Postgres (Jeff, 10 Dec 2026: "Can we change the Calendar to allow edits and drag and drop
/// scheduling?", "Can we enable Drag and Drop of prior day or expired jobs."): migration 0135 applies; a campaign draft moved off its slot
/// is replaced where it stands when its day is written again, never doubled; a daily day written again leaves a place a moved draft holds;
/// a missed draft moved ahead comes back waiting for approval; an edit changes words and keeps the time. Runs only with TEST_DATABASE_URL
/// set; GeekBackend.Tests' MovedDraftsTests holds the same rules through in-memory stores on every run.
/// </summary>
public sealed class DraftMovesIntegrationTests
{
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    /// <summary>A day far enough ahead that every time used here is still ahead whenever the suite runs.</summary>
    private static readonly DateOnly Day = new(2031, 3, 11);

    private static DateTimeOffset At(DateOnly day, int hour, int minute = 0)
    {
        var wall = day.ToDateTime(new TimeOnly(hour, minute), DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, NewYork.GetUtcOffset(wall)).ToUniversalTime();
    }

    private static NpgsqlConnectionFactory Db() => new(IntegrationTestConfig.DatabaseUrl!);

    private static AgentRunDraftRepository Drafts() => new(Db(), NullLogger<AgentRunDraftRepository>.Instance);

    private static async Task<Guid> WorkspaceAsync()
    {
        var made = await new GeekWorkspaceRepository(Db(), NullLogger<GeekWorkspaceRepository>.Instance)
            .CreateAsync(new CreateWorkspaceCommand(Guid.NewGuid(), "Draft moves integration test", Demo: true));
        Assert.True(made.IsSuccess, made.Error);
        return made.Value!.Id;
    }

    /// <summary>A graphic GeekAPI drew for <paramref name="day"/>, recorded and not yet stored, named as DailyPostGraphics names it.</summary>
    private static async Task<Guid> DrawnAsync(Guid workspaceId, DateOnly day, string place, string? variant = null)
    {
        var mediaId = Guid.NewGuid();
        var recorded = await new StagedMediaRepository(Db(), NullLogger<StagedMediaRepository>.Instance).RecordDrawnAsync(workspaceId,
            new RecordDrawnMediaCommand(mediaId, null, MediaFileKinds.Image, $"{day:yyyy-MM-dd} payroll-night {place}{(variant is null ? "" : $" {variant}")} square.jpg", "image/jpeg"));
        Assert.True(recorded.IsSuccess, recorded.Error);
        return mediaId;
    }

    private static async Task<SaveCampaignDraftsCommand> CampaignDayAsync(Guid workspaceId, string caption)
    {
        var drafts = new List<NewCampaignDraft>();
        foreach (var place in DailyPostPlaces.All)
            foreach (var variant in CampaignVariants.All)
                drafts.Add(new NewCampaignDraft(place, variant, $"Callout {variant}", CampaignVariants.PlannedAt(Day, variant, NewYork), "Payroll Night", caption,
                    await DrawnAsync(workspaceId, Day, place, variant)));
        return new SaveCampaignDraftsCommand("integration-week", Day, DailyPostKinds.Problem, "Gusto", "AI Payroll Tax", drafts);
    }

    private static async Task<int> CountAsync(Guid workspaceId, string method)
    {
        await using var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl);
        await conn.OpenAsync();
        await using var count = new NpgsqlCommand(
            "SELECT count(*)::int FROM content_creator.agent_run_drafts WHERE workspace_id = @w AND method = @m", conn);
        count.Parameters.AddWithValue("w", workspaceId);
        count.Parameters.AddWithValue("m", method);
        return (int)(await count.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task A_campaign_draft_moved_off_its_slot_is_rewritten_where_it_stands_and_never_doubled()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        var workspaceId = await WorkspaceAsync();
        var repository = Drafts();

        var first = await repository.SaveCampaignAsync(workspaceId, await CampaignDayAsync(workspaceId, "The first words."));
        Assert.True(first.IsSuccess, first.Error);
        Assert.Equal(12, first.Value!.Count);
        Assert.All(first.Value, d => Assert.Equal(Day, d.WrittenFor));

        // Facebook's A, moved to 2:30 PM the next day: its day and time change, the day it was written for does not.
        var facebookA = first.Value.Single(d => d.Platform == PostPlatforms.Facebook && d.Variant == CampaignVariants.A);
        var to = At(Day.AddDays(1), 14, 30);
        var moved = await repository.RescheduleAsync(workspaceId, facebookA.Id, new RescheduleDraftCommand(to, Day.AddDays(1)));
        Assert.True(moved.IsSuccess, moved.Error);
        Assert.Equal((to, Day.AddDays(1), Day), (moved.Value!.Draft.PlannedAt!.Value, moved.Value.Draft.PlannedFor!.Value, moved.Value.Draft.WrittenFor!.Value));

        // Its sibling B's instant is a true clash.
        var facebookB = first.Value.Single(d => d.Platform == PostPlatforms.Facebook && d.Variant == CampaignVariants.B);
        var clash = await repository.RescheduleAsync(workspaceId, facebookB.Id, new RescheduleDraftCommand(to, Day.AddDays(1)));
        Assert.Equal(StoreFailureCodes.Conflict, clash.ErrorCode);

        // The day written again: twelve drafts still, the moved one replaced where it stands with the new words.
        var again = await repository.SaveCampaignAsync(workspaceId, await CampaignDayAsync(workspaceId, "The second words."));
        Assert.True(again.IsSuccess, again.Error);
        Assert.Equal(12, await CountAsync(workspaceId, AgentRunDraftMethods.CampaignPost));
        var rewritten = again.Value!.Single(d => d.Id == facebookA.Id);
        Assert.Equal(("The second words.", to, Day.AddDays(1)), (rewritten.BodyText, rewritten.PlannedAt!.Value, rewritten.PlannedFor!.Value));
        Assert.Equal(DraftReviewStates.Waiting, rewritten.ReviewState);
    }

    [Fact]
    public async Task A_daily_day_written_again_leaves_a_place_a_moved_draft_holds_and_finds_its_own_moved_draft()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        var workspaceId = await WorkspaceAsync();
        var repository = Drafts();

        async Task<SaveDailyDraftsCommand> DailyDayAsync(DateOnly day, string caption)
        {
            var drafts = new List<NewDailyDraft>();
            foreach (var place in DailyPostPlaces.All) drafts.Add(new NewDailyDraft(place, "Know Which Ads Pay", caption, await DrawnAsync(workspaceId, day, place)));
            return new SaveDailyDraftsCommand(day, DailyPostKinds.On(day), drafts);
        }

        var monday = await repository.SaveDailyAsync(workspaceId, await DailyDayAsync(Day, "Monday's words."));
        Assert.True(monday.IsSuccess, monday.Error);
        var facebook = monday.Value!.Single(d => d.Platform == PostPlatforms.Facebook);

        // Moved onto the next day, which is not written yet.
        var to = At(Day.AddDays(1), 11);
        var moved = await repository.RescheduleAsync(workspaceId, facebook.Id, new RescheduleDraftCommand(to, Day.AddDays(1)));
        Assert.True(moved.IsSuccess, moved.Error);

        // Writing that day leaves the Facebook place to the moved draft: three saved.
        var tuesday = await repository.SaveDailyAsync(workspaceId, await DailyDayAsync(Day.AddDays(1), "Tuesday's words."));
        Assert.True(tuesday.IsSuccess, tuesday.Error);
        Assert.Equal(3, tuesday.Value!.Count);
        Assert.DoesNotContain(tuesday.Value, d => d.Platform == PostPlatforms.Facebook);

        // Writing its own day again finds it where it stands: four saved, none added.
        var mondayAgain = await repository.SaveDailyAsync(workspaceId, await DailyDayAsync(Day, "Monday's words again."));
        Assert.True(mondayAgain.IsSuccess, mondayAgain.Error);
        Assert.Equal(7, await CountAsync(workspaceId, AgentRunDraftMethods.DailyPost));
        var kept = mondayAgain.Value!.Single(d => d.Id == facebook.Id);
        Assert.Equal(("Monday's words again.", to, Day.AddDays(1), Day), (kept.BodyText, kept.PlannedAt!.Value, kept.PlannedFor!.Value, kept.WrittenFor!.Value));
    }

    [Fact]
    public async Task A_missed_draft_moved_ahead_waits_for_approval_and_an_edit_keeps_its_time()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        var workspaceId = await WorkspaceAsync();
        var repository = Drafts();
        var saved = await repository.SaveCampaignAsync(workspaceId, await CampaignDayAsync(workspaceId, "The words."));
        Assert.True(saved.IsSuccess, saved.Error);
        var draft = saved.Value![0];

        // Approved, then missed by approving's pass (the claim and the finish it writes).
        Assert.True((await repository.ApproveAsync(workspaceId, draft.Id)).IsSuccess);
        Assert.True((await repository.ClaimPublishAsync(draft.Id)).IsSuccess);
        var missed = await repository.FinishPublishAsync(draft.Id, new FinishDraftPublishCommand(DraftPublishStates.Missed, draft.PlannedAt!.Value, null, "Its slot had passed."));
        Assert.True(missed.IsSuccess, missed.Error);

        // An edit changes its words and keeps its time. It was approved, and an edit invalidates approval (unapproved words never
        // publish), so it is waiting for approval again with no publish state.
        var edited = await repository.EditAsync(workspaceId, draft.Id,
            new EditDraftCommand(missed.Value!.UpdatedAt, "New words.", "Payroll Panic", "Callout A"));
        Assert.True(edited.IsSuccess, edited.Error);
        Assert.Equal(("New words.", "Payroll Panic", DraftReviewStates.Waiting, (string?)null, draft.PlannedAt),
            (edited.Value!.Draft.BodyText, edited.Value.Draft.Title, edited.Value.Draft.ReviewState, edited.Value.Draft.PublishState, edited.Value.Draft.PlannedAt));
        // A second edit from the same read is refused: the draft changed since.
        var stale = await repository.EditAsync(workspaceId, draft.Id, new EditDraftCommand(missed.Value.UpdatedAt, "Older words.", "Payroll Night", "Callout A"));
        Assert.Equal(StoreFailureCodes.Conflict, stale.ErrorCode);

        // Moved ahead: revived, waiting for approval, never approved or scheduled by the move.
        var revived = await repository.RescheduleAsync(workspaceId, draft.Id, new RescheduleDraftCommand(At(Day.AddDays(2), 9), Day.AddDays(2)));
        Assert.True(revived.IsSuccess, revived.Error);
        var after = revived.Value!.Draft;
        Assert.Equal((DraftReviewStates.Waiting, (DateTimeOffset?)null, (string?)null, (Guid?)null, (string?)null),
            (after.ReviewState, after.ReviewedAt, after.PublishState, after.PostId, after.PublishNote));
        Assert.Null(revived.Value.RemovedPostId);
    }
}
