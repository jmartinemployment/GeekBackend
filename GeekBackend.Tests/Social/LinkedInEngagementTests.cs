using System.Net;
using System.Text.Json;
using GeekAPI.Services.Social.LinkedIn;
using GeekAPI.Services.Social.Listener;
using GeekAPI.Services.Social.Sending;
using GeekApplication.Models.Social;

namespace GeekBackend.Tests.Social;

/// <summary>
/// Comments on a LinkedIn company Page, against the Comments and Reactions API pages as read on 2026-11-29: reading a
/// post's comments (keyed by commentUrn, paged only when LinkedIn says so), replying as the Page under the answered
/// comment, reacting to a comment or post, and LinkedIn webhooks refused in words because none is taken.
/// </summary>
public class LinkedInEngagementTests
{
    private const string Post = "urn:li:share:6844785523593134080";
    private const string Comment = "urn:li:comment:(urn:li:activity:6844785523593134080,6845123456789012345)";
    private static readonly SocialToken Token = new("PRIVATE-LI-TOKEN");
    private static readonly SocialAccount Page = new() { Platform = SocialPlatforms.LinkedInOrganization, PlatformAccountId = "111" };

    private static (LinkedInClient Client, List<(HttpRequestMessage Request, string? Body)> Calls) Client(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var calls = new List<(HttpRequestMessage, string?)>();
        var http = new HttpClient(new ScriptedModelHandler((request, body) =>
        {
            calls.Add((request, body));
            return respond(request);
        })) { BaseAddress = new Uri("https://api.linkedin.com/") };
        return (new LinkedInClient(http), calls);
    }

    private static string Element(string urn, string? text = "Do you open Saturdays?", string? parent = null) => JsonSerializer.Serialize(new
    {
        id = urn.Split(',')[^1].TrimEnd(')'),
        commentUrn = urn,
        actor = "urn:li:person:A8xe03Qt10",
        created = new { actor = "urn:li:person:A8xe03Qt10", time = 1764420000000L },
        message = text is null ? null : new { text, attributes = Array.Empty<object>() },
        parentComment = parent,
        @object = "urn:li:activity:6844785523593134080",
    });

