using System.Net;
using System.Security.Claims;
using System.Text;
using GeekAPI.Auth;
using GeekAPI.Controllers.Catering;
using GeekAPI.HttpClients;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeekBackend.Tests.Catering;

/// <summary>
/// Track P2.1: the consent handshake. GeekAPI opens the request as the admin's GeekOAuth subject, reads the outcome from Geek-Accounting
/// itself (never the browser), records the workspace only when it was approved for this business, and revokes the grant on disconnect.
/// </summary>
public class CateringAccountingConnectTests
{
    private static readonly Guid Business = Guid.NewGuid();

    private sealed class Store : ICateringBusinessStore
    {
        public CateringBusiness Current = new(Business, "Sabor", "sabor", null, null, "{}", DateTime.UtcNow);
        public Task<Result<CateringBusiness>> GetAsync(Guid id, CancellationToken ct = default) => Task.FromResult(Result<CateringBusiness>.Success(Current));
        public Task<Result<CateringBusiness>> SetAccountingLinkAsync(Guid id, CateringAccountingLink? link, CancellationToken ct = default)
        {
            Current = Current with { Accounting = link };
            return Task.FromResult(Result<CateringBusiness>.Success(Current));
        }
        public Task<Result<CateringBusiness>> SetAccountingSubscriptionAsync(Guid id, string subscriptionId, string sealedSecret, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<CateringBusiness>> SetAccountingTaxAsync(Guid id, string? taxId, CancellationToken ct = default)
        {
            Current = Current with { Accounting = Current.Accounting! with { DefaultTaxId = taxId } };
            return Task.FromResult(Result<CateringBusiness>.Success(Current));
        }
        public Task<Result<ProvisionedCateringBusiness>> ProvisionAsync(ProvisionCateringBusinessCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<CateringBusiness>> FindByHostAsync(string host, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<CateringBusiness>> UpdateSettingsAsync(Guid id, UpdateCateringBusinessCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<CateringBusiness>>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Guid>> DeleteUnusedAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeAccounting(string status, Guid businessId) : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];
        public string? OpenedBody;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add($"{request.Method} {path}");
            if (path == "/connect/token") return Json("""{"access_token":"t","expires_in":3600}""");
            if (path == "/api/integrations/geek-cater/connect-requests" && request.Method == HttpMethod.Post)
            {
                OpenedBody = await request.Content!.ReadAsStringAsync(ct);
                return Json("""{"requestId":"gcr_1","approveUrl":"https://books.example/integrations/geek-cater/connect?request_id=gcr_1","expiresAt":"2026-12-12T13:10:00Z"}""");
            }
            if (path == "/api/integrations/geek-cater/connect-requests/gcr_1")
                return Json($$$"""{"requestId":"gcr_1","businessId":"{{{businessId}}}","status":"{{{status}}}","workspace":{"companyId":"ws_9","slug":"sabor-books","name":"Sabor Books"}}""");
            if (path == "/api/integrations/geek-cater/grant" && request.Method == HttpMethod.Delete) return new HttpResponseMessage(HttpStatusCode.NoContent);
            if (path == "/api/Tax" && request.Method == HttpMethod.Get)
                return Json("""[{"id":"tax_7","taxCode":"FL","taxName":"Florida 7%","rate":7.0,"isActive":true},{"id":"tax_old","taxName":"Old","rate":6.0,"isActive":false}]""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static (CateringAccountingController Controller, Store Store, FakeAccounting Accounting) Build(string status, Guid? requestBusiness = null)
    {
        var accounting = new FakeAccounting(status, requestBusiness ?? Business);
        var settings = new AccountGoSettings(new Uri("https://books.example/"), new Uri("https://auth.example/connect/token"), "geek-cater", "0123456789abcdef");
        var tokens = new AccountGoMachineToken(new Factory(accounting), settings, TimeProvider.System, NullLogger<AccountGoMachineToken>.Instance);
        var connections = new HttpAccountGoConnections(new HttpClient(accounting), settings, tokens, NullLogger<HttpAccountGoConnections>.Instance);
        var store = new Store();
        var active = new CateringBusinessContext { BusinessId = Business };
        var books = new HttpAccountGoBooks(new HttpClient(accounting), settings, tokens, active, store, NullLogger<HttpAccountGoBooks>.Instance);
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "admin-sub")], "test")) };
        var controller = new CateringAccountingController(store, connections, books, active, TimeProvider.System)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
        return (controller, store, accounting);
    }

    [Fact]
    public async Task Connect_opens_a_request_for_this_business_as_the_signed_in_admin()
    {
        var (controller, _, accounting) = Build("pending");
        var answer = await controller.Connect(new("https://geek-cater.geekatyourspot.com/settings/accounting"), default);
        Assert.IsType<OkObjectResult>(answer);
        Assert.Contains("\"adminSub\":\"admin-sub\"", accounting.OpenedBody, StringComparison.Ordinal);
        Assert.Contains($"\"businessId\":\"{Business:D}\"", accounting.OpenedBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_approved_request_records_the_granted_workspace()
    {
        var (controller, store, _) = Build("approved");
        Assert.IsType<OkObjectResult>(await controller.Complete(new("gcr_1"), default));
        Assert.Equal("sabor-books", store.Current.Accounting!.OrgSlug);
        Assert.Equal("admin-sub", store.Current.Accounting.ConnectedBy);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("denied")]
    [InlineData("expired")]
    public async Task A_request_not_approved_records_nothing(string status)
    {
        var (controller, store, _) = Build(status);
        Assert.IsType<BadRequestObjectResult>(await controller.Complete(new("gcr_1"), default));
        Assert.Null(store.Current.Accounting);
    }

    [Fact]
    public async Task A_request_for_another_business_is_not_found_and_records_nothing()
    {
        var (controller, store, _) = Build("approved", requestBusiness: Guid.NewGuid());
        Assert.IsType<NotFoundObjectResult>(await controller.Complete(new("gcr_1"), default));
        Assert.Null(store.Current.Accounting);
    }

    [Fact]
    public async Task Disconnect_revokes_the_grant_in_geek_accounting_then_forgets_the_workspace()
    {
        var (controller, store, accounting) = Build("approved");
        await controller.Complete(new("gcr_1"), default);
        Assert.IsType<OkObjectResult>(await controller.Disconnect(default));
        Assert.Contains("DELETE /api/integrations/geek-cater/grant", accounting.Calls);
        Assert.Null(store.Current.Accounting);
    }

    [Fact]
    public async Task A_default_tax_must_be_an_active_tax_of_the_connected_workspace()
    {
        var (controller, store, _) = Build("approved");
        await controller.Complete(new("gcr_1"), default);
        Assert.Null(store.Current.Accounting!.DefaultTaxId);

        Assert.IsType<BadRequestObjectResult>(await controller.SetTax(new("tax_old"), default));
        Assert.IsType<BadRequestObjectResult>(await controller.SetTax(new("tax_elsewhere"), default));
        Assert.Null(store.Current.Accounting!.DefaultTaxId);

        Assert.IsType<OkObjectResult>(await controller.SetTax(new("tax_7"), default));
        Assert.Equal("tax_7", store.Current.Accounting!.DefaultTaxId);
    }
}
