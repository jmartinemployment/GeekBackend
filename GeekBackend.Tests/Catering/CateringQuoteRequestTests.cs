using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekBackend.Tests.Catering;

/// <summary>
/// Sprint 1.5: a short quote request keeps the guest's answers on the lead, leaves its draft empty, and is a quote, never a job.
/// Send and Confirm refuse a draft that is still missing anything, with a plain list.
/// </summary>
public class CateringQuoteRequestTests
{
    private static (CateringJobRepository Store, Guid LocationId) Seeded()
    {
        var db = new CateringDbContext(
            new DbContextOptionsBuilder<CateringDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
            CateringTenant.For(Guid.NewGuid()));
        var location = new CateringLocationRow { Id = Guid.NewGuid(), Name = "Miami", TimeZone = "America/New_York" };
        db.Locations.Add(location);
        db.SaveChanges();
        return (new CateringJobRepository(db), location.Id);
    }

    private static CateringQuoteRequestCommand Request(Guid location, string? style = "not_sure") =>
        new(location, "Ana Ruiz", "ana@example.com", null, "Acme", new DateOnly(2027, 3, 4), 60, style, "$3,000", "Retirement lunch.");

    [Fact]
    public async Task A_request_keeps_the_guests_answers_and_its_draft_is_empty_and_it_is_not_a_job()
    {
        var (store, location) = Seeded();
        var saved = await store.RequestQuoteAsync(Request(location));
        Assert.True(saved.IsSuccess, saved.Error);
        var quote = saved.Value!;
        Assert.Equal(new CateringQuoteRequest(new DateOnly(2027, 3, 4), 60, "not_sure", "$3,000", "Retirement lunch."), quote.Request);
        Assert.Equal("Ana Ruiz", quote.ContactName);
        Assert.Equal("Acme", quote.AccountName);
        Assert.Null(quote.Current.GuestCount);
        Assert.Null(quote.Current.ServiceStyle);
        Assert.Null(quote.Current.DeliverByAt);
        Assert.Null(quote.Current.Venue);
        Assert.Empty(quote.Current.Lines);

        var listed = Assert.Single((await store.ListQuotesAsync()).Value!);
        Assert.Equal(new DateOnly(2027, 3, 4), listed.EventDate);
        Assert.Empty((await store.ListJobsAsync(null, null)).Value!);
    }

    [Fact]
    public async Task Sending_or_confirming_an_incomplete_draft_lists_what_is_missing()
    {
        var (store, location) = Seeded();
        var quote = (await store.RequestQuoteAsync(Request(location))).Value!;
        var send = await store.SendProposalLinkAsync(quote.Id);
        Assert.Equal(CateringFailureCodes.InvalidRequest, send.ErrorCode);
        Assert.Equal(
            "Before sending, add: guest count, service style, deliver-by time, kitchen-ready time, driver-pickup time, serve-end time, venue or address and at least one menu line.",
            send.Error);
        var confirm = await store.ConfirmQuoteAsync(quote.Id, quote.Current.Version);
        Assert.StartsWith("Before confirming, add: guest count", confirm.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("buffet")]
    public async Task A_style_may_be_left_out_or_named_and_an_unknown_one_is_refused(string? style)
    {
        var (store, location) = Seeded();
        Assert.True((await store.RequestQuoteAsync(Request(location, style))).IsSuccess);
        Assert.Equal(CateringFailureCodes.InvalidRequest, (await store.RequestQuoteAsync(Request(location, "banquet"))).ErrorCode);
    }

    [Fact]
    public async Task A_request_needs_a_name_and_a_way_to_reply()
    {
        var (store, location) = Seeded();
        Assert.Equal("Tell us your name.", (await store.RequestQuoteAsync(Request(location) with { ContactName = " " })).Error);
        Assert.Equal("Leave an email or a phone number so we can reply.",
            (await store.RequestQuoteAsync(Request(location) with { ContactEmail = null, ContactPhone = null })).Error);
    }

    [Fact]
    public void A_pickup_needs_no_venue_and_one_missing_field_reads_alone()
    {
        var at = DateTime.UtcNow;
        Assert.Empty(CateringProposalReadiness.Missing(10, "pickup", at, at, at, at, null, 1));
        var missing = CateringProposalReadiness.Missing(10, "drop_off", at, at, at, at, " ", 1);
        Assert.Equal("Before sending, add: venue or address.", CateringProposalReadiness.Refusal("sending", missing));
    }
}
