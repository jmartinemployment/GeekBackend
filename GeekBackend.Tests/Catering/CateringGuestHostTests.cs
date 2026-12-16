using GeekAPI.Auth;
using GeekAPI.Controllers.Catering;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace GeekBackend.Tests.Catering;

/// <summary>P1.3: a guest page's business comes strictly from its host; nothing is guessed, and a guest chooses among several locations.</summary>
public class CateringGuestHostTests
{
    private static readonly CateringBusiness A = new(Guid.NewGuid(), "Bayside Catering", "bayside", null, "orders@bayside.example", """{"displayName":"Bayside","accent":"#C83803","footerText":"Since 1998"}""", DateTime.UtcNow);
    private static readonly CateringBusiness B = new(Guid.NewGuid(), "Hilltop Kitchen", "hilltop", null, null, "{}", DateTime.UtcNow);

    private sealed class Hosts : ICateringBusinessStore
    {
        public Task<Result<CateringBusiness>> FindByHostAsync(string host, CancellationToken ct = default) =>
            FindByVerifiedAliasAsync(host, ct);

        public Task<Result<CateringBusiness>> FindByVerifiedAliasAsync(string host, CancellationToken ct = default) =>
            Task.FromResult(new[] { A, B }.FirstOrDefault(b => CateringBusinessRules.PlatformHost(b.Slug) == host) is { } b
                ? Result<CateringBusiness>.Success(b)
                : Result<CateringBusiness>.Failure("No business.", CateringFailureCodes.NotFound));

