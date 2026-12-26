using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Social.Connector;
using GeekAPI.Services.Social.LinkedIn;
using GeekAPI.Services.Social.Media;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using Post = GeekApplication.Models.Publishing.Post;

namespace GeekAPI.Services.Publishing.Sending;

/// <summary>
/// What a LinkedIn post is made of, copied from GeekSocial's <c>LinkedInPublisher</c> (its author, its escaping of LinkedIn's little
/// text format and its post body) and nothing of its sending path: <c>POST /rest/posts</c> with the Page
/// (<c>urn:li:organization:{id}</c>) or the person (<c>urn:li:person:{id}</c>) as author, <c>visibility: PUBLIC</c>, the main feed and
/// <c>lifecycleState: PUBLISHED</c>. LinkedIn answers 201 with the post's URN in <c>x-restli-id</c>. One attempt.
/// <para>
/// A post's tags are written as LinkedIn's hashtag template, <c>{hashtag|\#|tag}</c>, at the end of the post (plan, "LinkedIn
/// hashtags"): little text reserves <c>#</c>, so a bare <c>#tag</c> is not a hashtag, and every reserved character in the post's own
/// text stays escaped. Its link, set by code on its draft, goes after its text and before its tags (plans/screens.md, Stage 2 item 4),
/// escaped as the text is, and LinkedIn shows it as a link.
/// </para>
/// </summary>
internal static class LinkedInPosting
{
    private const string OrganizationUrnPrefix = "urn:li:organization:";
    private const string PersonUrnPrefix = "urn:li:person:";

    /// <summary>The characters little text reserves in <c>commentary</c>; each is written with a backslash before it.</summary>
    private const string Reserved = @"|{}@[]()<>#\*_~";

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static bool IsLinkedIn(string accountPlatform) =>
        accountPlatform is SocialAccountPlatforms.LinkedInOrganization or SocialAccountPlatforms.LinkedInMember;

    /// <summary>The URN of the Page or person the post is by. A stored id that is not one sends nothing.</summary>
    public static Result<string> AuthorOf(SocialAccountTokens account) => account.Platform switch
    {
        SocialAccountPlatforms.LinkedInOrganization => long.TryParse(account.PlatformAccountId, NumberStyles.None, CultureInfo.InvariantCulture, out _)
            ? Result<string>.Success(OrganizationUrnPrefix + account.PlatformAccountId)
            : Result<string>.Failure("The stored LinkedIn Page id is not a LinkedIn organization id. Connect the Page again.", SocialFailureCodes.InvalidRequest),
        SocialAccountPlatforms.LinkedInMember => LinkedInMemberConnector.IsProfileId(account.PlatformAccountId)
            ? Result<string>.Success(PersonUrnPrefix + account.PlatformAccountId)
            : Result<string>.Failure("The stored LinkedIn profile id is not a LinkedIn person id. Connect the profile again.", SocialFailureCodes.InvalidRequest),
        _ => Result<string>.Failure($"A {account.Platform} account is not a LinkedIn Page or profile.", SocialFailureCodes.InvalidRequest),
    };

    /// <summary>Writes a backslash before each character little text reserves, so LinkedIn shows the text exactly as typed.</summary>
    public static string EscapeLittleText(string text)
    {
        var escaped = new StringBuilder(text.Length + 8);
        foreach (var character in text)
        {
            if (Reserved.Contains(character, StringComparison.Ordinal))
                escaped.Append('\\');
            escaped.Append(character);
        }

        return escaped.ToString();
    }

    /// <summary>One tag as LinkedIn's hashtag template. The tag is a plain word of letters and digits, so nothing in it needs escaping.</summary>
    public static string HashtagOf(string tag) => $"{{hashtag|\\#|{tag}}}";

