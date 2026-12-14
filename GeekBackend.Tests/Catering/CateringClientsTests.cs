using GeekAPI.Auth;
using GeekAPI.Services.Catering;
using GeekApplication.Models.Catering;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekBackend.Tests.Catering;

/// <summary>
/// Clients (the portal): a request waits for approval and staff link it to an account; an invitation makes its own email a client at once,
/// once; a declined person can't simply ask again; the client role never stands in for staff, nor admin for a client; and email links open
/// the one site with the business named.
/// </summary>
public class CateringClientsTests
{
    private static (CateringDbContext Db, CateringJobRepository Jobs) Seeded()
    {
        var business = Guid.NewGuid();
        var db = new CateringDbContext(new DbContextOptionsBuilder<CateringDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
            CateringTenant.For(business));
        db.Businesses.Add(new CateringBusinessRow { Id = business, Name = "Sabor", Slug = "sabor" });
        db.BooksCustomers.AddRange(
            new CateringBooksCustomerRow { CustomerId = "cus_acme", Name = "Acme Corp", UpdatedAt = DateTime.UtcNow },
            new CateringBooksCustomerRow { CustomerId = "cus_delta", Name = "Delta Dental", UpdatedAt = DateTime.UtcNow });
        db.CustomerSettings.Add(new CateringCustomerSettingsRow { AccountGoCustomerId = "cus_delta", PayLater = true });
        db.SaveChanges();
        return (db, new CateringJobRepository(db));
    }

    private static CateringClientJoinCommand Join(string user, string email, string? invite = null) =>
        new(user, email, "Ana Diaz", "Acme Corp", "305-555-0100", invite);

    [Fact]
    public async Task A_request_waits_until_staff_approve_it_as_an_account()
    {
        var (_, jobs) = Seeded();
        var joined = await jobs.JoinClientAsync(Join("u1", "Ana@Acme.example"));
        Assert.True(joined.IsSuccess);
        Assert.False(joined.Value!.Activated);
        Assert.Equal(CateringClientStatuses.Pending, joined.Value.Login.Status);
        Assert.Equal("ana@acme.example", joined.Value.Login.Email);

        var noAccount = await jobs.DecideClientAsync("u1", new CateringClientDecisionCommand(CateringClientStatuses.Active, null, null, "staff"));
        Assert.Equal(CateringFailureCodes.InvalidRequest, noAccount.ErrorCode);
        var unknown = await jobs.DecideClientAsync("u1", new CateringClientDecisionCommand(CateringClientStatuses.Active, "cus_nope", null, "staff"));
        Assert.Equal(CateringFailureCodes.InvalidRequest, unknown.ErrorCode);

        var approved = await jobs.DecideClientAsync("u1", new CateringClientDecisionCommand(CateringClientStatuses.Active, "cus_acme", "con_1", "staff"));
        Assert.Equal(CateringClientStatuses.Active, approved.Value!.Status);
        Assert.Equal("Acme Corp", approved.Value.CustomerName);
        Assert.False(approved.Value.PayLater);

        var again = await jobs.JoinClientAsync(Join("u1", "ana@acme.example"));
        Assert.True(again.Value!.Activated);
        Assert.Equal("cus_acme", again.Value.Login.CustomerId);
    }

    [Fact]
    public async Task An_invitation_makes_its_own_email_a_client_once()
    {
        var (_, jobs) = Seeded();
        var token = CateringClients.NewToken();
        var invite = await jobs.InviteClientAsync(new CateringClientInviteCommand("bo@delta.example", "Bo", "cus_delta", null,
            CateringClients.Hash(token), DateTime.UtcNow.AddDays(14), "staff"));
        Assert.Equal("Delta Dental", invite.Value!.CustomerName);

        var wrongPerson = await jobs.JoinClientAsync(Join("u2", "someone@else.example", CateringClients.Hash(token)));
        Assert.Equal(CateringFailureCodes.Conflict, wrongPerson.ErrorCode);

        var joined = await jobs.JoinClientAsync(Join("u3", "BO@delta.example", CateringClients.Hash(token)));
        Assert.True(joined.Value!.Activated);
        Assert.Equal("cus_delta", joined.Value.Login.CustomerId);
        Assert.True(joined.Value.Login.PayLater);

        var twice = await jobs.JoinClientAsync(Join("u4", "bo@delta.example", CateringClients.Hash(token)));
        Assert.Equal(CateringFailureCodes.Conflict, twice.ErrorCode);

        var roster = await jobs.ClientRosterAsync();
        Assert.Empty(roster.Value!.Invites);
        Assert.Single(roster.Value.Logins, l => l.UserId == "u3");
    }