        public Task<Result<ProvisionedCateringBusiness>> ProvisionAsync(ProvisionCateringBusinessCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<CateringBusiness>> GetAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<CateringBusiness>>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Guid>> DeleteUnusedAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<CateringBusiness>> UpdateSettingsAsync(Guid id, UpdateCateringBusinessCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<CateringBusiness>> SetAccountingLinkAsync(Guid id, CateringAccountingLink? link, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<CateringBusiness>> SetAccountingSubscriptionAsync(Guid id, string subscriptionId, string sealedSecret, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<CateringBusiness>> SetAccountingTaxAsync(Guid id, string? taxId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>A menu store scoped the way GeekRepository scopes it: only the active business's locations and items exist.</summary>
    private sealed class Menus(CateringBusinessContext active, Dictionary<Guid, CateringLocation[]> locations) : ICateringMenuStore
    {
        public Task<Result<IReadOnlyList<CateringLocation>>> ListLocationsAsync(CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<CateringLocation>>.Success(active.BusinessId is { } b && locations.TryGetValue(b, out var l) ? l : []));

        public Task<Result<IReadOnlyList<CateringItem>>> ListItemsAsync(Guid locationId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<CateringItem>>.Success(
                [new CateringItem(Guid.NewGuid(), locationId, $"Dish at {locationId}", "fixed", null, 60, null, null, 1000, 1)]));

        public Task<Result<IReadOnlyList<CateringDeliveryZone>>> ListZonesAsync(Guid locationId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<CateringDeliveryZone>>.Success([]));

        public Task<Result<CateringItem>> GetItemAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<CateringItem>> CreateItemAsync(CreateCateringItemCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CateringWrite> UpdateItemAsync(Guid id, uint version, UpdateCateringItemCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CateringLocationWrite> UpdateLocationAsync(Guid id, uint version, UpdateCateringLocationCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<CateringDeliveryZone>> CreateZoneAsync(CreateCateringDeliveryZoneCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<CateringDeliveryZone>> DeleteZoneAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CateringLocationWrite> UpdateLocationClocksAsync(Guid id, uint version, UpdateCateringLocationClocksCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CateringLocationWrite> UpdateDepositRulesAsync(Guid id, uint version, UpdateCateringDepositRulesCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<CateringSpecialMenu>>> ListSpecialMenusAsync(Guid locationId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<CateringSpecialMenu>>.Success([]));
        public Task<Result<CateringSpecialMenu>> SaveSpecialMenuAsync(SaveCateringSpecialMenuCommand command, uint? version, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<CateringSpecialMenu>> DeleteSpecialMenuAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CateringLocationWrite> UpdateOrderingAsync(Guid id, uint version, UpdateCateringOrderingCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<CateringDeliveryZone>> UpdateZoneAsync(Guid id, UpdateCateringDeliveryZoneCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static readonly CateringLocation OnlyOfA = new(Guid.NewGuid(), "Bayside kitchen", null, null, 1);
    private static readonly CateringLocation NorthOfB = new(Guid.NewGuid(), "North", null, null, 1);
    private static readonly CateringLocation SouthOfB = new(Guid.NewGuid(), "South", null, null, 1);

    /// <summary>A business that has not connected Geek-Accounting: its storefront says ordering is not open (P2.3).</summary>
    private static GeekAPI.Services.Catering.CateringCustomers Closed(CateringBusinessContext active) =>
        new(new NoBooks(), null!, active, null!, null!, null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<GeekAPI.Services.Catering.CateringCustomers>.Instance);

    private sealed class NoBooks : GeekApplication.Interfaces.Catering.IAccountGoBooks
    {
        public bool IsConfigured => false;
        public Task<GeekApplication.Results.Result<IReadOnlyList<AccountGoTax>>> ListTaxesAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GeekApplication.Results.Result<SeedBooksCustomerCommand>> SaveCustomerAsync(SaveCateringCustomerCommand customer, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GeekApplication.Results.Result<SeedBooksCustomerCommand>> SaveContactAsync(string customerId, SaveCateringContactCommand contact, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GeekApplication.Results.Result<AccountGoInvoiceRef>> CreateDraftInvoiceAsync(AccountGoInvoiceDraft invoice, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GeekApplication.Results.Result<SeedBooksCustomerCommand>> LinkContactAsync(string customerId, LinkCateringContactCommand link, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GeekApplication.Results.Result<SeedBooksCustomerCommand>> RemoveContactAsync(string customerId, string contactId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GeekApplication.Results.Result<string>> SaveReceiptAsync(AccountGoReceiptDraft receipt, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GeekApplication.Results.Result<AccountGoAllocation>> ApplyReceiptAsync(string customerId, string receiptId, string invoiceId, DateOnly date, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static (CateringPublicController Controller, CateringBusinessContext Active) At(string? host)
    {
        var active = new CateringBusinessContext();
        var menus = new Menus(active, new() { [A.Id] = [OnlyOfA], [B.Id] = [NorthOfB, SouthOfB] });
        var http = new DefaultHttpContext();
        if (host is not null) http.Request.Headers[CateringPublicController.HostHeader] = host;
        var controller = new CateringPublicController(new Hosts(), menus, null!, null!, active, Closed(active), null!) { ControllerContext = new ControllerContext { HttpContext = http } };
        return (controller, active);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("unknown.geek-cater.geekatyourspot.com")]
    [InlineData("geek-cater.geekatyourspot.com")]
    [InlineData("bad host!")]
    public async Task An_unknown_or_missing_host_is_404_and_no_business_becomes_active(string? host)
    {
        var (controller, active) = At(host);
        Assert.IsType<NotFoundObjectResult>(await controller.Menu(null, null, CancellationToken.None));
        Assert.IsType<NotFoundObjectResult>(await controller.Open("any-token", CancellationToken.None));
        Assert.Null(active.BusinessId);
    }

    [Fact]
    public async Task Each_host_serves_its_own_business_and_a_port_or_case_does_not_matter()
    {
        var (atA, activeA) = At("BAYSIDE.geek-cater.geekatyourspot.com:443");
        var menu = Assert.IsType<OkObjectResult>(await atA.Menu(null, null, CancellationToken.None));
        Assert.Equal(A.Id, activeA.BusinessId);
        Assert.Equal(OnlyOfA.Id, Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<CateringItem>>(menu.Value)).LocationId);

        var (atB, activeB) = At("hilltop.geek-cater.geekatyourspot.com");
        await atB.Menu(NorthOfB.Id, null, CancellationToken.None);
        Assert.Equal(B.Id, activeB.BusinessId);
    }

    [Fact]
    public async Task With_several_locations_the_guest_chooses_and_another_businesss_location_is_refused()
    {
        var (atB, _) = At("hilltop.geek-cater.geekatyourspot.com");
        Assert.IsType<BadRequestObjectResult>(await atB.Menu(null, null, CancellationToken.None));
        Assert.IsType<BadRequestObjectResult>(await atB.Menu(OnlyOfA.Id, null, CancellationToken.None));
        Assert.IsType<OkObjectResult>(await atB.Menu(SouthOfB.Id, null, CancellationToken.None));

        var business = Assert.IsType<CateringGuestBusiness>(Assert.IsType<OkObjectResult>(await atB.Business(CancellationToken.None)).Value);
        Assert.Equal(["North", "South"], business.Locations.Select(l => l.Name));
        // Not connected to Geek-Accounting: the storefront says online ordering is not open; /quote still is (P2.3).
        Assert.False(business.OrderingOpen);
    }

    [Fact]
    public async Task Without_Geek_Accounting_an_order_is_refused_with_the_guest_message_and_never_names_it()
    {
        var (atB, _) = At("hilltop.geek-cater.geekatyourspot.com");
        var order = new CateringGuestOrderCommand(SouthOfB.Id, false, null, null, DateTime.UtcNow.AddDays(2), 10, [], "Ana", "ana@example.com", null, null);
        var checkout = new CateringGuestCheckoutCommand(order, null, null, null, false, null, CateringPaymentChoices.Card);
        var refused = Assert.IsType<ObjectResult>(await atB.Checkout(checkout, CancellationToken.None));
        Assert.Equal(StatusCodes.Status412PreconditionFailed, refused.StatusCode);
        Assert.Equal("Online ordering isn't open yet. Call us or request a quote.", refused.Value);
        Assert.DoesNotContain("Geek-Accounting", (string)refused.Value!, StringComparison.Ordinal);
    }

    [Fact]
    public void TenantBrand_reads_the_stored_brand_and_falls_back_to_the_business_name()
    {
        var a = CateringPublicController.BrandOf(A);
        Assert.Equal(new TenantBrand("Bayside", null, "#C83803", "orders@bayside.example", "Since 1998"), a);
        Assert.Equal("Hilltop Kitchen", CateringPublicController.BrandOf(B).DisplayName);
        Assert.Equal("Broken", CateringPublicController.BrandOf(B with { Name = "Broken", Brand = "{not json" }).DisplayName);
    }

    [Theory]
    [InlineData("Bayside.Geek-Cater.GeekAtYourSpot.com.", "bayside.geek-cater.geekatyourspot.com")]
    [InlineData("demo.geek-cater.geekatyourspot.com:3000", "demo.geek-cater.geekatyourspot.com")]
    [InlineData("", null)]
    [InlineData("a/b", null)]
    public void A_host_is_made_canonical_before_it_is_looked_up(string raw, string? canonical) =>
        Assert.Equal(canonical, CateringBusinessRules.CanonicalHost(raw));
}