    /// <summary>The post's tags: none when it has none, or its 3 to 5 plain words; anything else is refused with why.</summary>
    public static Result<IReadOnlyList<string>> TagsOf(JsonElement? hashtags)
    {
        if (hashtags is not { } tags || tags.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return Result<IReadOnlyList<string>>.Success([]);
        if (PostHashtags.Problem(tags) is { } problem)
            return Result<IReadOnlyList<string>>.Failure(problem, SocialFailureCodes.InvalidRequest);
        return Result<IReadOnlyList<string>>.Success(tags.EnumerateArray().Select(t => t.GetString()!).ToList());
    }

    /// <summary>The post's text, escaped, then its link on a line of its own when it has one, then its tags as hashtag templates.</summary>
    public static string Commentary(string text, IReadOnlyList<string> tags, string? link = null)
    {
        var parts = new List<string> { EscapeLittleText(text.Trim()) };
        if (!string.IsNullOrWhiteSpace(link)) parts.Add(EscapeLittleText(link.Trim()));
        if (tags.Count > 0) parts.Add(string.Join(' ', tags.Select(HashtagOf)));
        return string.Join("\n\n", parts);
    }

    /// <summary>
    /// The Posts API body: text alone, with one uploaded document (Documents API "Create Document content") and its title, or with one
    /// uploaded picture (Images API, a single-image post) and its alternative text.
    /// </summary>
    public static string Body(string author, string commentary, string? mediaUrn = null, string? documentTitle = null, string? altText = null) =>
        JsonSerializer.Serialize(new PostBody
        {
            Author = author,
            Commentary = commentary,
            Content = mediaUrn is null ? null : new PostContent { Media = new Media { Id = mediaUrn, Title = documentTitle, AltText = altText } },
        }, Json);

    /// <summary>
    /// Creates the post. LinkedIn's URN for it is the answer. A refusal LinkedIn's answer proves is a post that was not made; an answer
    /// that proves nothing (a timeout, a broken connection, a 5xx, a success without an id) may be a post that was.
    /// </summary>
    public static async Task<PublishOutcome> CreateAsync(LinkedInClient linkedIn, string body, SocialToken token, string what, CancellationToken ct)
    {
        var created = await linkedIn.CreateAsync("posts", body, token, ct).ConfigureAwait(false);
        if (created.IsSuccess)
            return PublishOutcome.Done(created.Value!);

        return created.ErrorCode == SocialFailureCodes.OutcomeUnknown
            ? PublishFailures.MaybeSent("LinkedIn", $"Sending the {what} to LinkedIn ended without a clear answer. {created.Error}")
            : PublishFailures.NotSent($"LinkedIn refused the {what}. {created.Error}");
    }

    private sealed class PostBody
    {
        [JsonPropertyName("author")] public required string Author { get; init; }
        [JsonPropertyName("commentary")] public required string Commentary { get; init; }
        [JsonPropertyName("visibility")] public string Visibility => "PUBLIC";
        [JsonPropertyName("distribution")] public Distribution Distribution { get; } = new();
        [JsonPropertyName("content")] public PostContent? Content { get; init; }
        [JsonPropertyName("lifecycleState")] public string LifecycleState => "PUBLISHED";
        [JsonPropertyName("isReshareDisabledByAuthor")] public bool IsReshareDisabledByAuthor => false;
    }

    private sealed class Distribution
    {
        [JsonPropertyName("feedDistribution")] public string FeedDistribution => "MAIN_FEED";
        [JsonPropertyName("targetEntities")] public string[] TargetEntities => [];
        [JsonPropertyName("thirdPartyDistributionChannels")] public string[] ThirdPartyDistributionChannels => [];
    }

    private sealed class PostContent
    {
        [JsonPropertyName("media")] public Media? Media { get; init; }
    }

    private sealed class Media
    {
        [JsonPropertyName("title")] public string? Title { get; init; }
        [JsonPropertyName("altText")] public string? AltText { get; init; }
        [JsonPropertyName("id")] public required string Id { get; init; }
    }
}

/// <summary>
/// An <c>authority_post</c> through a LinkedIn Page or profile: a text post with its link after its text and its tags (plan, Step 6:
/// "What can be published, and how"). The publisher is one for the app's life, as the scheduler is; each send takes the account's usable
/// token and LinkedIn's client from its own scope.
/// </summary>
public sealed class LinkedInPostPublisher(IServiceScopeFactory scopes) : IPostPublisher
{
    public bool Sends(string accountPlatform, string postType) =>
        LinkedInPosting.IsLinkedIn(accountPlatform) && postType == PostTypes.AuthorityPost;

    public bool NeedsPreparation => false;

    public Task<string> PrepareAsync(PostForSending post, CancellationToken ct) => PublishFailures.NotPrepared(post);

    public async Task<PublishOutcome> PublishAsync(PostForSending post, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(post.Post.BodyText)) return PublishFailures.NotSent("The post has no text.");
        var tags = LinkedInPosting.TagsOf(post.Post.Hashtags);
        if (!tags.IsSuccess) return PublishFailures.NotSent($"The post's hashtags cannot be sent: {tags.Error}");

        await using var scope = scopes.CreateAsyncScope();
        var usable = await scope.ServiceProvider.GetRequiredService<AccountTokenProvider>().GetAsync(post.Account.Id, ct).ConfigureAwait(false);
        if (!usable.IsSuccess) return PublishFailures.NotSent($"The LinkedIn account's sign-in could not be used: {usable.Error}");

