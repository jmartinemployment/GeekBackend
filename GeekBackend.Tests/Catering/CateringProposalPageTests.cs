using GeekApplication.Models.Catering;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekBackend.Tests.Catering;

/// <summary>
/// Sprint 6: the proposal page that sells. Link states, the acceptance record (settled 2026-12-13: a typed name and "I accept version N
/// and its terms"), the client's picks as a version of their own, the gratuity floor, several options on one link, change requests,
/// and the deposit that confirms the booking.
/// </summary>
public class CateringProposalPageTests
{
    private static readonly DateTime Now = new(2026, 12, 13, 15, 0, 0, DateTimeKind.Utc);

    // ---- the rules ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_links_state_is_accepted_then_revoked_superseded_expired_locked_open()
    {
        Assert.Equal(CateringProposalLinkStates.Open, CateringProposalPage.State(new(false, false, false, Now.AddDays(1), null), Now));
        Assert.Equal(CateringProposalLinkStates.Locked, CateringProposalPage.State(new(false, false, false, Now.AddDays(1), Now.AddHours(-1)), Now));
        Assert.Equal(CateringProposalLinkStates.Expired, CateringProposalPage.State(new(false, false, false, Now.AddSeconds(-1), Now.AddHours(-1)), Now));
        Assert.Equal(CateringProposalLinkStates.Superseded, CateringProposalPage.State(new(false, true, false, Now.AddSeconds(-1), null), Now));
        Assert.Equal(CateringProposalLinkStates.Revoked, CateringProposalPage.State(new(true, true, false, null, null), Now));
        Assert.Equal(CateringProposalLinkStates.Accepted, CateringProposalPage.State(new(true, true, true, Now.AddDays(-9), null), Now));
        Assert.True(CateringProposalPage.CanAccept(CateringProposalLinkStates.Locked));
        Assert.False(CateringProposalPage.CanChoose(CateringProposalLinkStates.Locked));
        Assert.False(CateringProposalPage.CanAccept(CateringProposalLinkStates.Expired));
        Assert.True(CateringProposalPage.CanAskForChange(CateringProposalLinkStates.Expired));
        Assert.False(CateringProposalPage.CanAskForChange(CateringProposalLinkStates.Revoked));
    }

