using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GeekAPI.HttpClients;
using GeekApplication.Models.Catering;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeekBackend.Tests.Catering;

/// <summary>Catering's customers and invoices in Geek-Accounting (AccountGo). No network, no database.</summary>
public class CateringBooksTests
{
    private static readonly DateOnly Today = new(2026, 12, 6);

    private static CateringJob Job(params CateringLine[] lines) => new(
        Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e"),
        Guid.NewGuid(),
        Guid.NewGuid(),
        null,
        "Acme",
        null,
        null,
        "phone",
        "drop_off",
        40,
        "1 Main St",
        null,
        new DateTime(2026, 12, 8, 16, 0, 0, DateTimeKind.Utc),
        new DateTime(2026, 12, 8, 16, 30, 0, DateTimeKind.Utc),
        new DateTime(2026, 12, 8, 17, 0, 0, DateTimeKind.Utc),
        new DateTime(2026, 12, 8, 19, 0, 0, DateTimeKind.Utc),
        "confirmed",
        3,
        7,
        lines,
        null,
        "Downtown",
        1_500);

    private static CateringLine Line(string name, int quantity, int cents) =>
        new(Guid.NewGuid(), Guid.NewGuid(), name, "fixed", null, quantity, cents);

    private static CateringJobMoney Money(bool exempt, int taxCents, int deliveryCents = 1_500) =>
        new(0, 0, 0, exempt, exempt ? "Tax-exempt certificate on the account." : null, [], taxCents, deliveryCents);

    [Fact]
    public void An_exempt_account_gets_no_tax_on_any_line()
    {
        var built = CateringBooksInvoices.Build(Job(Line("Box lunch", 40, 1_800)), Money(exempt: true, taxCents: 0), "cus_acme", "tax_state", Today);

        Assert.True(built.IsSuccess, built.Error);
        Assert.All(built.Value!.Lines, line => Assert.Null(line.TaxId));
        Assert.Equal("cus_acme", built.Value.CustomerId);
        Assert.Equal(Today, built.Value.InvoiceDate);
        Assert.Contains("revision 3", built.Value.ReferenceNo, StringComparison.Ordinal);
    }

    [Fact]
    public void A_taxed_job_puts_the_tax_on_food_lines_and_none_on_delivery()
    {
        var built = CateringBooksInvoices.Build(
            Job(Line("Box lunch", 40, 1_800), Line("Cake", 1, 6_500)), Money(exempt: false, taxCents: 6_970), "cus_acme", "tax_state", Today);

        Assert.True(built.IsSuccess, built.Error);
        var lines = built.Value!.Lines;
        Assert.Equal(3, lines.Count);
        Assert.Equal(new AccountGoInvoiceLineDraft("Box lunch", 40, 18.00m, "tax_state"), lines[0]);
        Assert.Equal(new AccountGoInvoiceLineDraft("Cake", 1, 65.00m, "tax_state"), lines[1]);
        Assert.Equal(new AccountGoInvoiceLineDraft("Delivery, Downtown", 1, 15.00m, null), lines[2]);
    }

