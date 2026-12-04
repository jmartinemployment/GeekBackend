using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing.Accounts;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Models.Social;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static GeekBackend.Tests.Repurposing.PlatformTestKit;
using SocialAccountStatuses = GeekApplication.Models.Publishing.SocialAccountStatuses;
using Post = GeekApplication.Models.Publishing.Post;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// What the publisher tests share: a connected account in the in-memory store with its tokens sealed as GeekAPI seals them, the scope
/// each send opens (the real <see cref="AccountTokenProvider"/> over that store, and the platform clients over fake networks that record
/// every request), the media server's settings, and every log line written while a test ran, so a test can show no token or address
/// reached one.
/// </summary>
internal static class PublisherTestKit
{
    public static readonly Guid WorkspaceId = Guid.Parse("dddddddd-0000-0000-0000-0000000000d1");
    public static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-03T12:00:00Z");
    public static readonly DateTimeOffset Time = Now.AddMinutes(1);

    /// <summary>The account's access token as the platform knows it. It must never appear in a failure or a log line.</summary>
    public const string AccessToken = "PRIVATE-ACCESS-TOKEN-7731";

    public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>One request as a network saw it: its method, its whole address, its body, and every header on it.</summary>
    public sealed record Seen(HttpMethod Method, string Address, string? Body, IReadOnlyDictionary<string, string> Headers)
    {
        public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;

        public string Form(string name) =>
            Body!.Split('&').Select(pair => pair.Split('=', 2)).Where(pair => Uri.UnescapeDataString(pair[0]) == name)
                .Select(pair => Uri.UnescapeDataString(pair[1].Replace('+', ' '))).Single();

        public JsonElement Json() => JsonDocument.Parse(Body!).RootElement;
    }

    /// <summary>A network that records each request and answers what the test scripts; a request it was not told about fails the test.</summary>
    public sealed class Network(Func<Seen, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Seen> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
                .ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            var seen = new Seen(request.Method, request.RequestUri!.ToString(), body, headers);
            lock (Calls) Calls.Add(seen);
            return respond(seen);
        }
    }

    public static HttpResponseMessage Answer(HttpStatusCode status, object body) => Json(status, JsonSerializer.Serialize(body, Web));

    /// <summary>Every log line written, at every level, with the exception's own text when one was logged.</summary>
    public sealed class Logs : ILoggerProvider
    {
        public List<string> Lines { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Writer(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Writer(Logs logs, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (logs.Lines) logs.Lines.Add($"{category} {logLevel}: {formatter(state, exception)} {exception}");
            }
        }
    }

    private static readonly ECDsa MediaKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public const string MediaServer = "https://media.site.test/";

    public static RepurposingMediaSettings Media() => RepurposingMediaSettings.From(
        PlatformTestKit.Env(
            (RepurposingMediaSettings.UrlVariable, MediaServer),
            (RepurposingMediaSettings.ApiKeyVariable, "PRIVATE-MEDIA-KEY"),
            (RepurposingMediaSettings.SigningKeyVariable, Convert.ToBase64String(MediaKey.ExportPkcs8PrivateKey()))),
        () => [RepurposingMediaSettings.Caller]);

    public static RepurposingMediaSettings NoMedia() => RepurposingMediaSettings.From(_ => null, () => []);

    /// <summary>A post as the sender reads it, being sent through <paramref name="account"/>.</summary>
    public static PostForSending Sending(Post post, SocialAccountTokens account) =>
        new(post with { Status = PostStatuses.Publishing, AccountId = account.Id }, account);

    public static Post Post(string platform, string postType, string? title, string body, Guid? mediaId = null, JsonElement? slides = null,
        JsonElement? hashtags = null) => new(
        Guid.NewGuid(), WorkspaceId, Guid.NewGuid(), platform, postType, title, body, mediaId, slides, hashtags, PostStatuses.Scheduled, Time, null, null,
        Now.AddDays(-1), Now.AddDays(-1));

    /// <summary>The store, the token protector and the logs one test's sends use, and the scope they open.</summary>
    public sealed class Rig
    {
        public Clock Clock { get; } = new(Now);
        public PublishingTokenProtector Protector { get; } = new(Configured());
        public AccountStore Store { get; }
        public Logs Logs { get; } = new();

        public Rig() => Store = new AccountStore(Clock);

        /// <summary>A connected account whose token never expires (a Meta Page's) or lasts well past the test, sealed as GeekAPI seals it.</summary>
        public SocialAccountTokens Seed(string platform, string platformAccountId, string status = "connected", DateTimeOffset? expires = null)
        {
            var owner = new TokenOwner(WorkspaceId, platform, platformAccountId);
            var row = new SocialAccountTokens(
                Guid.NewGuid(), WorkspaceId, platform, platformAccountId, "The account", false,
                Protector.Seal(new SocialToken(AccessToken), owner).Value!, null, expires, null, status,
                status == SocialAccountStatuses.Connected ? null : "The platform refused the renewal.", Now.AddDays(-30), Now.AddDays(-1));
            Store.Rows.Add(row);
            return row;
        }

        /// <summary>
        /// The services a send's scope reads: the real token provider over the store (no renewer, so a token is used as stored), every log
        /// line captured, and the clients the test adds.
        /// </summary>
        public ServiceProvider Services(Action<IServiceCollection> clients)
        {
            var services = new ServiceCollection();
            services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(Logs));
            services.AddSingleton<ISocialAccountStore>(Store);
            services.AddSingleton(Protector);
            services.AddSingleton(new PlatformConnectors([], [], []));
            services.AddSingleton<AccountRenewalLocks>();
            services.AddSingleton<TimeProvider>(Clock);
            services.AddScoped<AccountTokenProvider>();
            clients(services);
            return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        }

        /// <summary>Every log line and failure the test produced, for the check that none carries a secret.</summary>
        public void AssertNothingCarries(IEnumerable<string?> failures, params string[] secrets)
        {
            var texts = Logs.Lines.Concat(failures.Where(f => f is not null).Select(f => f!)).ToList();
            foreach (var secret in secrets.Append(AccessToken))
                Assert.DoesNotContain(texts, text => text.Contains(secret, StringComparison.Ordinal));
        }
    }
}