        var author = LinkedInPosting.AuthorOf(usable.Value!.Account);
        if (!author.IsSuccess) return PublishFailures.NotSent(author.Error!);

        var link = UtmLinkBuilder.Build(post.Post.LinkUrl, post.Post.UtmParamsJson, post.Post.Platform, post.Post.DraftId);
        var body = LinkedInPosting.Body(author.Value!, LinkedInPosting.Commentary(post.Post.BodyText, tags.Value!, link));
        var created = await LinkedInPosting.CreateAsync(scope.ServiceProvider.GetRequiredService<LinkedInClient>(), body, usable.Value.AccessToken, "post", ct)
            .ConfigureAwait(false);
        return created.Published && created.PlatformPostId is { } postUrn
            ? await FirstCommentChainer.ChainLinkedInAsync(scope.ServiceProvider, post.Post, postUrn, author.Value!, usable.Value.AccessToken, ct).ConfigureAwait(false)
            : created;
    }
}

/// <summary>
/// A <c>graphic</c> through a LinkedIn Page or profile (plans/screens.md, Stage 2 item 6): the JPEG the post names (<c>media_id</c>),
/// drawn once at planner insertion and staged on the media server, is fetched from it through its signed address
/// (<see cref="IVpsMediaClient.FetchAsync"/>), and exactly those bytes are uploaded through LinkedIn's Images API
/// (<see cref="LinkedInMediaUploader"/>, GeekSocial's, re-used in place); then a single-image post names the picture, with the caption as
/// its commentary and the link after it. Nothing is drawn here, and nothing is posted unless the upload finished.
/// </summary>
/// <remarks>Not proven against LinkedIn: that the Page's Community Management access includes the Images API is settled by the first graphic.</remarks>
public sealed class LinkedInGraphicPublisher(IServiceScopeFactory scopes) : IPostPublisher
{
    public bool Sends(string accountPlatform, string postType) =>
        LinkedInPosting.IsLinkedIn(accountPlatform) && postType == PostTypes.Graphic;

    public bool NeedsPreparation => false;

    public Task<string> PrepareAsync(PostForSending post, CancellationToken ct) => PublishFailures.NotPrepared(post);

    public async Task<PublishOutcome> PublishAsync(PostForSending post, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(post.Post.BodyText)) return PublishFailures.NotSent("The graphic has no caption.");
        if (post.Post.MediaId is not { } mediaId) return PublishFailures.NotSent("The graphic names no file on the media server.");

        await using var scope = scopes.CreateAsyncScope();
        var jpeg = await scope.ServiceProvider.GetRequiredService<IVpsMediaClient>()
            .FetchAsync(post.Post.WorkspaceId, mediaId, MediaUploadToken.MaxBytesFor(MediaFileKinds.Image), ct).ConfigureAwait(false);
        if (!jpeg.IsSuccess) return PublishFailures.NotSent($"The graphic could not be fetched from the media server: {jpeg.Error}");

        var usable = await scope.ServiceProvider.GetRequiredService<AccountTokenProvider>().GetAsync(post.Account.Id, ct).ConfigureAwait(false);
        if (!usable.IsSuccess) return PublishFailures.NotSent($"The LinkedIn account's sign-in could not be used: {usable.Error}");

        var author = LinkedInPosting.AuthorOf(usable.Value!.Account);
        if (!author.IsSuccess) return PublishFailures.NotSent(author.Error!);

        var uploaded = await scope.ServiceProvider.GetRequiredService<LinkedInMediaUploader>()
            .UploadImageAsync(author.Value!, new MediaBytes(jpeg.Value!, RunGraphics.ContentType), usable.Value.AccessToken, ct).ConfigureAwait(false);
        if (!uploaded.IsSuccess) return PublishFailures.NotSent(uploaded.Error!);

        var link = UtmLinkBuilder.Build(post.Post.LinkUrl, post.Post.UtmParamsJson, post.Post.Platform, post.Post.DraftId);
        var body = LinkedInPosting.Body(author.Value!, LinkedInPosting.Commentary(post.Post.BodyText, [], link), uploaded.Value!,
            altText: string.IsNullOrWhiteSpace(post.Post.Title) ? null : post.Post.Title.Trim());
        var created = await LinkedInPosting.CreateAsync(scope.ServiceProvider.GetRequiredService<LinkedInClient>(), body, usable.Value.AccessToken, "graphic", ct)
            .ConfigureAwait(false);
        return created.Published && created.PlatformPostId is { } postUrn
            ? await FirstCommentChainer.ChainLinkedInAsync(scope.ServiceProvider, post.Post, postUrn, author.Value!, usable.Value.AccessToken, ct).ConfigureAwait(false)
            : created;
    }
}