    [Fact]
    public void A_taxed_job_with_no_accounting_tax_is_not_sent()
    {
        var built = CateringBooksInvoices.Build(Job(Line("Box lunch", 40, 1_800)), Money(exempt: false, taxCents: 6_390), "cus_acme", null, Today);

        Assert.False(built.IsSuccess);
        Assert.Equal(CateringFailureCodes.InvalidRequest, built.ErrorCode);
        Assert.Contains("Settings › Geek-Accounting", built.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_location_with_no_tax_sends_no_tax_and_no_delivery_line_when_there_is_no_fee()
    {
        var built = CateringBooksInvoices.Build(Job(Line("Box lunch", 10, 1_800)), Money(exempt: false, taxCents: 0, deliveryCents: 0), "cus_acme", null, Today);

        Assert.True(built.IsSuccess, built.Error);
        var line = Assert.Single(built.Value!.Lines);
        Assert.Null(line.TaxId);
    }

    [Fact]
    public void A_job_with_no_lines_or_no_customer_is_refused()
    {
        Assert.False(CateringBooksInvoices.Build(Job(), Money(true, 0), "cus_acme", null, Today).IsSuccess);
        Assert.False(CateringBooksInvoices.Build(Job(Line("Box lunch", 1, 100)), Money(true, 0), " ", null, Today).IsSuccess);
    }

    [Fact]
    public void Settings_connect_only_with_the_url_and_the_geek_cater_secret_and_https()
    {
        Assert.False(AccountGoSettings.From(_ => null).IsConfigured);
        Assert.False(AccountGoSettings.From(name => name == "GEEK_ACCOUNTING_URL" ? "https://books.example" : null).IsConfigured);
        Assert.Throws<InvalidOperationException>(() => AccountGoSettings.From(name => name switch
        {
            "GEEK_ACCOUNTING_URL" => "http://books.example",
            "CLIENT_SECRET_GEEKCATER" => "0123456789abcdef",
            _ => null,
        }));
        var local = AccountGoSettings.From(name => name switch
        {
            "GEEK_ACCOUNTING_URL" => "http://localhost:8001",
            "CLIENT_SECRET_GEEKCATER" => "0123456789abcdef",
            _ => null,
        });
        Assert.True(local.IsConfigured);
        Assert.Equal("geek-cater", local.ClientId);
        Assert.Equal(new Uri("https://auth.geekatyourspot.com/connect/token"), local.TokenUrl);
    }

    [Fact]
    public async Task Each_call_carries_the_machine_token_the_businesss_granted_workspace_and_the_business()
    {
        var handler = new FakeAccountGo();
        var business = Guid.NewGuid();
        var books = Books(handler, business, Linked("ph-financials"));

        var customer = await books.CreateCustomerAsync(new AccountGoCustomerDraft("Acme", "ap@acme.test"));
        var invoice = await books.CreateDraftInvoiceAsync(new AccountGoInvoiceDraft(
            "cus_acme", Today, "Catering job 0f8fad5b revision 3", "notes",
            [new AccountGoInvoiceLineDraft("Box lunch", 40, 18m, null)]));

        Assert.Equal("cus_acme", customer.Value);
        Assert.Equal(new AccountGoInvoiceRef("inv_1", "INV-0001"), invoice.Value);
        Assert.Equal(1, handler.Tokens);
        Assert.Equal("accounting.integration", handler.TokenScope);
        Assert.Equal("geek-cater", handler.TokenClient);
        var sent = handler.Bodies["/api/Sales/SaveSalesInvoice"];
        Assert.Equal("Draft", sent["status"]!.GetValue<string>());
        var line = sent["salesInvoiceLines"]!.AsArray().Single()!.AsObject();
        Assert.True(line.ContainsKey("taxId"));
        Assert.All(handler.Requests.Where(r => r.Path.StartsWith("/api/Sales/", StringComparison.Ordinal)), r =>
        {
            Assert.Equal("Bearer token-1", r.Authorization);
            Assert.Equal("ph-financials", r.Org);
            Assert.Equal(business.ToString("D"), r.Business);
        });
        Assert.DoesNotContain(handler.Requests, r => r.Path.Contains("integrations/catering", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_refused_token_is_fetched_again_once()
    {
        var handler = new FakeAccountGo { RefuseFirstToken = true };
        var customer = await Books(handler, Guid.NewGuid(), Linked("ph-financials")).CreateCustomerAsync(new AccountGoCustomerDraft("Acme", null));
        Assert.True(customer.IsSuccess, customer.Error);
        Assert.Equal(2, handler.Tokens);
    }

    [Fact]
    public async Task A_business_with_no_workspace_is_refused_and_nothing_is_sent()
    {
        var handler = new FakeAccountGo();
        var customer = await Books(handler, Guid.NewGuid(), link: null).CreateCustomerAsync(new AccountGoCustomerDraft("Acme", null));
        Assert.False(customer.IsSuccess);
        Assert.Equal("Connect this business to Geek-Accounting in Settings first.", customer.Error);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task A_workspace_the_business_was_not_granted_is_named_and_asks_to_connect_again()
    {
        var handler = new FakeAccountGo { Forbid = true };
        var customer = await Books(handler, Guid.NewGuid(), Linked("someone-else")).CreateCustomerAsync(new AccountGoCustomerDraft("Acme", null));
        Assert.False(customer.IsSuccess);
        Assert.Contains("someone-else workspace", customer.Error, StringComparison.Ordinal);
        Assert.Contains("Connect it again", customer.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_account_keeps_its_first_customer_and_a_revision_is_sent_once()
    {
        await using var db = NewDb();
        var location = Guid.NewGuid();
        var acme = new CateringAccountRow { Id = Guid.NewGuid(), LocationId = location, Name = "Acme" };
        var other = new CateringAccountRow { Id = Guid.NewGuid(), LocationId = location, Name = "Other" };
        var job = new CateringFulfillmentRow { Id = Guid.NewGuid(), LocationId = location };
        db.Accounts.AddRange(acme, other);
        db.Fulfillments.Add(job);
        await db.SaveChangesAsync();
        var store = new CateringLedgerRepository(db, TimeProvider.System);

        Assert.Equal("cus_acme", (await store.LinkAccountGoCustomerAsync(acme.Id, new("cus_acme"))).Value!.AccountGoCustomerId);
        Assert.True((await store.LinkAccountGoCustomerAsync(acme.Id, new("cus_acme"))).IsSuccess);
        Assert.Equal(CateringFailureCodes.Conflict, (await store.LinkAccountGoCustomerAsync(acme.Id, new("cus_other"))).ErrorCode);
        Assert.Equal(CateringFailureCodes.Conflict, (await store.LinkAccountGoCustomerAsync(other.Id, new("cus_acme"))).ErrorCode);

        var first = await store.SaveBooksDocumentAsync(new(job.Id, 1, CateringBooksKinds.Invoice, "inv_1", "INV-0001"));
        Assert.True(first.IsSuccess, first.Error);
        var again = await store.SaveBooksDocumentAsync(new(job.Id, 1, CateringBooksKinds.Invoice, "inv_2", "INV-0002"));
        Assert.Equal(CateringFailureCodes.Conflict, again.ErrorCode);
        Assert.Contains("INV-0001", again.Error, StringComparison.Ordinal);
        Assert.True((await store.SaveBooksDocumentAsync(new(job.Id, 2, CateringBooksKinds.Invoice, "inv_3", null))).IsSuccess);
        Assert.Equal([2, 1], (await store.ListBooksDocumentsAsync(job.Id)).Value!.Select(x => x.Revision));
    }

    [Fact]
    public void The_new_table_and_column_match_the_0120_script()
    {
        var sql = Regex.Replace(
            File.ReadAllText(Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository", "Migrations", "Sql", "0120_geek_catering_account_go_links.sql"))),
            @"--[^\n]*",
            string.Empty);
        using var db = new CateringDbContext(new DbContextOptionsBuilder<CateringDbContext>().UseNpgsql("Host=localhost;Database=never-opened").Options, GeekRepository.Infrastructure.Catering.CateringTenant.For(Guid.NewGuid()));

        var accounts = db.Model.FindEntityType(typeof(CateringAccountRow))!;
        Assert.Contains("ADD COLUMN IF NOT EXISTS " + accounts.FindProperty(nameof(CateringAccountRow.AccountGoCustomerId))!.GetColumnName() + " text NULL", sql, StringComparison.Ordinal);

        var documents = db.Model.FindEntityType(typeof(CateringAccountGoDocumentRow))!;
        Assert.Equal("account_go_documents", documents.GetTableName());
        var table = Regex.Match(sql, @"CREATE TABLE IF NOT EXISTS geek_catering\.account_go_documents\s*\((.*?)\)\s*;", RegexOptions.Singleline);
        Assert.True(table.Success);
        var script = Regex.Matches(table.Groups[1].Value, @"^\s*([a-z_]+)\s+", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value).OrderBy(x => x, StringComparer.Ordinal);
        var model = documents.GetProperties().Select(p => p.GetColumnName()).Where(c => c != "business_id").OrderBy(x => x, StringComparer.Ordinal);
        Assert.Equal(script, model);
        Assert.Contains($"kind IN ('{CateringBooksKinds.Invoice}')", sql, StringComparison.Ordinal);
    }

    private static CateringDbContext NewDb() =>
        new(new DbContextOptionsBuilder<CateringDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, GeekRepository.Infrastructure.Catering.CateringTenant.For(Guid.NewGuid()));

    private static CateringAccountingLink Linked(string slug) => new("ws_1", slug, slug, DateTime.UtcNow, "admin-sub");

    private static HttpAccountGoBooks Books(FakeAccountGo handler, Guid businessId, CateringAccountingLink? link)
    {
        var settings = new AccountGoSettings(new Uri("https://books.example/"), new Uri("https://auth.example/connect/token"), "geek-cater", "0123456789abcdef");
        var tokens = new AccountGoMachineToken(new Factory(handler), settings, TimeProvider.System, NullLogger<AccountGoMachineToken>.Instance);
        var active = new GeekAPI.Auth.CateringBusinessContext { BusinessId = businessId };
        var business = new CateringBusiness(businessId, "Sabor", "sabor", null, null, "{}", DateTime.UtcNow, Accounting: link);
        return new HttpAccountGoBooks(new HttpClient(handler), settings, tokens, active, new OneBusiness(business), NullLogger<HttpAccountGoBooks>.Instance);
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class OneBusiness(CateringBusiness business) : GeekApplication.Interfaces.Catering.ICateringBusinessStore
    {
        public Task<GeekApplication.Results.Result<CateringBusiness>> GetAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult(GeekApplication.Results.Result<CateringBusiness>.Success(business));
        public Task<GeekApplication.Results.Result<ProvisionedCateringBusiness>> ProvisionAsync(ProvisionCateringBusinessCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GeekApplication.Results.Result<CateringBusiness>> FindByHostAsync(string host, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GeekApplication.Results.Result<CateringBusiness>> UpdateSettingsAsync(Guid id, UpdateCateringBusinessCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GeekApplication.Results.Result<CateringBusiness>> SetAccountingLinkAsync(Guid id, CateringAccountingLink? link, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GeekApplication.Results.Result<CateringBusiness>> SetAccountingSubscriptionAsync(Guid id, string subscriptionId, string sealedSecret, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GeekApplication.Results.Result<CateringBusiness>> SetAccountingTaxAsync(Guid id, string? taxId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GeekApplication.Results.Result<IReadOnlyList<CateringBusiness>>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GeekApplication.Results.Result<Guid>> DeleteUnusedAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed record Seen(string Path, string? Authorization, string? Org, string? Business);

    private sealed class FakeAccountGo : HttpMessageHandler
    {
        public bool RefuseFirstToken { get; init; }
        public bool Forbid { get; init; }
        public int Tokens { get; private set; }
        public string? TokenScope { get; private set; }
        public string? TokenClient { get; private set; }
        public List<Seen> Requests { get; } = [];
        public Dictionary<string, JsonObject> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.RequestUri.Host == "auth.example" && path == "/connect/token")
            {
                var form = System.Web.HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(cancellationToken));
                Tokens++;
                TokenScope = form["scope"];
                TokenClient = form["client_id"];
                return Json(HttpStatusCode.OK, $$"""{"access_token":"token-{{Tokens}}","expires_in":3600}""");
            }
            var auth = request.Headers.Authorization?.ToString();
            string? Header(string name) => request.Headers.TryGetValues(name, out var values) ? values.Single() : null;
            Requests.Add(new Seen(path, auth, Header(HttpAccountGoBooks.OrgHeader), Header(HttpAccountGoBooks.BusinessHeader)));
            var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken)) as JsonObject;
            if (body is not null) Bodies[path] = body;
            if (RefuseFirstToken && auth == "Bearer token-1") return Json(HttpStatusCode.Unauthorized, "{}");
            if (Forbid) return Json(HttpStatusCode.Forbidden, "This business was not granted that workspace.");
            return path switch
            {
                "/api/Sales/SaveClient" => Json(HttpStatusCode.OK, """{"id":"cus_acme","name":"Acme"}"""),
                "/api/Sales/SaveSalesInvoice" => Json(HttpStatusCode.OK, """{"id":"inv_1","no":"INV-0001","status":"Draft"}"""),
                _ => Json(HttpStatusCode.NotFound, "{}"),
            };
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
