using GeekApplication.Models.Catering;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekBackend.Tests.Catering;

/// <summary>
/// Sprint 7: the quote pipeline and tasks. Each quote's stage and its age, Lost only with a reason from the business's list, the Quotes
/// list's counts, follow-up days set by Send and the first open and moved forward by a logged follow-up, Today's follow-up rows, the
/// quote's Activity, Duplicate, and tasks that show on their owner's Today only.
/// </summary>
public class CateringQuotePipelineTests
{
    private static readonly DateTime Created = new(2026, 12, 1, 15, 0, 0, DateTimeKind.Utc);

    // ---- the rules ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_stage_is_lost_then_confirmed_accepted_viewed_sent_contacted_new()
    {
        var facts = new CateringStageFacts(Created, null, null, null, null, null, null);
        Assert.Equal(new CateringStage(CateringQuoteStages.New, Created), CateringQuotePipeline.StageOf(facts));
        facts = facts with { ContactedAt = Created.AddDays(1) };
        Assert.Equal(CateringQuoteStages.Contacted, CateringQuotePipeline.StageOf(facts).Stage);
        facts = facts with { SentAt = Created.AddDays(2) };
        Assert.Equal(new CateringStage(CateringQuoteStages.Sent, Created.AddDays(2)), CateringQuotePipeline.StageOf(facts));
        facts = facts with { ViewedAt = Created.AddDays(3) };
        Assert.Equal(new CateringStage(CateringQuoteStages.Viewed, Created.AddDays(3)), CateringQuotePipeline.StageOf(facts));
        // Sent again: Sent until the new link is opened.
        Assert.Equal(CateringQuoteStages.Sent, CateringQuotePipeline.StageOf(facts with { SentAt = Created.AddDays(4) }).Stage);
        facts = facts with { AcceptedAt = Created.AddDays(5) };
        Assert.Equal(CateringQuoteStages.Accepted, CateringQuotePipeline.StageOf(facts).Stage);
        facts = facts with { ConfirmedAt = Created.AddDays(6) };
        Assert.Equal(CateringQuoteStages.Confirmed, CateringQuotePipeline.StageOf(facts).Stage);
        Assert.Equal(CateringQuoteStages.Lost, CateringQuotePipeline.StageOf(facts with { LostAt = Created.AddDays(7) }).Stage);
    }

    [Fact]
    public void Only_an_open_quote_before_acceptance_can_be_lost_and_only_a_new_one_marked_contacted()
    {
        Assert.Null(CateringQuotePipeline.LostRefusal(CateringQuoteStages.Viewed));
        Assert.Equal("The client accepted this quote. Cancel the job instead.", CateringQuotePipeline.LostRefusal(CateringQuoteStages.Accepted));
        Assert.NotNull(CateringQuotePipeline.LostRefusal(CateringQuoteStages.Confirmed));
        Assert.NotNull(CateringQuotePipeline.LostRefusal(CateringQuoteStages.Lost));
        Assert.Null(CateringQuotePipeline.ContactedRefusal(CateringQuoteStages.New));
        Assert.NotNull(CateringQuotePipeline.ContactedRefusal(CateringQuoteStages.Sent));
    }

    [Fact]
    public void Follow_up_days_count_from_the_send_or_the_first_open_and_today_says_how_long()
    {
        var day = new DateOnly(2026, 12, 10);
        Assert.Equal(day.AddDays(3), CateringQuotePipeline.FollowUpAfter(day, CateringQuoteStages.Sent, 3, 2));
        Assert.Equal(day.AddDays(2), CateringQuotePipeline.FollowUpAfter(day, CateringQuoteStages.Viewed, 3, 2));
        Assert.True(CateringQuotePipeline.KeepsFollowUp(CateringQuoteStages.New));
        Assert.False(CateringQuotePipeline.KeepsFollowUp(CateringQuoteStages.Accepted));
        Assert.False(CateringQuotePipeline.KeepsFollowUp(CateringQuoteStages.Lost));
        Assert.Equal("Quote not opened for 4 days",
            CateringQuotePipeline.FollowUpNote(new(CateringQuoteStages.Sent, Created), day, day.AddDays(4)));
        Assert.Equal("Opened, not answered for 1 day",
            CateringQuotePipeline.FollowUpNote(new(CateringQuoteStages.Viewed, Created), day, day.AddDays(1)));
        Assert.Equal("Follow-up due", CateringQuotePipeline.FollowUpNote(new(CateringQuoteStages.Contacted, Created), day, day));
    }

