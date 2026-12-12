using GeekAPI.Auth;
using GeekAPI.Controllers.Catering.Hubs;
using GeekAPI.Services.Catering;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.SignalR;

namespace GeekBackend.Tests.Catering;

/// <summary>P1.4: the single-use hub ticket, the channels each scope opens, and the catch-up a reconnect receives.</summary>
public class CateringLiveTests
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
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

    [Fact]
    public void A_ticket_opens_once_and_names_its_business_and_scopes()
    {
        var tickets = new CateringLiveTickets(new EphemeralDataProtectionProvider(), TimeProvider.System);
        var business = Guid.NewGuid();
        var raw = tickets.Mint("u1", business, [CateringAuthConstants.KitchenScope]);

        var ticket = tickets.Redeem(raw);
        Assert.NotNull(ticket);
        Assert.Equal(("u1", business), (ticket!.UserId, ticket.BusinessId));
        Assert.Equal([CateringAuthConstants.KitchenScope], ticket.Scopes);
        Assert.Null(tickets.Redeem(raw));
    }

    [Fact]
    public void An_expired_forged_or_missing_ticket_is_refused()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var tickets = new CateringLiveTickets(new EphemeralDataProtectionProvider(), clock);
        var raw = tickets.Mint("u1", Guid.NewGuid(), [CateringAuthConstants.SalesScope]);
        clock.Now += CateringLiveTickets.Lifetime + TimeSpan.FromSeconds(1);
        Assert.Null(tickets.Redeem(raw));

        var other = new CateringLiveTickets(new EphemeralDataProtectionProvider(), TimeProvider.System);
        Assert.Null(other.Redeem(new CateringLiveTickets(new EphemeralDataProtectionProvider(), TimeProvider.System).Mint("u1", Guid.NewGuid(), [])));
        Assert.Null(tickets.Redeem(null));
        Assert.Null(tickets.Redeem("not-a-ticket"));
    }

    [Fact]
    public void Each_scope_opens_only_its_own_channel_and_admin_opens_all()
    {
        Assert.Equal([CateringLiveEvents.Drive], CateringLiveEvents.ChannelsFor([CateringAuthConstants.DriverScope]));
        Assert.Equal([CateringLiveEvents.Kitchen], CateringLiveEvents.ChannelsFor([CateringAuthConstants.KitchenScope]));
        Assert.Equal([CateringLiveEvents.Today], CateringLiveEvents.ChannelsFor([CateringAuthConstants.SalesScope]));
        Assert.Equal([CateringLiveEvents.Today, CateringLiveEvents.Kitchen, CateringLiveEvents.Drive], CateringLiveEvents.ChannelsFor([CateringAuthConstants.AdminScope]));
        Assert.NotEqual(CateringLiveEvents.Group(Guid.NewGuid(), CateringLiveEvents.Today), CateringLiveEvents.Group(Guid.NewGuid(), CateringLiveEvents.Today));
    }

    [Fact]
    public async Task A_reconnect_gets_what_it_missed_on_its_channels_and_never_another_businesss()
    {
        var events = new CateringLiveEvents(new Silent());
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var job = Guid.NewGuid();
        await events.PublishAsync(a, "JobChanged", job, CateringLiveEvents.Today, CateringLiveEvents.Kitchen);
        await events.PublishAsync(b, "JobChanged", Guid.NewGuid(), CateringLiveEvents.Today);
        await events.PublishAsync(a, "ProofRecorded", job, CateringLiveEvents.Drive);

        var kitchen = events.Since(a, [CateringLiveEvents.Kitchen], 0)!;
        Assert.Equal("JobChanged", Assert.Single(kitchen).Name);
        var afterFirst = events.Since(a, [CateringLiveEvents.Today, CateringLiveEvents.Drive], 2)!;
        Assert.Equal("ProofRecorded", Assert.Single(afterFirst).Name);
        Assert.Empty(events.Since(a, [CateringLiveEvents.Today], 3)!);
        Assert.Null(events.Since(a, [CateringLiveEvents.Today], 99));
    }

    [Fact]
    public async Task When_the_buffer_no_longer_reaches_back_the_screen_is_told_to_resync()
    {
        var events = new CateringLiveEvents(new Silent());
        var a = Guid.NewGuid();
        for (var i = 0; i < CateringLiveEvents.Kept + 10; i++)
            await events.PublishAsync(a, "JobChanged", null, CateringLiveEvents.Today);
        Assert.Null(events.Since(a, [CateringLiveEvents.Today], 3));
        Assert.NotNull(events.Since(a, [CateringLiveEvents.Today], CateringLiveEvents.Kept + 5));
    }
}
