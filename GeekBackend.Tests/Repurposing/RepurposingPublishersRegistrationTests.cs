using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Publishing.Sending;
using GeekAPI.Services.Scheduling;
using GeekAPI.Services.Social.LinkedIn;
using GeekAPI.Services.Social.Meta;
using GeekAPI.Services.Social.YouTube;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekBackend.Tests.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using static GeekBackend.Tests.Repurposing.PlatformTestKit;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The publishers as GeekAPI registers them: each resolves for the scheduler's life with the scope checks on, every kind of post and
/// account the plan publishes has exactly one, and nothing else has any (so the schedule route still refuses what no one sends).
/// </summary>
public sealed class RepurposingPublishersRegistrationTests
{
    private static ServiceProvider Registered()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient<MetaGraphClient>(client => client.BaseAddress = new Uri("https://graph.facebook.com/"));
        services.AddHttpClient<LinkedInClient>(client => client.BaseAddress = new Uri("https://api.linkedin.com/"));
        services.AddHttpClient<YouTubeClient>(client => client.BaseAddress = new Uri("https://www.googleapis.com/"));
        services.AddScoped<ISocialAccountStore>(_ => new AccountStore(TimeProvider.System));
        services.AddScoped<IConnectChoiceStore>(_ => new ChoiceStore(TimeProvider.System));
        services.AddScoped<IYouTubeQuotaStore>(_ => new StubYouTubeQuotaStore());
        PublishingAccountsRegistration.AddPublishingAccounts(services, Env(Everything()));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(PublisherTestKit.Media());
        services.AddSingleton<MediaUploadTokenSigner>();
        services.AddHttpClient<IVpsMediaClient, VpsMediaClient>();
        services.AddHttpClient<VpsMediaPushClient>();
        services.AddSingleton<IStopGeekApi, Stops>();
        services.AddScheduler(_ => new SchedulerSettings(TimeSpan.FromMinutes(4)));
        PublishingSendingRegistration.AddPublishingSenders(services);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    [Fact]
    public void Every_kind_of_post_the_plan_publishes_has_exactly_one_publisher_and_nothing_else_has_one()
    {
        using var provider = Registered();
        var publishers = provider.GetRequiredService<IEnumerable<IPostPublisher>>().ToList();

        var sent = SocialAccountPlatforms.All
            .SelectMany(account => PostTypes.All.Select(type => (account, type, count: publishers.Count(p => p.Sends(account, type)))))
            .Where(pair => pair.count > 0)
            .ToList();

        Assert.All(sent, pair => Assert.Equal(1, pair.count));
        Assert.Equal(
            new[]
            {
                (SocialAccountPlatforms.Facebook, PostTypes.AuthorityPost),
                (SocialAccountPlatforms.Facebook, PostTypes.CarouselImages),
                (SocialAccountPlatforms.Facebook, PostTypes.Graphic),
                (SocialAccountPlatforms.Facebook, PostTypes.ShortVideo),
                (SocialAccountPlatforms.GoogleBusiness, PostTypes.Graphic),
                (SocialAccountPlatforms.Instagram, PostTypes.CarouselImages),
                (SocialAccountPlatforms.Instagram, PostTypes.Graphic),
                (SocialAccountPlatforms.Instagram, PostTypes.ShortVideo),
                (SocialAccountPlatforms.InstagramDirect, PostTypes.CarouselImages),
                (SocialAccountPlatforms.InstagramDirect, PostTypes.Graphic),
                (SocialAccountPlatforms.InstagramDirect, PostTypes.ShortVideo),
                (SocialAccountPlatforms.LinkedInMember, PostTypes.AuthorityPost),
                (SocialAccountPlatforms.LinkedInMember, PostTypes.CarouselPdf),
                (SocialAccountPlatforms.LinkedInMember, PostTypes.Graphic),
                (SocialAccountPlatforms.LinkedInMember, PostTypes.ShortVideo),
                (SocialAccountPlatforms.LinkedInOrganization, PostTypes.AuthorityPost),
                (SocialAccountPlatforms.LinkedInOrganization, PostTypes.CarouselPdf),
                (SocialAccountPlatforms.LinkedInOrganization, PostTypes.Graphic),
                (SocialAccountPlatforms.LinkedInOrganization, PostTypes.ShortVideo),
                (SocialAccountPlatforms.Threads, PostTypes.AuthorityPost),
                (SocialAccountPlatforms.Threads, PostTypes.CarouselImages),
                (SocialAccountPlatforms.Threads, PostTypes.Graphic),
                (SocialAccountPlatforms.Threads, PostTypes.ShortVideo),
                (SocialAccountPlatforms.YouTube, PostTypes.ShortVideo),
                (SocialAccountPlatforms.YouTube, PostTypes.VideoLongForm),
            }.OrderBy(p => p.Item1, StringComparer.Ordinal).ThenBy(p => p.Item2, StringComparer.Ordinal),
            sent.Select(pair => (pair.account, pair.type)).OrderBy(p => p.account, StringComparer.Ordinal).ThenBy(p => p.type, StringComparer.Ordinal));

        Assert.Equal(
            new[] { nameof(FacebookReelPublisher), nameof(InstagramGraphicPublisher), nameof(InstagramReelPublisher) },
            publishers.Where(p => p.NeedsPreparation).Select(p => p.GetType().Name).OrderBy(n => n, StringComparer.Ordinal));
        Assert.Equal(
            new[] { nameof(FacebookReelPublisher), nameof(InstagramReelPublisher) },
            publishers.Where(p => p.SendNowWaitsForPreparation).Select(p => p.GetType().Name).OrderBy(n => n, StringComparer.Ordinal));
    }

    [Fact]
    public void The_scheduler_runs_a_posts_send_and_a_reels_preparation_and_the_routes_schedule_through_it()
    {
        using var provider = Registered();

        Assert.Equal(
            [PostSendWork.KindName, ReelPrepareWork.KindName],
            provider.GetRequiredService<IEnumerable<IScheduledWork>>().Select(w => w.Kind));
        Assert.Same(provider.GetRequiredService<Scheduler>(), provider.GetRequiredService<IScheduler>());
        Assert.IsType<PublishSchedule>(provider.GetRequiredService<IPublishSchedule>());
        Assert.IsType<Stops>(provider.GetRequiredService<IStopGeekApi>());
    }

    [Fact]
    public void A_sends_scope_resolves_what_the_publishers_take_from_it()
    {
        using var provider = Registered();
        using var scope = provider.CreateScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<AccountTokenProvider>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<LinkedInDocumentUploader>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<LinkedInMediaUploader>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<VpsMediaPushClient>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<VpsMediaStreamClient>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IVpsMediaClient>());
    }

    private sealed class StubYouTubeQuotaStore : IYouTubeQuotaStore
    {
        public Task<GeekApplication.Results.Result<YouTubeQuotaReservation>> ReserveAsync(ReserveYouTubeQuotaCommand command, CancellationToken ct = default) =>
            Task.FromResult(GeekApplication.Results.Result<YouTubeQuotaReservation>.Success(new YouTubeQuotaReservation(true, command.QuotaDay, 1, command.UnitsRequested, 1, command.UnitsRequested)));

        public Task<GeekApplication.Results.Result<YouTubeQuotaUsage>> GetUsageAsync(DateOnly quotaDay, Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(GeekApplication.Results.Result<YouTubeQuotaUsage>.Success(new YouTubeQuotaUsage(quotaDay, 0, 0, 0, 0)));
    }
}
