using System.Text;
using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.Controllers.Catering;
using GeekAPI.Controllers.Catering.Hubs;
using GeekAPI.Services.Catering;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeekBackend.Tests.Catering;

/// <summary>
/// Track P2.2: Geek-Accounting's events arrive signed per Standard Webhooks with the business's own sealed secret, from its own granted
/// workspace. A verified event updates the read copy and reaches open screens; a replay changes nothing; anything else is refused.
/// </summary>
public class CateringAccountingEventsTests
{
    private static readonly Guid Business = Guid.NewGuid();
    private const string Secret = "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw";
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    [Fact]
    public void A_signature_verifies_only_with_the_secret_the_exact_body_and_a_fresh_timestamp()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var ts = now.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var signature = CateringWebhookSignature.Sign(Secret, "evt_1", ts, "{\"a\":1}");
        Assert.True(CateringWebhookSignature.Verify(Secret, "evt_1", ts, signature, "{\"a\":1}", now));
        Assert.True(CateringWebhookSignature.Verify(Secret, "evt_1", ts, "v1,AAAA " + signature, "{\"a\":1}", now));
        Assert.False(CateringWebhookSignature.Verify(Secret, "evt_1", ts, signature, "{\"a\":2}", now));
        Assert.False(CateringWebhookSignature.Verify(Secret, "evt_2", ts, signature, "{\"a\":1}", now));
        Assert.False(CateringWebhookSignature.Verify("whsec_" + Convert.ToBase64String(new byte[24]), "evt_1", ts, signature, "{\"a\":1}", now));
        Assert.False(CateringWebhookSignature.Verify(Secret, "evt_1", ts, signature, "{\"a\":1}", now.AddMinutes(6)));
    }

    [Fact]
    public void A_sealed_secret_opens_only_for_its_own_business_and_key()
    {
        var protector = new CateringSecretProtector(Key);
        var sealedText = protector.Seal(Business, Secret);
        Assert.DoesNotContain(Secret, sealedText, StringComparison.Ordinal);
        Assert.Equal(Secret, protector.Open(Business, sealedText));
        Assert.Null(protector.Open(Guid.NewGuid(), sealedText));
        Assert.Null(new CateringSecretProtector(new byte[32]).Open(Business, sealedText));
        Assert.Null(protector.Open(Business, "v1.garbage"));
    }

    private sealed class Businesses(CateringBusiness business) : ICateringBusinessStore
    {
        public Task<Result<CateringBusiness>> GetAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult(id == business.Id ? Result<CateringBusiness>.Success(business) : Result<CateringBusiness>.Failure("No.", CateringFailureCodes.NotFound));
        public Task<Result<ProvisionedCateringBusiness>> ProvisionAsync(ProvisionCateringBusinessCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<CateringBusiness>> FindByHostAsync(string host, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<CateringBusiness>> UpdateSettingsAsync(Guid id, UpdateCateringBusinessCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<CateringBusiness>> SetAccountingLinkAsync(Guid id, CateringAccountingLink? link, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<CateringBusiness>> SetAccountingSubscriptionAsync(Guid id, string subscriptionId, string sealedSecret, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<CateringBusiness>> SetAccountingTaxAsync(Guid id, string? taxId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<CateringBusiness>>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Guid>> DeleteUnusedAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class Copy : ICateringBooksEventStore
    {
        public readonly HashSet<string> Seen = [];
        public readonly Guid Job = Guid.NewGuid();
        public Guid? ActiveWhenApplied;
        public Func<Guid?>? ActiveNow;

        public Task<Result<CateringBooksEventResult>> ApplyAsync(CateringBooksEvent e, CancellationToken ct = default)
        {
            ActiveWhenApplied = ActiveNow?.Invoke();
            var duplicate = !Seen.Add(e.EventId);
            return Task.FromResult(Result<CateringBooksEventResult>.Success(new(duplicate, duplicate ? [] : [Job])));
        }

        public Task<Result<IReadOnlyList<CateringBooksInvoice>>> JobInvoicesAsync(Guid fulfillmentId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> SeedCustomerAsync(SeedBooksCustomerCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class Silent : IHubContext<CateringHub>
    {
        public IHubClients Clients { get; } = new SilentClients();
        public IGroupManager Groups => throw new NotSupportedException();

        private sealed class SilentClients : IHubClients
        {
            private sealed class Proxy : IClientProxy
            {
                public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default) => Task.CompletedTask;
            }

            public IClientProxy All => new Proxy();
            public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => new Proxy();
            public IClientProxy Client(string connectionId) => new Proxy();
            public IClientProxy Clients(IReadOnlyList<string> connectionIds) => new Proxy();
            public IClientProxy Group(string groupName) => new Proxy();
            public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => new Proxy();
            public IClientProxy Groups(IReadOnlyList<string> groupNames) => new Proxy();
            public IClientProxy User(string userId) => new Proxy();
            public IClientProxy Users(IReadOnlyList<string> userIds) => new Proxy();
        }
    }

    private static (CateringAccountingEventsController Controller, Copy Copy, CateringLiveEvents Live) Build(string body, string id, string secret, DateTimeOffset? signedAt = null)
    {
        var protector = new CateringSecretProtector(Key);
        var link = new CateringAccountingLink("ws_9", "sabor-books", "Sabor Books", DateTime.UtcNow, "admin", null, "sub_1", protector.Seal(Business, Secret));
        var business = new CateringBusiness(Business, "Sabor", "sabor", null, null, "{}", DateTime.UtcNow, Accounting: link);
        var copy = new Copy();
        var live = new CateringLiveEvents(new Silent());
        var active = new CateringBusinessContext();
        copy.ActiveNow = () => active.BusinessId;
        var http = new DefaultHttpContext();
        var ts = (signedAt ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        http.Request.Headers["webhook-id"] = id;
        http.Request.Headers["webhook-timestamp"] = ts;
        http.Request.Headers["webhook-signature"] = CateringWebhookSignature.Sign(secret, id, ts, body);
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        var controller = new CateringAccountingEventsController(new Businesses(business), copy, protector, live, active, TimeProvider.System,
            NullLogger<CateringAccountingEventsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
        return (controller, copy, live);
    }

    private static string Event(string id, string source = "geek-accounting/ws_9") => JsonSerializer.Serialize(new
    {
        specversion = "1.0", id, source, type = "invoice.paid", sequence = 42, time = "2026-12-12T13:00:00Z",
        data = new { invoiceId = "inv_1", status = "paid", total = 388.80m, balanceDue = 0m },
    });

    [Fact]
    public async Task A_verified_event_updates_the_copy_as_its_business_and_reaches_open_screens()
    {
        var (controller, copy, live) = Build(Event("evt_1"), "evt_1", Secret);
        Assert.IsType<NoContentResult>(await controller.Receive(Business, default));
        Assert.Contains("evt_1", copy.Seen);
        Assert.Equal(Business, copy.ActiveWhenApplied);
        var pushed = Assert.Single(live.Since(Business, [CateringLiveEvents.Today], 0)!);
        Assert.Equal("BooksChanged", pushed.Name);
        Assert.Equal(copy.Job, pushed.JobId);
    }

    [Fact]
    public async Task A_replayed_event_changes_nothing_and_pushes_nothing()
    {
        var (controller, copy, live) = Build(Event("evt_1"), "evt_1", Secret);
        copy.Seen.Add("evt_1");
        Assert.IsType<NoContentResult>(await controller.Receive(Business, default));
        Assert.Empty(live.Since(Business, [CateringLiveEvents.Today], 0) ?? []);
    }

    [Fact]
    public async Task An_event_signed_with_another_secret_or_from_another_workspace_or_stale_is_refused()
    {
        Assert.IsType<UnauthorizedResult>(await Build(Event("evt_1"), "evt_1", "whsec_" + Convert.ToBase64String(new byte[24])).Controller.Receive(Business, default));
        Assert.IsType<UnauthorizedResult>(await Build(Event("evt_1", "geek-accounting/ws_other"), "evt_1", Secret).Controller.Receive(Business, default));
        Assert.IsType<UnauthorizedResult>(await Build(Event("evt_1"), "evt_2", Secret).Controller.Receive(Business, default));
        Assert.IsType<UnauthorizedResult>(await Build(Event("evt_1"), "evt_1", Secret, DateTimeOffset.UtcNow.AddMinutes(-10)).Controller.Receive(Business, default));
        Assert.IsType<UnauthorizedResult>(await Build(Event("evt_1"), "evt_1", Secret).Controller.Receive(Guid.NewGuid(), default));
    }
}