/// <summary>
/// A <c>carousel_pdf</c> through a LinkedIn Page or profile (plan, Step 6): the PDF is the file the post names (<c>media_id</c>), drawn
/// once when its draft was made or its slides edited and staged on the media server (Geek-Social-v2/plans/media-library.md, 1b). It is
/// fetched from the media server through its signed address (<see cref="IVpsMediaClient.FetchAsync"/>), and exactly those bytes are uploaded
/// through LinkedIn's Documents API (<see cref="LinkedInDocumentUploader"/>) and posted with the document and its title. The post's own
/// text is its commentary. Nothing is drawn here: a post with no PDF, or a PDF that cannot be fetched, fails the send with the reason.
/// Nothing is posted unless the upload finished.
/// </summary>
/// <remarks>
/// Not proven against LinkedIn: LinkedIn's Documents page names no wait between the upload and the post, so the post is sent right after
/// the upload and LinkedIn's answer is reported as it is (a document still processing, if LinkedIn refuses one, is a refusal in its words).
/// That the app's Community Management access includes the Documents API is settled by the first carousel (plan, "Risks").
/// </remarks>
public sealed class LinkedInCarouselPublisher(IServiceScopeFactory scopes) : IPostPublisher
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public bool Sends(string accountPlatform, string postType) =>
        LinkedInPosting.IsLinkedIn(accountPlatform) && postType == PostTypes.CarouselPdf;

    public bool NeedsPreparation => false;

    public Task<string> PrepareAsync(PostForSending post, CancellationToken ct) => PublishFailures.NotPrepared(post);

    public async Task<PublishOutcome> PublishAsync(PostForSending post, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(post.Post.BodyText)) return PublishFailures.NotSent("The carousel has no text to post with it.");
        if (post.Post.MediaId is not { } mediaId)
            return PublishFailures.NotSent("The carousel names no PDF on the media server. Edit its draft's slides to draw one, then schedule it again.");
        var title = TitleOf(post.Post);
        if (title.Failure is { } untitled) return untitled;

        await using var scope = scopes.CreateAsyncScope();
        var pdf = await scope.ServiceProvider.GetRequiredService<IVpsMediaClient>().FetchAsync(post.Post.WorkspaceId, mediaId, CarouselPdfs.MaxBytes, ct)
            .ConfigureAwait(false);
        if (!pdf.IsSuccess) return PublishFailures.NotSent($"The carousel's PDF could not be fetched from the media server: {pdf.Error}");

        var usable = await scope.ServiceProvider.GetRequiredService<AccountTokenProvider>().GetAsync(post.Account.Id, ct).ConfigureAwait(false);
        if (!usable.IsSuccess) return PublishFailures.NotSent($"The LinkedIn account's sign-in could not be used: {usable.Error}");

        var author = LinkedInPosting.AuthorOf(usable.Value!.Account);
        if (!author.IsSuccess) return PublishFailures.NotSent(author.Error!);

        var uploaded = await scope.ServiceProvider.GetRequiredService<LinkedInDocumentUploader>()
            .UploadAsync(author.Value!, pdf.Value!, usable.Value.AccessToken, ct).ConfigureAwait(false);
        if (!uploaded.IsSuccess) return PublishFailures.NotSent(uploaded.Error!);

        var link = UtmLinkBuilder.Build(post.Post.LinkUrl, post.Post.UtmParamsJson, post.Post.Platform, post.Post.DraftId);
        var body = LinkedInPosting.Body(author.Value!, LinkedInPosting.Commentary(post.Post.BodyText, [], link), uploaded.Value!, title.Title!);
        var created = await LinkedInPosting.CreateAsync(scope.ServiceProvider.GetRequiredService<LinkedInClient>(), body, usable.Value.AccessToken, "carousel", ct)
            .ConfigureAwait(false);
        return created.Published && created.PlatformPostId is { } postUrn
            ? await FirstCommentChainer.ChainLinkedInAsync(scope.ServiceProvider, post.Post, postUrn, author.Value!, usable.Value.AccessToken, ct).ConfigureAwait(false)
            : created;
    }

    private sealed record DocumentTitle(string? Title, PublishOutcome? Failure);

    /// <summary>
    /// The document's title on LinkedIn: the post's title, or, with none, its first slide's heading, as the PDF was drawn with. Slides
    /// that do not read fail the send in words: nothing was sent.
    /// </summary>
    private static DocumentTitle TitleOf(Post post)
    {
        if (!string.IsNullOrWhiteSpace(post.Title)) return new DocumentTitle(post.Title.Trim(), null);
        if (post.CarouselSlides is not { ValueKind: JsonValueKind.Array } stored)
            return new DocumentTitle(null, PublishFailures.NotSent("The carousel has no slides."));

        List<CarouselSlide> slides;
        try
        {
            slides = stored.Deserialize<List<CarouselSlide>>(Web) ?? [];
        }
        catch (JsonException ex)
        {
            return new DocumentTitle(null, PublishFailures.NotSent($"The carousel's slides do not read as slides ({ex.Message})."));
        }

        return slides.Count == 0 || string.IsNullOrWhiteSpace(slides[0].Heading)
            ? new DocumentTitle(null, PublishFailures.NotSent("The carousel has no title and no first slide to take one from."))
            : new DocumentTitle(slides[0].Heading.Trim(), null);
    }
}