    [Fact]
    public void A_list_is_one_to_thirty_short_items_with_no_repeats()
    {
        Assert.Null(CateringQuotePipeline.CheckList("lost reason", [" Price ", "", "Date"], out var cleaned));
        Assert.Equal(["Price", "Date"], cleaned);
        Assert.Equal("Keep at least one lost reason.", CateringQuotePipeline.CheckList("lost reason", ["  "], out _));
        Assert.Equal("\"Price\" is on the list twice.", CateringQuotePipeline.CheckList("lost reason", ["Price", "price"], out _));
        Assert.NotNull(CateringQuotePipeline.CheckList("lead source", [new string('x', 61)], out _));
        Assert.NotNull(CateringQuotePipeline.CheckList("lead source", Enumerable.Range(1, 31).Select(i => $"S{i}").ToList(), out _));
        Assert.Equal("Price", CateringQuotePipeline.ReasonOn(["Price", "No reply"], " price "));
        Assert.Null(CateringQuotePipeline.ReasonOn(["Price"], "Too far"));
        Assert.Null(CateringQuotePipeline.ReasonOn(["Price"], null));
        Assert.Equal("Follow-up days are 1 to 30.", CateringQuotePipeline.CheckDays(0, 2));
        Assert.Null(CateringQuotePipeline.CheckDays(null, 30));
    }

    [Fact]
    public void A_note_needs_words_and_a_task_needs_a_record_a_title_and_a_day()
    {
        Assert.Null(CateringQuoteActivityKinds.Check(CateringQuoteActivityKinds.Call, null));
        Assert.Equal("Write the note.", CateringQuoteActivityKinds.Check(CateringQuoteActivityKinds.Note, "  "));
        Assert.NotNull(CateringQuoteActivityKinds.Check(CateringQuoteActivityKinds.Lost, "x"));
        Assert.Equal("Call logged by Ana: Left a voicemail", CateringQuoteActivityKinds.Text(CateringQuoteActivityKinds.Call, " Left a voicemail ", "Ana"));
        var task = new CateringAddTaskCommand(CateringTaskSubjects.Quote, Guid.NewGuid().ToString(), "Call Dana", new DateOnly(2026, 12, 14), null, "u1", "Ana");
        Assert.Null(CateringTasks.Check(task));
        Assert.NotNull(CateringTasks.Check(task with { SubjectKind = "invoice" }));
        Assert.Equal("Say what the task is.", CateringTasks.Check(task with { Title = " " }));
        Assert.Equal("Choose the day it is due.", CateringTasks.Check(task with { DueOn = null }));
    }

    [Fact]
    public void A_versions_changes_from_the_one_before_are_in_words()
    {
        var at = new DateTime(2027, 3, 4, 17, 0, 0, DateTimeKind.Utc);
        var before = new CateringVersionShape(40, "drop_off", at, "Office", [("Box lunch", 10, "included"), ("Chicha", 2, "optional")], 17_655);
        var after = before with { GuestCount = 50, Lines = [("Box lunch", 12, "included"), ("Flan", 6, "included")], TotalCents = 25_000 };
        Assert.Equal(["Guests 40 → 50", "Added Flan", "Removed Chicha", "Box lunch 10 → 12", "Total $176.55 → $250.00"],
            CateringVersionChanges.Between(before, after));
        Assert.Empty(CateringVersionChanges.Between(before, before));
    }

    // ---- the repository, in memory --------------------------------------------------------------------------------------------------

    private sealed record World(CateringDbContext Db, CateringJobRepository Jobs, Guid Location, Guid Box);

    private static readonly CateringActor Ana = new("user-ana", "Ana");
    private static readonly CateringActor Luis = new("user-luis", "Luis");