    [Fact]
    public async Task An_expired_or_withdrawn_invitation_does_not_work()
    {
        var (_, jobs) = Seeded();
        var expired = CateringClients.NewToken();
        await jobs.InviteClientAsync(new CateringClientInviteCommand("a@x.example", "A", "cus_acme", null, CateringClients.Hash(expired), DateTime.UtcNow.AddMinutes(-1), null));
        Assert.Equal(CateringFailureCodes.Conflict, (await jobs.JoinClientAsync(Join("u5", "a@x.example", CateringClients.Hash(expired)))).ErrorCode);

        var withdrawn = CateringClients.NewToken();
        var invite = await jobs.InviteClientAsync(new CateringClientInviteCommand("b@x.example", "B", "cus_acme", null, CateringClients.Hash(withdrawn), DateTime.UtcNow.AddDays(1), null));
        Assert.True((await jobs.RevokeClientInviteAsync(invite.Value!.Id)).IsSuccess);
        Assert.Equal(CateringFailureCodes.Conflict, (await jobs.JoinClientAsync(Join("u6", "b@x.example", CateringClients.Hash(withdrawn)))).ErrorCode);
    }

    [Fact]
    public async Task A_declined_person_cannot_ask_again_on_their_own_but_an_invitation_lets_them_in()
    {
        var (_, jobs) = Seeded();
        await jobs.JoinClientAsync(Join("u7", "c@x.example"));
        await jobs.DecideClientAsync("u7", new CateringClientDecisionCommand(CateringClientStatuses.Declined, null, null, "staff"));
        Assert.Equal(CateringFailureCodes.Conflict, (await jobs.JoinClientAsync(Join("u7", "c@x.example"))).ErrorCode);
        Assert.Empty((await jobs.ClientRosterAsync()).Value!.Logins);

        var token = CateringClients.NewToken();
        await jobs.InviteClientAsync(new CateringClientInviteCommand("c@x.example", "C", "cus_acme", null, CateringClients.Hash(token), DateTime.UtcNow.AddDays(1), null));
        Assert.True((await jobs.JoinClientAsync(Join("u7", "c@x.example", CateringClients.Hash(token)))).Value!.Activated);
    }

    [Fact]
    public async Task Requests_come_first_on_the_roster_then_clients_by_name()
    {
        var (_, jobs) = Seeded();
        await jobs.JoinClientAsync(Join("a", "a@x.example") with { Name = "Zoe" });
        await jobs.DecideClientAsync("a", new CateringClientDecisionCommand(CateringClientStatuses.Active, "cus_acme", null, null));
        await jobs.JoinClientAsync(Join("b", "b@x.example") with { Name = "Ben" });
        await jobs.JoinClientAsync(Join("c", "c@x.example") with { Name = "Amy" });
        await jobs.DecideClientAsync("c", new CateringClientDecisionCommand(CateringClientStatuses.Active, "cus_delta", null, null));
        Assert.Equal(["b", "c", "a"], (await jobs.ClientRosterAsync()).Value!.Logins.Select(l => l.UserId));
    }

    [Fact]
    public void A_request_needs_a_name_and_an_email()
    {
        Assert.NotNull(CateringClients.Check(Join("u", "not-an-email")));
        Assert.NotNull(CateringClients.Check(Join("u", "a@x.example") with { Name = " " }));
        Assert.Null(CateringClients.Check(Join("u", "a@x.example")));
        Assert.NotNull(CateringClients.Check(new CateringClientDecisionCommand("pending", "cus_acme", null, null)));
    }

    [Fact]
    public void The_client_role_never_stands_in_for_staff_and_admin_never_stands_in_for_a_client()
    {
        var business = Guid.NewGuid();
        var client = new Dictionary<Guid, IReadOnlySet<string>> { [business] = new HashSet<string> { CateringAuthConstants.ClientScope } };
        var admin = new Dictionary<Guid, IReadOnlySet<string>> { [business] = new HashSet<string> { CateringAuthConstants.AdminScope } };
        Assert.False(CateringMemberships.Allows(client, business, [CateringAuthConstants.SalesScope]));
        Assert.False(CateringMemberships.Allows(client, business, [CateringAuthConstants.SalesScope, CateringAuthConstants.KitchenScope, CateringAuthConstants.DriverScope]));
        Assert.True(CateringMemberships.Allows(client, business, [CateringAuthConstants.ClientScope]));
        Assert.False(CateringMemberships.Allows(admin, business, [CateringAuthConstants.ClientScope]));
        Assert.True(CateringMemberships.Allows(admin, business, [CateringAuthConstants.SalesScope]));
    }

    [Fact]
    public void Email_links_open_the_one_site_and_name_the_business()
    {
        var settings = CateringEmailSettings.From(name => name switch
        {
            "CATERING_APP_URL" => "https://geek-cater.geekatyourspot.com",
            _ => null,
        });
        Assert.Equal("https://geek-cater.geekatyourspot.com/p/tok?c=sabor", settings.GuestLink("sabor", "p/tok"));
        Assert.Equal("https://geek-cater.geekatyourspot.com/order/confirmed/abc?c=sabor", settings.GuestLink("sabor", "order/confirmed/abc"));
        var fallback = CateringEmailSettings.From(_ => null);
        Assert.Equal(new Uri("https://geek-cater.geekatyourspot.com/"), fallback.Site);
    }
}