/// <summary>
/// Puts a PDF on LinkedIn so a post can carry it, as LinkedIn's Documents API page describes (read 2026-12-02), in the shape GeekSocial's
/// <c>LinkedInMediaUploader</c> uploads a picture: <c>POST /rest/documents?action=initializeUpload</c> with the Page or person as owner,
/// then the bytes PUT to the answer's <c>uploadUrl</c> with the token (the page's own sample sends it); the answer's <c>document</c> URN is
/// what the post names. Nothing people see is made here, so any failure means no post was made. The token goes only to an upload address
/// on linkedin.com, and upload addresses are never logged (this client's loggers are removed at its registration). LinkedIn takes a PDF
/// of up to 100 MB and 300 pages; a carousel is a few pages.
/// </summary>
public sealed class LinkedInDocumentUploader(LinkedInClient api, HttpClient uploads)
{
    /// <summary>How long the PUT of one PDF may take. A carousel's PDF is a few hundred kilobytes.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    private const string DocumentUrnPrefix = "urn:li:document:";

    /// <summary>Uploads <paramref name="pdf"/> owned by <paramref name="ownerUrn"/>. Success carries its <c>urn:li:document:</c> URN.</summary>
    public async Task<Result<string>> UploadAsync(string ownerUrn, byte[] pdf, SocialToken token, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new { initializeUploadRequest = new { owner = ownerUrn } });
        var started = await api.ActionAsync("documents?action=initializeUpload", body, token, ct).ConfigureAwait(false);
        if (!started.IsSuccess)
            return Result<string>.Failure($"LinkedIn did not start the carousel's upload. {started.Error}", started.ErrorCode!);

        if (started.Value is not { ValueKind: JsonValueKind.Object } root
            || !root.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Object
            || PlatformAnswers.StringOf(value, "uploadUrl") is not { } address
            || PlatformAnswers.StringOf(value, "document") is not { } document
            || !document.StartsWith(DocumentUrnPrefix, StringComparison.Ordinal))
            return Result<string>.Failure("LinkedIn's answer to the carousel's upload named no upload address or document.", SocialFailureCodes.PlatformRejected);

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uploadUrl) || !IsLinkedInHttps(uploadUrl))
            return Result<string>.Failure(
                "LinkedIn's answer named an upload address that is not on linkedin.com, so the carousel and the sign-in were not sent to it.",
                SocialFailureCodes.PlatformRejected);

        using var request = new HttpRequestMessage(HttpMethod.Put, uploadUrl) { Content = new ByteArrayContent(pdf) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Reveal());

        HttpResponseMessage response;
        try
        {
            response = await uploads.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return Result<string>.Failure("LinkedIn could not be reached to upload the carousel.", SocialFailureCodes.PlatformUnavailable);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result<string>.Failure("LinkedIn did not answer in time while the carousel was uploading.", SocialFailureCodes.PlatformUnavailable);
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
                return Result<string>.Success(document);
            return Result<string>.Failure(
                $"LinkedIn refused the carousel's PDF (HTTP {(int)response.StatusCode}).",
                response.StatusCode >= HttpStatusCode.InternalServerError ? SocialFailureCodes.PlatformUnavailable : SocialFailureCodes.PlatformRejected);
        }
    }

    /// <summary>True for an https address on linkedin.com or one of its subdomains: the only hosts the sign-in is sent to.</summary>
    private static bool IsLinkedInHttps(Uri address) =>
        address.Scheme == Uri.UriSchemeHttps
        && (address.IdnHost.Equals("linkedin.com", StringComparison.OrdinalIgnoreCase)
            || address.IdnHost.EndsWith(".linkedin.com", StringComparison.OrdinalIgnoreCase));
}