    // --- Reading ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_posts_comments_are_read_with_the_token_and_each_becomes_a_comment_keyed_by_its_URN()
    {
        var reply = "urn:li:comment:(urn:li:activity:6844785523593134080,6845999999999999999)";
        var (client, calls) = Client(_ => ScriptedModelHandler.Json(HttpStatusCode.OK, $$$"""{"elements":[{{{Element(Comment)}}},{{{Element(reply, "Yes, 9 to 1.", Comment)}}}]}"""));

        var read = await new LinkedInEngagementReader(client).ListCommentsAsync(Page, Token, Post, null);

        Assert.True(read.IsSuccess, read.Error);
        var (request, _) = Assert.Single(calls);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal($"https://api.linkedin.com/rest/socialActions/{Post}/comments", request.RequestUri!.OriginalString);
        Assert.Equal("Bearer PRIVATE-LI-TOKEN", request.Headers.Authorization!.ToString());
        Assert.Equal(LinkedInClient.ApiVersion, request.Headers.GetValues("Linkedin-Version").Single());

        Assert.Equal(2, read.Value!.Comments.Count);
        var first = read.Value.Comments[0];
        Assert.Equal(Comment, first.PlatformCommentId);
        Assert.Null(first.ParentPlatformCommentId);
        Assert.Equal("urn:li:person:A8xe03Qt10", first.AuthorPlatformId);
        Assert.Null(first.AuthorDisplayName);
        Assert.Equal("Do you open Saturdays?", first.Text);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1764420000000L).UtcDateTime, first.CreatedAt);
        Assert.Equal(Comment, read.Value.Comments[1].ParentPlatformCommentId);
        Assert.Null(read.Value.NextCursor);
    }

    [Fact]
    public async Task A_page_LinkedIn_says_is_not_the_last_is_continued_from_where_it_ends()
    {
        var (client, calls) = Client(request => request.RequestUri!.Query.Contains("start=1", StringComparison.Ordinal)
            ? ScriptedModelHandler.Json(HttpStatusCode.OK, $$$"""{"elements":[{{{Element(Comment.Replace("345)", "346)", StringComparison.Ordinal))}}}],"paging":{"start":1,"count":1,"total":2}}""")
            : ScriptedModelHandler.Json(HttpStatusCode.OK, $$$"""{"elements":[{{{Element(Comment)}}}],"paging":{"start":0,"count":1,"total":2}}"""));
        var reader = new LinkedInEngagementReader(client);

        var first = await reader.ListCommentsAsync(Page, Token, Post, null);
        var second = await reader.ListCommentsAsync(Page, Token, Post, first.Value!.NextCursor);

        Assert.Equal("1,1", first.Value.NextCursor);
        Assert.EndsWith("/comments?start=1&count=1", calls[1].Request.RequestUri!.OriginalString, StringComparison.Ordinal);
        Assert.Single(second.Value!.Comments);
        Assert.Null(second.Value.NextCursor);
    }

    [Fact]
    public async Task A_comment_without_text_is_kept_with_empty_text()
    {
        var (client, _) = Client(_ => ScriptedModelHandler.Json(HttpStatusCode.OK, $$$"""{"elements":[{{{Element(Comment, text: null)}}}]}"""));

        var read = await new LinkedInEngagementReader(client).ListCommentsAsync(Page, Token, Post, null);

        Assert.Equal(string.Empty, Assert.Single(read.Value!.Comments).Text);
    }

    [Theory]
    [InlineData("""{"elements":[{"commentUrn":"urn:li:comment:(urn:li:activity:1,2)"}]}""")]
    [InlineData("""{"elements":[{"created":{"time":1764420000000},"commentUrn":"not-a-urn"}]}""")]
    [InlineData("""{"comments":[]}""")]
    public async Task An_answer_without_a_comment_URN_a_time_or_a_list_is_refused(string answer)
    {
        var (client, _) = Client(_ => ScriptedModelHandler.Json(HttpStatusCode.OK, answer));

        var read = await new LinkedInEngagementReader(client).ListCommentsAsync(Page, Token, Post, null);

        Assert.Equal(SocialFailureCodes.PlatformRejected, read.ErrorCode);
    }

    [Theory]
    [InlineData("12345")]
    [InlineData("urn:li:share:12/../../me")]
    [InlineData("urn:li:activity:123")]
    public async Task A_stored_post_id_that_is_not_a_LinkedIn_post_URN_is_not_read(string postId)
    {
        var (client, calls) = Client(_ => throw new InvalidOperationException("must not call"));

        var read = await new LinkedInEngagementReader(client).ListCommentsAsync(Page, Token, postId, null);

        Assert.Equal(SocialFailureCodes.InvalidRequest, read.ErrorCode);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task A_refused_read_names_the_status_and_never_LinkedIns_text()
    {
        var (client, _) = Client(_ => ScriptedModelHandler.Json(HttpStatusCode.Forbidden, """{"message":"PRIVATE member detail","status":403}"""));

        var read = await new LinkedInEngagementReader(client).ListCommentsAsync(Page, Token, Post, null);

        Assert.Equal(SocialFailureCodes.Forbidden, read.ErrorCode);
        Assert.DoesNotContain("PRIVATE", read.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void LinkedIn_webhooks_are_refused_in_words_because_none_is_taken()
    {
        var (client, _) = Client(_ => throw new InvalidOperationException("must not call"));
        var reader = new LinkedInEngagementReader(client);

        var handshake = reader.AnswerHandshake(new SocialHandshakeRequest());
        var delivery = reader.ParseWebhook(new SocialWebhookRequest());

        Assert.Equal(SocialFailureCodes.NotSupported, handshake.ErrorCode);
        Assert.Equal(SocialFailureCodes.NotSupported, delivery.ErrorCode);
        Assert.Contains("Resync comments", delivery.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_resynced_LinkedIn_comment_is_keyed_as_the_reader_keys_it()
    {
        Assert.Equal(
            LinkedInEngagementReader.CreatedCommentEventId(Comment),
            SocialResync.CreatedEventId(SocialPlatforms.LinkedInOrganization, Comment));
        Assert.StartsWith("li:comment:", SocialResync.CreatedEventId(SocialPlatforms.LinkedInOrganization, Comment), StringComparison.Ordinal);
    }

    // --- Replying --------------------------------------------------------------------------------------------------

    private static HttpResponseMessage CreatedComment()
    {
        var created = new HttpResponseMessage(HttpStatusCode.Created);
        created.Headers.Add("x-restli-id", "6643206422739898368");
        return created;
    }

    [Fact]
    public async Task A_reply_is_one_comment_by_the_Page_under_the_answered_comment_and_its_id_is_returned()
    {
        var (client, calls) = Client(_ => CreatedComment());

        var replied = await new LinkedInEngagementWriter(client).ReplyAsync(Page, Token,
            new SocialReplyRequest { PlatformPostId = Post, ParentPlatformCommentId = Comment, Text = "  Yes, 9 to 1 #open  " });

        Assert.True(replied.IsSuccess, replied.Error);
        Assert.Equal("6643206422739898368", replied.Value!.PlatformCommentId);
        var (request, body) = Assert.Single(calls);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal($"https://api.linkedin.com/rest/socialActions/{Comment}/comments", request.RequestUri!.OriginalString);
        var root = JsonDocument.Parse(body!).RootElement;
        Assert.Equal("urn:li:organization:111", root.GetProperty("actor").GetString());
        Assert.Equal(Post, root.GetProperty("object").GetString());
        Assert.Equal(Comment, root.GetProperty("parentComment").GetString());
        Assert.Equal("Yes, 9 to 1 #open", root.GetProperty("message").GetProperty("text").GetString());
    }

    [Theory]
    [InlineData(Post, "6845123456789012345")]
    [InlineData(Post, "urn:li:comment:(urn:li:activity:1,2)/../x")]
    [InlineData("urn:li:activity:1", Comment)]
    public async Task A_reply_that_does_not_name_a_post_URN_and_a_comment_URN_sends_nothing(string post, string parent)
    {
        var (client, calls) = Client(_ => throw new InvalidOperationException("must not call"));

        var replied = await new LinkedInEngagementWriter(client).ReplyAsync(Page, Token,
            new SocialReplyRequest { PlatformPostId = post, ParentPlatformCommentId = parent, Text = "Thanks!" });

        Assert.Equal(SocialFailureCodes.InvalidRequest, replied.ErrorCode);
        Assert.Empty(calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, SocialFailureCodes.PlatformRejected)]
    [InlineData(HttpStatusCode.TooManyRequests, SocialFailureCodes.RateLimited)]
    [InlineData(HttpStatusCode.BadGateway, SocialFailureCodes.OutcomeUnknown)]
    public async Task A_reply_LinkedIn_did_not_take_is_reported_once(HttpStatusCode status, string code)
    {
        var (client, calls) = Client(_ => ScriptedModelHandler.Json(status, """{"message":"PRIVATE"}"""));

        var replied = await new LinkedInEngagementWriter(client).ReplyAsync(Page, Token,
            new SocialReplyRequest { PlatformPostId = Post, ParentPlatformCommentId = Comment, Text = "Thanks!" });

        Assert.Equal(code, replied.ErrorCode);
        Assert.DoesNotContain("PRIVATE", replied.Error, StringComparison.Ordinal);
        Assert.Single(calls);
    }

    [Fact]
    public async Task A_reply_LinkedIn_accepted_without_an_id_may_be_live()
    {
        var (client, _) = Client(_ => new HttpResponseMessage(HttpStatusCode.Created));

        var replied = await new LinkedInEngagementWriter(client).ReplyAsync(Page, Token,
            new SocialReplyRequest { PlatformPostId = Post, ParentPlatformCommentId = Comment, Text = "Thanks!" });

        Assert.Equal(SocialFailureCodes.OutcomeUnknown, replied.ErrorCode);
    }

    // --- Reacting --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_reaction_is_sent_as_the_Page_on_the_comment_and_its_id_is_read_from_the_body()
    {
        var reactionId = $"urn:li:reaction:(urn:li:organization:111,{Comment})";
        var (client, calls) = Client(_ => ScriptedModelHandler.Json(HttpStatusCode.Created, JsonSerializer.Serialize(new { id = reactionId, reactionType = "PRAISE" })));

        var reacted = await new LinkedInEngagementWriter(client).ReactAsync(Page, Token,
            new SocialReactionRequest { TargetKind = SocialTargetKinds.Comment, PlatformTargetId = Comment, ReactionType = SocialReactionTypes.Praise });

        Assert.True(reacted.IsSuccess, reacted.Error);
        Assert.Equal(reactionId, reacted.Value!.PlatformReactionId);
        var (request, body) = Assert.Single(calls);
        Assert.Equal("https://api.linkedin.com/rest/reactions?actor=urn%3Ali%3Aorganization%3A111", request.RequestUri!.OriginalString);
        var root = JsonDocument.Parse(body!).RootElement;
        Assert.Equal(Comment, root.GetProperty("root").GetString());
        Assert.Equal("PRAISE", root.GetProperty("reactionType").GetString());
    }

    [Fact]
    public async Task A_reaction_LinkedIn_does_not_take_or_on_the_wrong_kind_of_target_sends_nothing()
    {
        var (client, calls) = Client(_ => throw new InvalidOperationException("must not call"));
        var writer = new LinkedInEngagementWriter(client);

        var maybe = await writer.ReactAsync(Page, Token,
            new SocialReactionRequest { TargetKind = SocialTargetKinds.Comment, PlatformTargetId = Comment, ReactionType = "MAYBE" });
        var postAsComment = await writer.ReactAsync(Page, Token,
            new SocialReactionRequest { TargetKind = SocialTargetKinds.Comment, PlatformTargetId = Post, ReactionType = SocialReactionTypes.Like });

        Assert.Equal(SocialFailureCodes.NotSupported, maybe.ErrorCode);
        Assert.Equal(SocialFailureCodes.InvalidRequest, postAsComment.ErrorCode);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Another_platforms_account_or_a_stored_id_that_is_not_an_organization_id_sends_nothing()
    {
        var (client, calls) = Client(_ => throw new InvalidOperationException("must not call"));
        var writer = new LinkedInEngagementWriter(client);
        var reply = new SocialReplyRequest { PlatformPostId = Post, ParentPlatformCommentId = Comment, Text = "Thanks!" };

        var facebook = await writer.ReplyAsync(new SocialAccount { Platform = SocialPlatforms.Facebook, PlatformAccountId = "111" }, Token, reply);
        var notNumeric = await writer.ReplyAsync(new SocialAccount { Platform = SocialPlatforms.LinkedInOrganization, PlatformAccountId = "urn:li:organization:111" }, Token, reply);

        Assert.Equal(SocialFailureCodes.InvalidRequest, facebook.ErrorCode);
        Assert.Equal(SocialFailureCodes.InvalidRequest, notNumeric.ErrorCode);
        Assert.Empty(calls);
    }
}
