using System.Text.Json;
using GeekAPI.Services.Social.Publishing;
using GeekAPI.Services.Social.Review;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using GeekRepository.Data;
using GeekRepository.Repositories.Social;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace GeekBackend.Tests.Social;

/// <summary>
/// Short posts from one long-form source. The writer's answer is checked in code before anyone sees it, and one bad
/// proposal stops the whole call with the reason; the service refuses until the tenant has accepted the AI terms; the
/// store keeps a source with its text only when the text is whole.
/// </summary>
public class ShortPostTests
{
    private const string Article =
        "Automating accounts payable cuts invoice handling from 12 minutes to 3 minutes. " +
        "Small businesses that match invoices to purchase orders by software catch duplicate payments early. " +
        "A person approves every payment before it goes out.";

    private static ContentSource ReadySource() => new()
    {
        Id = Guid.NewGuid(),
        TenantId = Guid.NewGuid(),
        Kind = ContentSourceKinds.Url,
        CanonicalUrl = "https://geekatyourspot.com/blog/automating-accounts-payable",
        Status = ContentSourceStatuses.Ready,
        Title = "Automating accounts payable",
        ExtractedText = Article,
    };

    private static string Answer(params (string Hook, string Body)[] posts) => JsonSerializer.Serialize(new
    {
        posts = posts.Select(p => new { hook = p.Hook, body = p.Body }),
    });

    private static (ShortPostWriter Writer, FakeModelClient Model) Writer(string json)
    {
        var model = new FakeModelClient(_ => FakeModelClient.Answer(json));
        return (new ShortPostWriter(model, NullLogger<ShortPostWriter>.Instance), model);
    }

    private static readonly (string, string) Good1 = ("Invoice handling can drop from 12 minutes to 3.", "Matching invoices to purchase orders by software does the slow part for you.");
    private static readonly (string, string) Good2 = ("Duplicate payments get caught early.", "Small businesses that match invoices to purchase orders by software see a repeat before it is paid.");