    [Fact]
    public void Every_refusal_is_a_plain_sentence_that_names_no_system()
    {
        foreach (var state in new[] { CateringProposalLinkStates.Accepted, CateringProposalLinkStates.Revoked, CateringProposalLinkStates.Superseded,
                     CateringProposalLinkStates.Expired, CateringProposalLinkStates.Closed })
        {
            var text = CateringProposalPage.Refusal(state)!;
            Assert.EndsWith(".", text, StringComparison.Ordinal);
            foreach (var system in new[] { "Geek", "API", "token", "booking", "status", "409", "draft" })
                Assert.DoesNotContain(system, text, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Null(CateringProposalPage.Refusal(CateringProposalLinkStates.Open));
        Assert.Null(CateringProposalPage.Refusal(CateringProposalLinkStates.Locked));
    }

    [Fact]
    public void Acceptance_needs_a_typed_name_and_the_box_ticked_for_this_version()
    {
        Assert.Equal("I accept version 3 and its terms", CateringProposalPage.Statement(3));
        Assert.Null(CateringProposalPage.CheckAcceptance(" Dana Ruiz ", true, 3, 3));
        Assert.Equal("Type your full name to accept.", CateringProposalPage.CheckAcceptance("D", true, 3, 3));
        Assert.Equal("Tick \"I accept version 3 and its terms\" to accept.", CateringProposalPage.CheckAcceptance("Dana Ruiz", false, 3, 3));
        Assert.Equal("This proposal changed while you were reading it.", CateringProposalPage.CheckAcceptance("Dana Ruiz", true, 2, 3));
    }

    [Fact]
    public void A_gratuity_is_never_below_the_house_rate()
    {
        var house = new CateringCharges(Gratuity: new CateringGratuity("Staff gratuity", 180_000));
        Assert.Null(CateringProposalPage.Gratuity(house, null, out var same, out var unchanged));
        Assert.False(unchanged);
        Assert.Same(house, same);
        Assert.Equal("The gratuity can't be below 18%.", CateringProposalPage.Gratuity(house, 150_000, out _, out _));
        Assert.Null(CateringProposalPage.Gratuity(house, 200_000, out var raised, out var changed));
        Assert.True(changed);
        Assert.Equal(new CateringGratuity("Staff gratuity", 200_000), raised.Gratuity);
        Assert.Null(CateringProposalPage.Gratuity(CateringCharges.None, 100_000, out var added, out _));
        Assert.Equal("Gratuity", added.Gratuity!.Label);
        Assert.Equal("The gratuity can be at most 50%.", CateringProposalPage.Gratuity(house, 600_000, out _, out _));
    }

    [Fact]
    public void A_change_request_needs_a_name_an_email_and_what_to_change()
    {
        Assert.Null(CateringProposalPage.CheckChangeRequest("Dana", "dana@example.com", "Can we add a vegan tray?"));
        Assert.Equal("Enter your name.", CateringProposalPage.CheckChangeRequest(" ", "dana@example.com", "x"));
        Assert.Equal("Enter the email we can answer.", CateringProposalPage.CheckChangeRequest("Dana", "dana", "x"));
        Assert.Equal("Tell us what you would like to change.", CateringProposalPage.CheckChangeRequest("Dana", "dana@example.com", " "));
        Assert.Equal("Keep the request to 2,000 characters.", CateringProposalPage.CheckChangeRequest("Dana", "dana@example.com", new string('a', 2001)));
    }

    private static readonly CateringChoiceOption Rice = new(Guid.NewGuid(), "Arroz chaufa");
    private static readonly CateringChoiceOption Yuca = new(Guid.NewGuid(), "Yuca frita", 150);
    private static readonly CateringChoiceOption Salad = new(Guid.NewGuid(), "Ensalada");
    private static readonly CateringChoiceGroup Sides = new(Guid.NewGuid(), "Sides", 2, 2, [Rice, Yuca, Salad]);

    private static CateringLine Box(params CateringChoiceOption[] picks) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "Box lunch", "fixed", null, 10, 1500, Choices: [new CateringLineChoice(Sides.Id, "Sides", 2, 2, picks)]);

    [Fact]
    public void Picking_two_of_three_sides_reprices_from_the_frozen_price()
    {
        var box = Box();
        var chicha = new CateringLine(Guid.NewGuid(), Guid.NewGuid(), "Chicha morada", "fixed", null, 2, 2200, Status: CateringLineStatuses.Optional);
        var picks = new CateringProposalPicks([chicha.Id], [new CateringLineChoicePicks(box.Id, [new CateringLinePick(Sides.Id, [Rice.Id, Yuca.Id])])]);
        Assert.Null(CateringClientPicks.Apply([box, chicha], picks, [new CateringLineGroups(box.Id, [Sides])], choicesOpen: true, out var lines, out var changed));
        Assert.True(changed);
        Assert.Equal(1650, lines[0].UnitPriceCents);
        Assert.Equal(["Arroz chaufa", "Yuca frita"], lines[0].Choices![0].Picks.Select(p => p.Name));
        Assert.Equal(CateringLineStatuses.Included, lines[1].Status);
    }

    [Fact]
    public void A_package_still_to_choose_cannot_be_accepted_and_closed_choices_cannot_change()
    {
        var box = Box();
        var groups = new[] { new CateringLineGroups(box.Id, [Sides]) };
        Assert.Equal("Box lunch: choose 2 for Sides.", CateringClientPicks.Apply([box], null, groups, true, out _, out _));
        Assert.Equal("Box lunch still needs its choices, and choices are closed. Ask for a change.", CateringClientPicks.Apply([box], null, groups, false, out _, out _));
        var one = new CateringProposalPicks(null, [new CateringLineChoicePicks(box.Id, [new CateringLinePick(Sides.Id, [Rice.Id])])]);
        Assert.Equal("Box lunch: choose 2 for Sides.", CateringClientPicks.Apply([box], one, groups, true, out _, out _));

        var chosen = Box(Rice, Salad);
        var change = new CateringProposalPicks(null, [new CateringLineChoicePicks(chosen.Id, [new CateringLinePick(Sides.Id, [Rice.Id, Yuca.Id])])]);
        Assert.Equal("Choices are closed. Ask for a change if you need something different.",
            CateringClientPicks.Apply([chosen], change, [new CateringLineGroups(chosen.Id, [Sides])], false, out _, out _));
        // The same picks again change nothing, so closed choices still accept as offered.
        var same = new CateringProposalPicks(null, [new CateringLineChoicePicks(chosen.Id, [new CateringLinePick(Sides.Id, [Salad.Id, Rice.Id])])]);
        Assert.Null(CateringClientPicks.Apply([chosen], same, [new CateringLineGroups(chosen.Id, [Sides])], false, out _, out var changed));
        Assert.False(changed);
    }

    // ---- the repository, in memory --------------------------------------------------------------------------------------------------

    private sealed record World(CateringDbContext Db, CateringJobRepository Jobs, Guid Location, Guid Zone, Guid Box, Guid Chicha);

    private static World Seeded()
    {
        var business = Guid.NewGuid();
        var tenant = CateringTenant.For(business);
        var db = new CateringDbContext(new DbContextOptionsBuilder<CateringDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, tenant);
        db.Businesses.Add(new CateringBusinessRow { Id = business, Name = "Sabor", Slug = "sabor", ProposalTerms = "Deposit 25%." });
        var location = new CateringLocationRow
        {
            Id = Guid.NewGuid(), Name = "Miami", TimeZone = "America/New_York", TaxRatePpm = 70000,
            DepositRules = CateringDepositRule.ToJson([new CateringDepositRule(null, null, 250_000, 3)]),
        };
        var zone = new CateringDeliveryZoneRow { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Brickell", FeeCents = 2500 };
        var box = new CateringItemRow
        {
            Id = Guid.NewGuid(), LocationId = location.Id, Name = "Box lunch", PricingMode = "fixed", UnitPriceCents = 1500, LeadTimeMinutes = 0,
            ChoiceGroups = CateringChoices.ToJson<CateringChoiceGroup>([Sides]),
        };
        var chicha = new CateringItemRow { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Chicha morada", PricingMode = "fixed", UnitPriceCents = 2200, LeadTimeMinutes = 0 };
        db.Locations.Add(location);
        db.DeliveryZones.Add(zone);
        db.Items.AddRange(box, chicha);
        db.SaveChanges();
        return new(db, new CateringJobRepository(db), location.Id, zone.Id, box.Id, chicha.Id);
    }

    private static CateringEventCommand Quote(World w, int boxes = 10)
    {
        var at = new DateTime(2027, 3, 4, 17, 0, 0, DateTimeKind.Utc);
        return new(w.Location, null, "Dana Ruiz", "dana@example.com", null, null, null, "drop_off", 40, "1200 Brickell Ave", null,
            at.AddMinutes(-45), at.AddMinutes(-30), at, at.AddMinutes(90),
            [new(w.Box, boxes), new(w.Chicha, 2, Status: CateringLineStatuses.Optional)], w.Zone);
    }

    /// <summary>A quote the client can accept: sending makes the customer in Geek-Accounting, which these tests stand in for.</summary>
    private static async Task<CateringQuote> SendableAsync(World w, int boxes = 10)
    {
        var quote = (await w.Jobs.CreateQuoteAsync(Quote(w, boxes))).Value!;
        var booking = await w.Db.Bookings.FirstAsync(x => x.Id == quote.BookingId);
        booking.AccountGoCustomerId = "cust_dana";
        await w.Db.SaveChangesAsync();
        return quote;
    }

    private static CateringProposalAcceptCommand Accept(string token, CateringProposalPageView page, int option = 0, CateringProposalPicks? picks = null,
        int? gratuity = null) =>
        new(token, page.BookingVersion, page.Options[option].Proposal.ProposalVersionId, "Dana Ruiz", true, page.Options[option].Proposal.VersionNumber,
            picks, gratuity, "203.0.113.9", "test");

    private static CateringProposalPicks TwoSides(CateringProposalPageView page, int option = 0)
    {
        var box = page.Options[option].Proposal.Lines.First(l => l.Name == "Box lunch");
        return new(null, [new CateringLineChoicePicks(box.Id, [new CateringLinePick(Sides.Id, [Rice.Id, Yuca.Id])])]);
    }

    [Fact]
    public async Task The_first_open_is_recorded_once_and_the_quote_shows_viewed()
    {
        var w = Seeded();
        var quote = await SendableAsync(w);
        var link = (await w.Jobs.SendProposalLinkAsync(quote.Id)).Value!;
        var first = (await w.Jobs.OpenProposalAsync(link.Token)).Value!;
        var again = (await w.Jobs.OpenProposalAsync(link.Token)).Value!;
        Assert.True(first.FirstView);
        Assert.False(again.FirstView);
        Assert.Equal(CateringProposalLinkStates.Open, first.State);
        Assert.Equal(quote.Id, first.LeadId);
        var facts = (await w.Jobs.GetQuoteAsync(quote.Id)).Value!.Proposal!;
        Assert.NotNull(facts.Link!.ViewedAt);
        Assert.Contains(facts.Activity, a => a.Kind == "viewed");
        Assert.Contains(facts.Activity, a => a.Kind == "sent");
        // A preview is never recorded.
        var preview = (await w.Jobs.PreviewProposalAsync(quote.Id, null)).Value!;
        Assert.True(preview.Preview);
        Assert.False(preview.FirstView);
    }

    [Fact]
    public async Task The_page_shows_the_deposit_due_on_acceptance_and_the_choices_the_client_can_make()
    {
        var w = Seeded();
        var quote = await SendableAsync(w);
        var link = (await w.Jobs.SendProposalLinkAsync(quote.Id)).Value!;
        var option = (await w.Jobs.OpenProposalAsync(link.Token)).Value!.Options[0];
        Assert.Equal("A", option.Label);
        Assert.Equal((int)Math.Round(option.Proposal.Money!.TotalCents * 0.25m, MidpointRounding.AwayFromZero), option.Schedule.DepositCents);
        Assert.Equal(option.Proposal.Money.TotalCents - option.Schedule.DepositCents, option.Schedule.BalanceCents);
        var box = option.Proposal.Lines.First(l => l.Name == "Box lunch");
        Assert.Equal(Sides.Id, Assert.Single(option.Groups).Groups[0].Id);
        Assert.Equal(box.Id, option.Groups[0].LineId);
    }

    [Fact]
    public async Task A_client_picks_two_of_three_sides_and_accepts_and_the_accepted_version_is_theirs()
    {
        var w = Seeded();
        var quote = await SendableAsync(w);
        var link = (await w.Jobs.SendProposalLinkAsync(quote.Id)).Value!;
        var page = (await w.Jobs.OpenProposalAsync(link.Token)).Value!;

        var refused = await w.Jobs.AcceptProposalAsync(Accept(link.Token, page));
        Assert.Equal("Box lunch: choose 2 for Sides.", refused.Error);

        var accepted = await w.Jobs.AcceptProposalAsync(Accept(link.Token, page, picks: TwoSides(page), gratuity: 200_000));
        Assert.True(accepted.IsSuccess, accepted.Error);
        var record = accepted.Accepted!.Acceptance;
        Assert.Equal("Dana Ruiz", record.SignerName);
        Assert.Equal(1, record.VersionNumber);
        Assert.True(record.ChosenByClient);
        Assert.Equal(2, record.AcceptedVersionNumber);
        Assert.Equal("203.0.113.9", record.IpAddress);
        Assert.Equal(CateringAcceptanceMethods.TypedName, record.Method);
        Assert.Equal(CateringJobStatuses.Draft, accepted.Accepted.Job.Status);
        Assert.Equal(1650, accepted.Accepted.Job.Lines.First(l => l.Name == "Box lunch").UnitPriceCents);
        Assert.True(record.DepositCents > 0);

        var versions = await w.Db.ProposalVersions.Where(x => x.BookingId == quote.BookingId).OrderBy(x => x.VersionNumber).ToListAsync();
        Assert.Equal([CateringProposalStatuses.Superseded, CateringProposalStatuses.Accepted], versions.Select(v => v.Status));
        Assert.True(versions[1].ChosenByClient);
        Assert.Equal(versions[0].Id, versions[1].DerivedFromVersionId);
        Assert.Equal(200_000, CateringCharges.Of(versions[1].Charges).Gratuity!.RatePpm);

        var after = (await w.Jobs.OpenProposalAsync(link.Token)).Value!;
        Assert.Equal(CateringProposalLinkStates.Accepted, after.State);
        Assert.Equal("Dana Ruiz", after.Acceptance!.SignerName);
        Assert.Equal(2, after.Options[0].Proposal.VersionNumber);
        Assert.Equal("This proposal has already been accepted.", (await w.Jobs.AcceptProposalAsync(Accept(link.Token, page, picks: TwoSides(page)))).Error);

        // Today: "Proposal accepted · Dana Ruiz [Confirm into a job]" until the deposit is paid or staff confirm.
        var queue = (await w.Jobs.ActionQueueAsync(null, null)).Value!;
        var row = Assert.Single(queue, r => r.Kind == CateringActionKinds.ProposalAccepted);
        Assert.Equal(accepted.Accepted.Job.Id, row.JobId);
        Assert.Equal("Deposit due on acceptance", row.Note);
    }

    [Fact]
    public async Task Accepting_a_superseded_version_is_refused_and_a_stale_page_is_a_conflict()
    {
        var w = Seeded();
        var quote = await SendableAsync(w);
        var link = (await w.Jobs.SendProposalLinkAsync(quote.Id)).Value!;
        var page = (await w.Jobs.OpenProposalAsync(link.Token)).Value!;

        var stale = await w.Jobs.AcceptProposalAsync(Accept(link.Token, page, picks: TwoSides(page)) with { StatedVersionNumber = 9 });
        Assert.Equal(CateringFailureCodes.Conflict, stale.ErrorCode);
        Assert.Equal("This proposal changed while you were reading it.", stale.Error);

        var draft = (await w.Jobs.GetQuoteAsync(quote.Id)).Value!.Current;
        Assert.True((await w.Jobs.ReviseQuoteAsync(quote.Id, draft.Version, Quote(w, 12))).IsSuccess);
        var old = (await w.Jobs.OpenProposalAsync(link.Token)).Value!;
        Assert.Equal(CateringProposalLinkStates.Superseded, old.State);
        var refused = await w.Jobs.AcceptProposalAsync(Accept(link.Token, page, picks: TwoSides(page)));
        Assert.Equal("This link is for an earlier version. Ask for the current proposal.", refused.Error);
        Assert.False(await w.Db.ProposalAcceptances.AnyAsync());
    }

    [Fact]
    public async Task An_expired_link_refuses_acceptance_with_a_plain_message_and_still_takes_a_change_request()
    {
        var w = Seeded();
        var quote = await SendableAsync(w);
        var link = (await w.Jobs.SendProposalLinkAsync(quote.Id)).Value!;
        var page = (await w.Jobs.OpenProposalAsync(link.Token)).Value!;
        var row = await w.Db.ProposalLinks.FirstAsync();
        row.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        await w.Db.SaveChangesAsync();

        Assert.Equal(CateringProposalLinkStates.Expired, (await w.Jobs.OpenProposalAsync(link.Token)).Value!.State);
        var refused = await w.Jobs.AcceptProposalAsync(Accept(link.Token, page, picks: TwoSides(page)));
        Assert.Equal("This proposal has expired. Ask for a new one.", refused.Error);

        var change = await w.Jobs.RequestProposalChangeAsync(new(link.Token, null, "Dana Ruiz", "dana@example.com", "Can we add a vegan tray?"));
        Assert.True(change.IsSuccess, change.Error);
        var queue = (await w.Jobs.ActionQueueAsync(null, null)).Value!;
        var today = Assert.Single(queue, r => r.Kind == CateringActionKinds.ChangeRequested);
        Assert.Equal(quote.Id, today.JobId);
        Assert.Equal("Can we add a vegan tray?", today.Note);
        Assert.Single((await w.Jobs.GetQuoteAsync(quote.Id)).Value!.Proposal!.OpenChanges);

        // A new Send answers it.
        await w.Jobs.SendProposalLinkAsync(quote.Id);
        Assert.DoesNotContain((await w.Jobs.ActionQueueAsync(null, null)).Value!, r => r.Kind == CateringActionKinds.ChangeRequested);
    }

    [Fact]
    public async Task After_option_B_is_accepted_option_A_reads_closed()
    {
        var w = Seeded();
        var quote = await SendableAsync(w);
        var v1 = (await w.Jobs.GetQuoteAsync(quote.Id)).Value!.Current;
        await w.Jobs.ReviseQuoteAsync(quote.Id, v1.Version, Quote(w, 14));
        var v2 = (await w.Jobs.GetQuoteAsync(quote.Id)).Value!.Current;
        var link = await w.Jobs.SendProposalLinkAsync(quote.Id, new CateringSendOfferCommand([v1.Id, v2.Id]));
        Assert.True(link.IsSuccess, link.Error);
        Assert.Equal([1, 2], link.Value!.VersionNumbers);

        var page = (await w.Jobs.OpenProposalAsync(link.Value.Token)).Value!;
        Assert.Equal(["A", "B"], page.Options.Select(o => o.Label));
        Assert.True(page.Options[1].Proposal.Money!.TotalCents > page.Options[0].Proposal.Money!.TotalCents);

        var accepted = await w.Jobs.AcceptProposalAsync(Accept(link.Value.Token, page, option: 1, picks: TwoSides(page, 1)));
        Assert.True(accepted.IsSuccess, accepted.Error);
        var after = (await w.Jobs.OpenProposalAsync(link.Value.Token)).Value!;
        Assert.Equal(CateringProposalLinkStates.Closed, after.Options[0].State);
        Assert.Equal(CateringProposalLinkStates.Accepted, after.Options[1].State);
        Assert.Equal("Another option on this proposal was accepted.", after.Options[0].Proposal.Refusal);
        var refused = await w.Jobs.AcceptProposalAsync(Accept(link.Value.Token, page, option: 0, picks: TwoSides(page)));
        Assert.False(refused.IsSuccess);
    }

    [Fact]
    public async Task Paying_the_deposit_confirms_the_booking_without_staff_and_a_failure_leaves_it_on_Today()
    {
        var w = Seeded();
        var quote = await SendableAsync(w);
        var link = (await w.Jobs.SendProposalLinkAsync(quote.Id)).Value!;
        var page = (await w.Jobs.OpenProposalAsync(link.Token)).Value!;
        var job = (await w.Jobs.AcceptProposalAsync(Accept(link.Token, page, picks: TwoSides(page)))).Accepted!.Job;

        var failed = await w.Jobs.SettleProposalDepositAsync(job.Id, paid: false);
        Assert.False(failed.Value!.Confirmed);
        Assert.Equal("Deposit not paid", Assert.Single((await w.Jobs.ActionQueueAsync(null, null)).Value!, r => r.Kind == CateringActionKinds.ProposalAccepted).Note);

        var paid = await w.Jobs.SettleProposalDepositAsync(job.Id, paid: true);
        Assert.True(paid.Value!.Confirmed);
        Assert.Equal(CateringJobStatuses.Confirmed, paid.Value.Job.Status);
        Assert.DoesNotContain((await w.Jobs.ActionQueueAsync(null, null)).Value!, r => r.Kind == CateringActionKinds.ProposalAccepted);
        var accepted = await w.Db.ProposalVersions.FirstAsync(x => x.Status == CateringProposalStatuses.Confirmed);
        Assert.True(accepted.ChosenByClient);
        // A second capture event confirms nothing more.
        Assert.False((await w.Jobs.SettleProposalDepositAsync(job.Id, paid: true)).Value!.Confirmed);
    }

    [Fact]
    public async Task Confirming_an_accepted_proposal_from_Today_creates_the_job_and_removes_the_row()
    {
        var w = Seeded();
        var quote = await SendableAsync(w);
        var link = (await w.Jobs.SendProposalLinkAsync(quote.Id)).Value!;
        var page = (await w.Jobs.OpenProposalAsync(link.Token)).Value!;
        var job = (await w.Jobs.AcceptProposalAsync(Accept(link.Token, page, picks: TwoSides(page)))).Accepted!.Job;
        var moved = await w.Jobs.MoveJobAsync(job.Id, job.Version, CateringJobStatuses.Confirmed);
        Assert.True(moved.IsSuccess, moved.Error);
        Assert.DoesNotContain((await w.Jobs.ActionQueueAsync(null, null)).Value!, r => r.Kind == CateringActionKinds.ProposalAccepted);
        Assert.Equal(CateringProposalStatuses.Confirmed, (await w.Db.ProposalVersions.FirstAsync(x => x.ChosenByClient)).Status);
    }

    [Fact]
    public async Task Send_sets_the_expiry_and_the_day_choices_close_and_refuses_impossible_dates()
    {
        var w = Seeded();
        var quote = await SendableAsync(w);
        var today = CateringTime.LocalDate(DateTime.UtcNow, CateringTime.Zone("America/New_York"));
        Assert.Equal("The link's last day can't be in the past.",
            (await w.Jobs.SendProposalLinkAsync(quote.Id, new CateringSendOfferCommand(null, today.AddDays(-1)))).Error);
        Assert.Equal("Choices close after today and no later than the link's last day.",
            (await w.Jobs.SendProposalLinkAsync(quote.Id, new CateringSendOfferCommand(null, today.AddDays(5), today.AddDays(6)))).Error);
        var sent = await w.Jobs.SendProposalLinkAsync(quote.Id, new CateringSendOfferCommand(null, today.AddDays(5), today.AddDays(3)));
        Assert.True(sent.IsSuccess, sent.Error);
        var page = (await w.Jobs.OpenProposalAsync(sent.Value!.Token)).Value!;
        Assert.Equal(CateringTime.LocalDay(today.AddDays(5), CateringTime.Zone("America/New_York")).EndUtc, page.ExpiresAt);
        Assert.Equal(CateringTime.LocalDay(today.AddDays(3), CateringTime.Zone("America/New_York")).StartUtc, page.ChoicesLockAt);
        Assert.Equal("Offer at most three versions together.",
            (await w.Jobs.SendProposalLinkAsync(quote.Id, new CateringSendOfferCommand([Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()]))).Error);
    }

    [Fact]
    public async Task The_total_updates_as_the_client_picks_and_says_what_is_still_to_choose()
    {
        var w = Seeded();
        var quote = await SendableAsync(w);
        var link = (await w.Jobs.SendProposalLinkAsync(quote.Id)).Value!;
        var page = (await w.Jobs.OpenProposalAsync(link.Token)).Value!;
        var option = page.Options[0];
        var chicha = option.Proposal.Lines.First(l => l.Name == "Chicha morada");
        var box = option.Proposal.Lines.First(l => l.Name == "Box lunch");

        var offered = (await w.Jobs.PriceProposalAsync(new(link.Token, option.Proposal.ProposalVersionId, null, null))).Value!;
        Assert.Equal(option.Proposal.Money!.TotalCents, offered.Money.TotalCents);
        Assert.Equal("Box lunch: choose 2 for Sides.", offered.Problem);

        var oneSide = new CateringProposalPicks([chicha.Id], [new CateringLineChoicePicks(box.Id, [new CateringLinePick(Sides.Id, [Yuca.Id])])]);
        var partial = (await w.Jobs.PriceProposalAsync(new(link.Token, option.Proposal.ProposalVersionId, oneSide, null))).Value!;
        Assert.Equal("Box lunch: choose 2 for Sides.", partial.Problem);
        Assert.Equal(offered.Money.SubtotalCents + 2 * 2200 + 10 * 150, partial.Money.SubtotalCents);

        var done = (await w.Jobs.PriceProposalAsync(new(link.Token, option.Proposal.ProposalVersionId, TwoSides(page), null))).Value!;
        Assert.Null(done.Problem);
        Assert.Equal(offered.Money.SubtotalCents + 10 * 150, done.Money.SubtotalCents);
        Assert.Equal((int)Math.Round(done.Money.TotalCents * 0.25m, MidpointRounding.AwayFromZero), done.Schedule.DepositCents);
    }
}