    private static World Seeded()
    {
        var business = Guid.NewGuid();
        var db = new CateringDbContext(new DbContextOptionsBuilder<CateringDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
            CateringTenant.For(business));
        db.Businesses.Add(new CateringBusinessRow { Id = business, Name = "Sabor", Slug = "sabor" });
        var location = new CateringLocationRow { Id = Guid.NewGuid(), Name = "Miami", TimeZone = "America/New_York", TaxRatePpm = 70000 };
        var box = new CateringItemRow { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Box lunch", PricingMode = "fixed", UnitPriceCents = 1500, LeadTimeMinutes = 0 };
        db.Locations.Add(location);
        db.Items.Add(box);
        db.SaveChanges();
        return new(db, new CateringJobRepository(db), location.Id, box.Id);
    }

    private static async Task<CateringQuote> QuoteAsync(World w, string name = "Dana Ruiz", bool customer = true)
    {
        var at = new DateTime(2027, 3, 4, 17, 0, 0, DateTimeKind.Utc);
        var quote = (await w.Jobs.CreateQuoteAsync(new CateringEventCommand(w.Location, null, name, "dana@example.com", null, null, null, "drop_off", 40,
            "1200 Brickell Ave", null, at.AddMinutes(-45), at.AddMinutes(-30), at, at.AddMinutes(90), [new(w.Box, 10)], null))).Value!;
        if (customer)
        {
            var booking = await w.Db.Bookings.FirstAsync(x => x.Id == quote.BookingId);
            booking.AccountGoCustomerId = $"cust_{name}";
            await w.Db.SaveChangesAsync();
        }
        return (await w.Jobs.GetQuoteAsync(quote.Id)).Value!;
    }

    private static DateOnly Today() => CateringTime.LocalDate(DateTime.UtcNow, CateringTime.Zone("America/New_York"));

    [Fact]
    public async Task A_new_quote_is_New_then_Contacted_and_cannot_be_lost_without_a_reason_from_the_list()
    {
        var w = Seeded();
        var quote = await QuoteAsync(w);
        Assert.Equal(CateringQuoteStages.New, quote.Pipeline!.Stage);
        var contacted = (await w.Jobs.MarkQuoteContactedAsync(quote.Id, Ana)).Value!;
        Assert.Equal(CateringQuoteStages.Contacted, contacted.Pipeline!.Stage);
        Assert.Contains(contacted.Proposal!.Activity, a => a.Text == "Marked contacted by Ana");
        Assert.False((await w.Jobs.MarkQuoteContactedAsync(quote.Id, Ana)).IsSuccess);

        var noReason = await w.Jobs.MarkQuoteLostAsync(quote.Id, new CateringMarkLostCommand(null, null), Ana);
        Assert.False(noReason.IsSuccess);
        Assert.Equal("Choose why the quote was lost, from Settings › Lists.", noReason.Error);
        Assert.False((await w.Jobs.MarkQuoteLostAsync(quote.Id, new CateringMarkLostCommand("Too far", null), Ana)).IsSuccess);

        var lost = (await w.Jobs.MarkQuoteLostAsync(quote.Id, new CateringMarkLostCommand("price", "Went with a cheaper caterer."), Ana)).Value!;
        Assert.Equal(CateringQuoteStages.Lost, lost.Pipeline!.Stage);
        Assert.Equal("Price", lost.Pipeline.LostReason);
        Assert.Contains(lost.Proposal!.Activity, a => a.Text == "Marked lost by Ana: Price. Went with a cheaper caterer.");
        Assert.False((await w.Jobs.SendProposalLinkAsync(quote.Id)).IsSuccess);

        var reopened = (await w.Jobs.ReopenQuoteAsync(quote.Id, Ana)).Value!;
        Assert.Equal(CateringQuoteStages.Contacted, reopened.Pipeline!.Stage);
        Assert.Null(reopened.Pipeline.LostReason);
    }

    [Fact]
    public async Task The_list_counts_each_stage_and_keeps_lost_quotes_for_thirty_days()
    {
        var w = Seeded();
        var a = await QuoteAsync(w, "A");
        var b = await QuoteAsync(w, "B");
        var c = await QuoteAsync(w, "C");
        var d = await QuoteAsync(w, "D");
        await w.Jobs.MarkQuoteContactedAsync(b.Id, Ana);
        var link = (await w.Jobs.SendProposalLinkAsync(c.Id)).Value!;
        await w.Jobs.OpenProposalAsync(link.Token);
        await w.Jobs.MarkQuoteLostAsync(d.Id, new CateringMarkLostCommand("No reply", null), Ana);

        var list = (await w.Jobs.ListQuotesAsync()).Value!;
        Assert.Equal(4, list.Count);
        Assert.Equal(CateringQuoteStages.New, list.Single(x => x.Id == a.Id).Stage);
        Assert.Equal(CateringQuoteStages.Contacted, list.Single(x => x.Id == b.Id).Stage);
        Assert.Equal(CateringQuoteStages.Viewed, list.Single(x => x.Id == c.Id).Stage);
        Assert.Equal("No reply", list.Single(x => x.Id == d.Id).LostReason);
        Assert.True(list.Single(x => x.Id == a.Id).ValueCents >= 15_000);

        // A quote lost more than 30 days ago leaves the list; a confirmed one is a job now.
        var lead = await w.Db.Leads.FirstAsync(x => x.Id == d.Id);
        lead.LostAt = DateTime.UtcNow.AddDays(-31);
        await w.Db.SaveChangesAsync();
        await w.Jobs.ConfirmQuoteAsync(a.Id, (await w.Jobs.GetQuoteAsync(a.Id)).Value!.Current.Version);
        var after = (await w.Jobs.ListQuotesAsync()).Value!;
        Assert.Equal(new HashSet<Guid> { b.Id, c.Id }, after.Select(x => x.Id).ToHashSet());
        Assert.Equal(CateringQuoteStages.Confirmed, (await w.Jobs.GetQuoteAsync(a.Id)).Value!.Pipeline!.Stage);
    }

    [Fact]
    public async Task Send_sets_the_follow_up_the_first_open_moves_it_and_logging_a_follow_up_moves_it_forward()
    {
        var w = Seeded();
        var quote = await QuoteAsync(w);
        var today = Today();
        var link = (await w.Jobs.SendProposalLinkAsync(quote.Id)).Value!;
        Assert.Equal(today.AddDays(3), (await w.Jobs.GetQuoteAsync(quote.Id)).Value!.Pipeline!.FollowUpOn);
        await w.Jobs.OpenProposalAsync(link.Token);
        var viewed = (await w.Jobs.GetQuoteAsync(quote.Id)).Value!;
        Assert.Equal(CateringQuoteStages.Viewed, viewed.Pipeline!.Stage);
        Assert.Equal(today.AddDays(2), viewed.Pipeline.FollowUpOn);

        // Staff bring it to today: Today shows the row, in words.
        await w.Jobs.SetQuoteFollowUpAsync(quote.Id, new CateringFollowUpCommand(today));
        var row = Assert.Single((await w.Jobs.ActionQueueAsync(null, null)).Value!, x => x.Kind == CateringActionKinds.FollowUp);
        Assert.Equal(quote.Id, row.JobId);
        Assert.Equal("Opened, not answered for 0 days", row.Note);

        // Logging a follow-up moves the row's date forward, so it leaves Today.
        var logged = (await w.Jobs.LogQuoteActivityAsync(quote.Id,
            new CateringQuoteActivityCommand(CateringQuoteActivityKinds.FollowUp, "Emailed to check in.", Ana.UserId, Ana.Name))).Value!;
        Assert.Equal(today.AddDays(2), logged.Pipeline!.FollowUpOn);
        Assert.Contains(logged.Proposal!.Activity, a => a.Text == "Followed up by Ana: Emailed to check in.");
        Assert.DoesNotContain((await w.Jobs.ActionQueueAsync(null, null)).Value!, x => x.Kind == CateringActionKinds.FollowUp);

        // A note leaves the date; a past day is refused.
        var noted = (await w.Jobs.LogQuoteActivityAsync(quote.Id, new CateringQuoteActivityCommand(CateringQuoteActivityKinds.Note, "Prefers email.", Ana.UserId, null))).Value!;
        Assert.Equal(today.AddDays(2), noted.Pipeline!.FollowUpOn);
        Assert.False((await w.Jobs.SetQuoteFollowUpAsync(quote.Id, new CateringFollowUpCommand(today.AddDays(-1)))).IsSuccess);
    }

    [Fact]
    public async Task Accepting_clears_the_follow_up_and_an_accepted_quote_cannot_be_lost()
    {
        var w = Seeded();
        var quote = await QuoteAsync(w);
        var link = (await w.Jobs.SendProposalLinkAsync(quote.Id)).Value!;
        var page = (await w.Jobs.OpenProposalAsync(link.Token)).Value!;
        var option = page.Options[0].Proposal;
        var accepted = await w.Jobs.AcceptProposalAsync(new CateringProposalAcceptCommand(link.Token, page.BookingVersion, option.ProposalVersionId,
            "Dana Ruiz", true, option.VersionNumber, null, null, "203.0.113.9", "test"));
        Assert.True(accepted.IsSuccess, accepted.Error);
        var after = (await w.Jobs.GetQuoteAsync(quote.Id)).Value!;
        Assert.Equal(CateringQuoteStages.Accepted, after.Pipeline!.Stage);
        Assert.Null(after.Pipeline.FollowUpOn);
        var lost = await w.Jobs.MarkQuoteLostAsync(quote.Id, new CateringMarkLostCommand("Price", null), Ana);
        Assert.Equal("The client accepted this quote. Cancel the job instead.", lost.Error);
    }

    [Fact]
    public async Task Marking_lost_stops_the_clients_link()
    {
        var w = Seeded();
        var quote = await QuoteAsync(w);
        var link = (await w.Jobs.SendProposalLinkAsync(quote.Id)).Value!;
        await w.Jobs.MarkQuoteLostAsync(quote.Id, new CateringMarkLostCommand("Price", null), Ana);
        var page = (await w.Jobs.OpenProposalAsync(link.Token)).Value!;
        Assert.Equal(CateringProposalLinkStates.Revoked, page.State);
        Assert.Null((await w.Jobs.GetQuoteAsync(quote.Id)).Value!.Pipeline!.FollowUpOn);
    }

    [Fact]
    public async Task Duplicate_copies_the_client_and_the_current_version_as_a_new_draft()
    {
        var w = Seeded();
        var quote = await QuoteAsync(w);
        await w.Jobs.SendProposalLinkAsync(quote.Id);
        var copy = (await w.Jobs.DuplicateQuoteAsync(quote.Id)).Value!;
        Assert.NotEqual(quote.Id, copy.Id);
        Assert.NotEqual(quote.BookingId, copy.BookingId);
        Assert.Equal(1, copy.Current.VersionNumber);
        Assert.Equal(CateringProposalStatuses.Draft, copy.Current.Status);
        Assert.Null(copy.Current.SentAt);
        Assert.Equal(quote.CustomerId, copy.CustomerId);
        Assert.Equal(quote.Current.Lines.Select(l => (l.Name, l.Quantity)), copy.Current.Lines.Select(l => (l.Name, l.Quantity)));
        Assert.Equal(CateringQuoteStages.New, copy.Pipeline!.Stage);
    }

    [Fact]
    public async Task Each_version_shows_its_sent_viewed_and_accepted_marks_and_what_changed()
    {
        var w = Seeded();
        var quote = await QuoteAsync(w);
        var link = (await w.Jobs.SendProposalLinkAsync(quote.Id)).Value!;
        await w.Jobs.OpenProposalAsync(link.Token);
        var at = new DateTime(2027, 3, 4, 17, 0, 0, DateTimeKind.Utc);
        var revised = await w.Jobs.ReviseQuoteAsync(quote.Id, (await w.Jobs.GetQuoteAsync(quote.Id)).Value!.Current.Version,
            new CateringEventCommand(w.Location, null, "Dana Ruiz", "dana@example.com", null, null, null, "drop_off", 50, "1200 Brickell Ave", null,
                at.AddMinutes(-45), at.AddMinutes(-30), at, at.AddMinutes(90), [new(w.Box, 12)], null));
        Assert.True(revised.IsSuccess, revised.Error);
        var versions = (await w.Jobs.GetQuoteAsync(quote.Id)).Value!.Proposal!.Versions;
        var first = versions.Single(v => v.Number == 1);
        var second = versions.Single(v => v.Number == 2);
        Assert.NotNull(first.SentAt);
        Assert.NotNull(first.ViewedAt);
        Assert.False(first.Accepted);
        Assert.Null(first.Changes);
        Assert.Null(second.ViewedAt);
        Assert.Contains("Guests 40 → 50", second.Changes!);
        Assert.Contains("Box lunch 10 → 12", second.Changes!);
    }

    [Fact]
    public async Task Booked_before_counts_the_clients_earlier_confirmed_jobs()
    {
        var w = Seeded();
        var first = await QuoteAsync(w);
        await w.Jobs.ConfirmQuoteAsync(first.Id, first.Current.Version);
        var second = await QuoteAsync(w);
        Assert.Equal(1, second.Pipeline!.BookedBefore);
        Assert.NotNull(second.Pipeline.LastBookedAt);
        var stranger = await QuoteAsync(w, "Someone else");
        Assert.Equal(0, stranger.Pipeline!.BookedBefore);
    }

    [Fact]
    public async Task A_lead_staff_enter_with_the_request_fields_keeps_its_source_and_is_New()
    {
        var w = Seeded();
        var lead = await w.Jobs.RequestQuoteAsync(new CateringQuoteRequestCommand(w.Location, "Dana Ruiz", null, "305-555-0100", "Bird Road Realty",
            new DateOnly(2027, 3, 4), 40, "buffet", "$2,000", "Office lunch", "Referral"));
        Assert.True(lead.IsSuccess, lead.Error);
        Assert.Equal("Referral", lead.Value!.Source);
        Assert.Equal(CateringQuoteStages.New, lead.Value.Pipeline!.Stage);
        Assert.Equal("draft", lead.Value.Current.Status);
        var guest = (await w.Jobs.RequestQuoteAsync(new CateringQuoteRequestCommand(w.Location, "Ana", "ana@example.com", null, null, null, null, null, null, null))).Value!;
        Assert.Equal("Quote request", guest.Source);
    }

    [Fact]
    public async Task Settings_lists_save_cleaned_and_refuse_a_repeat()
    {
        var w = Seeded();
        var defaults = (await w.Jobs.QuoteListsAsync()).Value!;
        Assert.Equal(CateringQuotePipeline.DefaultLostReasons, defaults.LostReasons);
        Assert.Equal(3, defaults.FollowUpUnopenedDays);
        var saved = (await w.Jobs.UpdateQuoteListsAsync(new UpdateCateringQuoteListsCommand([" Budget ", "Venue"], null, 5, null))).Value!;
        Assert.Equal(["Budget", "Venue"], saved.LostReasons);
        Assert.Equal(CateringQuotePipeline.DefaultLeadSources, saved.LeadSources);
        Assert.Equal(5, saved.FollowUpUnopenedDays);
        Assert.Equal(2, saved.FollowUpUnansweredDays);
        Assert.False((await w.Jobs.UpdateQuoteListsAsync(new UpdateCateringQuoteListsCommand(null, ["Web", "web"]))).IsSuccess);
        Assert.False((await w.Jobs.UpdateQuoteListsAsync(new UpdateCateringQuoteListsCommand(FollowUpUnansweredDays: 31))).IsSuccess);
    }

    [Fact]
    public async Task A_task_given_to_someone_else_is_not_on_my_today()
    {
        var w = Seeded();
        var quote = await QuoteAsync(w);
        await w.Jobs.SeePersonAsync(new CateringPersonCommand(Ana.UserId, "Ana", "ana@example.com"));
        await w.Jobs.SeePersonAsync(new CateringPersonCommand(Luis.UserId, "Luis", null));
        var today = Today();
        var mine = (await w.Jobs.AddTaskAsync(new CateringAddTaskCommand(CateringTaskSubjects.Quote, quote.Id.ToString(), "Call Dana", today, null, Ana.UserId, "Ana"))).Value!;
        var his = (await w.Jobs.AddTaskAsync(new CateringAddTaskCommand(CateringTaskSubjects.Quote, quote.Id.ToString(), "Price the tent", today, Luis.UserId, Ana.UserId, "Ana"))).Value!;
        await w.Jobs.AddTaskAsync(new CateringAddTaskCommand(CateringTaskSubjects.Quote, quote.Id.ToString(), "Next week", today.AddDays(7), null, Ana.UserId, "Ana"));
        Assert.Equal("Ana", mine.OwnerName);
        Assert.Equal("Luis", his.OwnerName);

        var anas = (await w.Jobs.MyTasksAsync(Ana.UserId, today)).Value!;
        Assert.Equal(["Call Dana"], anas.Select(t => t.Title));
        Assert.Equal("Dana Ruiz", anas[0].SubjectName);
        Assert.Equal(["Price the tent"], (await w.Jobs.MyTasksAsync(Luis.UserId, today)).Value!.Select(t => t.Title));
        Assert.Equal(3, (await w.Jobs.ListTasksAsync(CateringTaskSubjects.Quote, quote.Id.ToString())).Value!.Count);

        // Ticked done, it leaves my Today but stays on the record.
        await w.Jobs.SetTaskDoneAsync(mine.Id, true, Ana.UserId);
        Assert.Empty((await w.Jobs.MyTasksAsync(Ana.UserId, today)).Value!);
        Assert.NotNull((await w.Jobs.ListTasksAsync(CateringTaskSubjects.Quote, quote.Id.ToString())).Value!.Single(t => t.Id == mine.Id).DoneAt);

        // Someone who never signed in can't be given a task; a record that does not exist can't have one.
        Assert.False((await w.Jobs.AddTaskAsync(new CateringAddTaskCommand(CateringTaskSubjects.Quote, quote.Id.ToString(), "x", today, "user-ghost", Ana.UserId, "Ana"))).IsSuccess);
        Assert.False((await w.Jobs.AddTaskAsync(new CateringAddTaskCommand(CateringTaskSubjects.Job, Guid.NewGuid().ToString(), "x", today, null, Ana.UserId, "Ana"))).IsSuccess);
    }
}