    [Fact]
    public async Task Good_answers_become_posts_that_open_with_their_hook_and_the_model_never_gets_a_link()
    {
        var (writer, model) = Writer(Answer(Good1, Good2));
        var source = ReadySource();

        var result = await writer.WriteAsync(source.TenantId, "Geek at Your Spot", source, null, 2);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(2, result.Value!.Count);
        Assert.Equal("Invoice handling can drop from 12 minutes to 3.\n\nMatching invoices to purchase orders by software does the slow part for you.", result.Value[0].Text);
        Assert.StartsWith(result.Value[1].Hook, result.Value[1].Text, StringComparison.Ordinal);
        var request = Assert.Single(model.Requests);
        Assert.Equal(source.TenantId, request.TenantId);
        Assert.Contains(Article, request.UserMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(source.CanonicalUrl, request.UserMessage, StringComparison.Ordinal);
        Assert.Contains("attached to the post separately", request.SystemPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_business_profile_reaches_the_model_only_when_it_has_something_in_it()
    {
        var source = ReadySource();
        var (empty, emptyModel) = Writer(Answer(Good1));
        await empty.WriteAsync(source.TenantId, "Geek", source, new ContentProfile(), 1);
        Assert.DoesNotContain("<profile>", emptyModel.Requests[0].UserMessage, StringComparison.Ordinal);

        var (filled, filledModel) = Writer(Answer(Good1));
        await filled.WriteAsync(source.TenantId, "Geek", source, new ContentProfile { TargetAudiences = "Bookkeepers", PreferredVoice = "Plain and direct" }, 1);
        Assert.Contains("Who it serves: Bookkeepers", filledModel.Requests[0].UserMessage, StringComparison.Ordinal);
        Assert.Contains("How it should sound: Plain and direct", filledModel.Requests[0].UserMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public async Task A_count_outside_one_to_five_is_refused_before_the_model_is_called(int count)
    {
        var source = ReadySource();
        var writer = new ShortPostWriter(FakeModelClient.Never(), NullLogger<ShortPostWriter>.Instance);

        var result = await writer.WriteAsync(source.TenantId, "Geek", source, null, count);

        Assert.Equal(SocialFailureCodes.InvalidRequest, result.ErrorCode);
    }

    [Fact]
    public async Task A_source_with_no_text_is_refused_before_the_model_is_called()
    {
        var source = ReadySource();
        source.Status = ContentSourceStatuses.PendingExtraction;
        source.ExtractedText = null;
        var writer = new ShortPostWriter(FakeModelClient.Never(), NullLogger<ShortPostWriter>.Instance);

        var result = await writer.WriteAsync(source.TenantId, "Geek", source, null, 2);

        Assert.Equal(SocialFailureCodes.InvalidRequest, result.ErrorCode);
        Assert.Contains("no text", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("count", "Invoice handling can drop from 12 minutes to 3.", "Short body.", "wrote 1 posts and 2 were asked for")]
    public async Task The_wrong_number_of_posts_is_a_failure(string _, string hook, string body, string expected)
    {
        var (writer, _) = Writer(Answer((hook, body)));
        var source = ReadySource();

        var result = await writer.WriteAsync(source.TenantId, "Geek", source, null, 2);

        Assert.Equal(SocialFailureCodes.ModelFailed, result.ErrorCode);
        Assert.Contains(expected, result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_number_the_article_does_not_contain_stops_the_call()
    {
        var (writer, _) = Writer(Answer(("Invoice handling can drop from 12 minutes to 3.", "Teams save 40 hours a month."), Good2));
        var source = ReadySource();

        var result = await writer.WriteAsync(source.TenantId, "Geek", source, null, 2);

        Assert.Equal(SocialFailureCodes.ModelFailed, result.ErrorCode);
        Assert.Contains("number 40", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_repeated_hook_stops_the_call()
    {
        var (writer, _) = Writer(Answer(Good1, ("INVOICE HANDLING CAN DROP FROM 12 MINUTES TO 3.", "Another body.")));
        var source = ReadySource();

        var result = await writer.WriteAsync(source.TenantId, "Geek", source, null, 2);

        Assert.Contains("repeats an earlier hook", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_hook_over_the_limit_stops_the_call()
    {
        var (writer, _) = Writer(Answer((new string('a', ShortPostLimits.HookMaxCharacters + 1), "Body.")));
        var source = ReadySource();

        var result = await writer.WriteAsync(source.TenantId, "Geek", source, null, 1);

        Assert.Contains("hook is longer than", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_extra_property_or_a_missing_one_is_not_accepted()
    {
        var (extra, _) = Writer("""{"posts":[{"hook":"A hook.","body":"A body.","note":"x"}]}""");
        var (missing, _) = Writer("""{"posts":[{"hook":"A hook."}]}""");
        var source = ReadySource();

        Assert.Contains("not a hook and a body", (await extra.WriteAsync(source.TenantId, "Geek", source, null, 1)).Error, StringComparison.Ordinal);
        Assert.Contains("not a hook and a body", (await missing.WriteAsync(source.TenantId, "Geek", source, null, 1)).Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_model_call_comes_back_as_its_own_failure()
    {
        var model = new FakeModelClient(_ => Result<JsonElement>.Failure("not configured", SocialFailureCodes.NotConfigured));
        var writer = new ShortPostWriter(model, NullLogger<ShortPostWriter>.Instance);
        var source = ReadySource();

        var result = await writer.WriteAsync(source.TenantId, "Geek", source, null, 1);

        Assert.Equal(SocialFailureCodes.NotConfigured, result.ErrorCode);
    }

    // ----- The service -----

    private sealed class StubWriter(Result<IReadOnlyList<ShortPostProposal>> answer) : IShortPostWriter
    {
        public int Calls { get; private set; }

        public Task<Result<IReadOnlyList<ShortPostProposal>>> WriteAsync(
            Guid tenantId, string businessName, ContentSource source, ContentProfile? profile, int count, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(answer);
        }
    }

    private sealed class StubSources(Result<ContentSource> answer) : IContentSourceStore
    {
        public Task<Result<ContentSource>> CreateAsync(Guid tenantId, CreateContentSourceCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<ContentSource>> GetAsync(Guid tenantId, Guid sourceId, CancellationToken ct = default) => Task.FromResult(answer);
        public Task<Result<IReadOnlyList<ContentSource>>> ListAsync(Guid tenantId, int limit, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubProfiles : IContentProfileStore
    {
        public Task<Result<ContentProfile>> GetProfileAsync(Guid tenantId, CancellationToken ct = default) => Task.FromResult(Result<ContentProfile>.Success(new ContentProfile { TenantId = tenantId }));
        public Task<Result<ContentProfile>> SaveProfileAsync(Guid tenantId, SaveContentProfileCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<ContentCallToAction>> CreateCtaAsync(Guid tenantId, CreateContentCallToActionCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<ContentCallToAction>>> ListCtasAsync(Guid tenantId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static ShortPostService Service(DateTime? consent, Result<ContentSource> source, StubWriter writer)
    {
        var store = new FakeSocialStore
        {
            OnGetTenant = id => Result<SocialTenant>.Success(new SocialTenant { Id = id, Name = "Geek", AiConsentAcceptedAt = consent }),
        };
        return new ShortPostService(store, new StubSources(source), new StubProfiles(), writer, new OutboundTextReviewer());
    }

    private static Result<IReadOnlyList<ShortPostProposal>> OnePost() =>
        Result<IReadOnlyList<ShortPostProposal>>.Success(new[] { new ShortPostProposal { Hook = "H.", Body = "B.", Text = "H.\n\nB." } });

    [Fact]
    public async Task Without_the_AI_terms_nothing_reaches_the_writer()
    {
        var writer = new StubWriter(OnePost());
        var service = Service(null, Result<ContentSource>.Success(ReadySource()), writer);

        var result = await service.GenerateAsync(Guid.NewGuid(), Guid.NewGuid(), 2, CancellationToken.None);

        Assert.Equal(SocialFailureCodes.Forbidden, result.ErrorCode);
        Assert.Equal(0, writer.Calls);
    }

    [Fact]
    public async Task Without_the_AI_terms_an_article_is_not_even_read()
    {
        var writer = new StubWriter(OnePost());
        var service = Service(null, Result<ContentSource>.Success(ReadySource()), writer);
        var reads = 0;

        var result = await service.GenerateAsync(Guid.NewGuid(), _ =>
        {
            reads++;
            return Task.FromResult(Result<ContentSource>.Success(ReadySource()));
        }, 2, CancellationToken.None);

        Assert.Equal(SocialFailureCodes.Forbidden, result.ErrorCode);
        Assert.Equal(0, reads);
        Assert.Equal(0, writer.Calls);
    }

    [Fact]
    public async Task An_article_that_could_not_be_read_stops_before_the_writer_and_keeps_its_reason()
    {
        var writer = new StubWriter(OnePost());
        var service = Service(DateTime.UtcNow, Result<ContentSource>.Success(ReadySource()), writer);

        var result = await service.GenerateAsync(
            Guid.NewGuid(), _ => Task.FromResult(Result<ContentSource>.Failure("The RAG Library gave no text.", SocialFailureCodes.StoreUnavailable)), 2, CancellationToken.None);

        Assert.Equal(SocialFailureCodes.StoreUnavailable, result.ErrorCode);
        Assert.Equal("The RAG Library gave no text.", result.Error);
        Assert.Equal(0, writer.Calls);
    }

    [Fact]
    public async Task A_source_still_waiting_for_its_text_is_a_conflict_and_the_writer_is_not_called()
    {
        var pending = ReadySource();
        pending.Status = ContentSourceStatuses.PendingExtraction;
        var writer = new StubWriter(OnePost());
        var service = Service(DateTime.UtcNow, Result<ContentSource>.Success(pending), writer);

        var result = await service.GenerateAsync(Guid.NewGuid(), pending.Id, 2, CancellationToken.None);

        Assert.Equal(SocialFailureCodes.Conflict, result.ErrorCode);
        Assert.Equal(0, writer.Calls);
    }

    [Fact]
    public async Task A_missing_source_is_not_found()
    {
        var service = Service(DateTime.UtcNow, Result<ContentSource>.Failure("No such source.", SocialFailureCodes.NotFound), new StubWriter(OnePost()));

        var result = await service.GenerateAsync(Guid.NewGuid(), Guid.NewGuid(), 2, CancellationToken.None);

        Assert.Equal(SocialFailureCodes.NotFound, result.ErrorCode);
    }

    [Fact]
    public async Task The_set_carries_the_sources_own_address_for_the_link_back()
    {
        var source = ReadySource();
        var service = Service(DateTime.UtcNow, Result<ContentSource>.Success(source), new StubWriter(OnePost()));

        var result = await service.GenerateAsync(source.TenantId, source.Id, 1, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(source.CanonicalUrl, result.Value!.LinkUrl);
        Assert.Equal(source.Title, result.Value.SourceTitle);
        Assert.Single(result.Value.Posts);
    }

    [Theory]
    [InlineData("Read it at https://example.com/post.")]
    [InlineData("A person approves every payment \u2014 always.")]
    public async Task A_proposal_that_breaks_the_posting_rules_stops_the_call_and_names_the_rule(string body)
    {
        var source = ReadySource();
        var broken = Result<IReadOnlyList<ShortPostProposal>>.Success(new[]
        {
            new ShortPostProposal { Hook = "Fine.", Body = "Fine.", Text = "Fine.\n\nFine." },
            new ShortPostProposal { Hook = "Hook.", Body = body, Text = $"Hook.\n\n{body}" },
        });
        var service = Service(DateTime.UtcNow, Result<ContentSource>.Success(source), new StubWriter(broken));

        var result = await service.GenerateAsync(source.TenantId, source.Id, 2, CancellationToken.None);

        Assert.Equal(SocialFailureCodes.ModelFailed, result.ErrorCode);
        Assert.Contains("Post 2 breaks the posting rules", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_writer_failure_comes_back_with_its_code()
    {
        var source = ReadySource();
        var failed = Result<IReadOnlyList<ShortPostProposal>>.Failure("bad number", SocialFailureCodes.ModelFailed);
        var service = Service(DateTime.UtcNow, Result<ContentSource>.Success(source), new StubWriter(failed));

        var result = await service.GenerateAsync(source.TenantId, source.Id, 1, CancellationToken.None);

        Assert.Equal(SocialFailureCodes.ModelFailed, result.ErrorCode);
        Assert.Equal("bad number", result.Error);
    }

    // ----- The store's refusals, before it touches the database -----

    private static ContentSourceRepository NewStore() => new(
        new SocialDbContext(new DbContextOptionsBuilder<SocialDbContext>().UseNpgsql("Host=localhost;Database=never-opened").Options),
        new FakeTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero)));

    [Fact]
    public async Task Text_without_a_title_is_refused()
    {
        var result = await NewStore().CreateAsync(Guid.NewGuid(), new CreateContentSourceCommand { Url = "https://example.test/a", Text = "Body." });

        Assert.Equal(SocialFailureCodes.InvalidRequest, result.ErrorCode);
        Assert.Contains("needs a title", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Text_over_the_limit_is_refused_and_never_cut()
    {
        var result = await NewStore().CreateAsync(Guid.NewGuid(), new CreateContentSourceCommand
        {
            Url = "https://example.test/a",
            Title = "A",
            Text = new string('x', ContentSourceLimits.MaxTextCharacters + 1),
        });

        Assert.Equal(SocialFailureCodes.InvalidRequest, result.ErrorCode);
        Assert.Contains("Nothing was cut", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_title_over_the_limit_is_refused()
    {
        var result = await NewStore().CreateAsync(Guid.NewGuid(), new CreateContentSourceCommand
        {
            Url = "https://example.test/a",
            Title = new string('t', ContentSourceLimits.MaxTitleCharacters + 1),
        });

        Assert.Equal(SocialFailureCodes.InvalidRequest, result.ErrorCode);
    }

    // ----- The profile's refusals, before the database -----

    private static ContentProfileRepository NewProfileStore() => new(
        new SocialDbContext(new DbContextOptionsBuilder<SocialDbContext>().UseNpgsql("Host=localhost;Database=never-opened").Options),
        new FakeTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero)));

    private static SaveContentProfileCommand EmptyProfile() => new();

    [Fact]
    public async Task A_profile_field_over_the_limit_is_refused_by_name_and_never_cut()
    {
        var command = EmptyProfile();
        command.Offers = new string('o', ContentProfileLimits.MaxFieldCharacters + 1);

        var result = await NewProfileStore().SaveProfileAsync(Guid.NewGuid(), command);

        Assert.Equal(SocialFailureCodes.InvalidRequest, result.ErrorCode);
        Assert.Contains("'What you offer'", result.Error, StringComparison.Ordinal);
        Assert.Contains("Nothing was cut", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_profile_field_that_is_missing_is_refused_by_name()
    {
        var command = EmptyProfile();
        command.PreferredVoice = null!;

        var result = await NewProfileStore().SaveProfileAsync(Guid.NewGuid(), command);

        Assert.Equal(SocialFailureCodes.InvalidRequest, result.ErrorCode);
        Assert.Contains("'How it should sound'", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(121, "Do it.", "https://example.test/a", "label is longer")]
    [InlineData(5, "", "https://example.test/a", "needs a label and purpose")]
    [InlineData(5, "Do it.", "", "https address")]
    [InlineData(5, "Do it.", "http://example.test/a", "https address")]
    public async Task A_call_to_action_that_the_database_would_reject_is_refused_first(int labelLength, string purpose, string url, string expected)
    {
        var result = await NewProfileStore().CreateCtaAsync(Guid.NewGuid(), new CreateContentCallToActionCommand
        {
            Label = new string('l', labelLength),
            Purpose = purpose,
            TargetUrl = url,
        });

        Assert.Equal(SocialFailureCodes.InvalidRequest, result.ErrorCode);
        Assert.Contains(expected, result.Error, StringComparison.Ordinal);
    }
}
