using System.Net;
using System.Net.Http.Headers;
using GeekAPI.Services.Social.Media;
using GeekApplication.Models.Social;

namespace GeekBackend.Tests.Social;

/// <summary>
/// Fetching a picture or video from the address a person typed, so it can be uploaded to LinkedIn: https only, never an
/// address on a private or local network (literal or resolved), only the types LinkedIn takes, and the size capped while
/// reading. Every refusal says why.
/// </summary>
public class PublicMediaFetcherTests
{
    private static PublicMediaFetcher Fetcher(Func<HttpRequestMessage, HttpResponseMessage> respond, List<string>? seen = null) =>
        new(new HttpClient(new ScriptedModelHandler((request, _) =>
        {
            seen?.Add(request.RequestUri!.ToString());
            return respond(request);
        })));

    private static HttpResponseMessage File(byte[] bytes, string? type, bool sized = true)
    {
        HttpContent content = sized ? new ByteArrayContent(bytes) : new UnsizedContent(bytes);
        if (type is not null) content.Headers.ContentType = new MediaTypeHeaderValue(type);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    /// <summary>A body whose length is not known in advance, as a streamed answer's is.</summary>
    private sealed class UnsizedContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(bytes).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.1.1")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("::1")]
    [InlineData("::")]
    [InlineData("fc00::1")]
    [InlineData("fd12:3456::1")]
    [InlineData("fe80::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:10.0.0.1")]
    public void An_address_on_a_private_or_local_network_is_not_public(string address) =>
        Assert.False(PublicMediaFetcher.IsPublicAddress(IPAddress.Parse(address)));

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("151.101.1.69")]
    [InlineData("172.32.0.1")]
    [InlineData("2606:4700:4700::1111")]
    public void An_address_on_the_internet_is_public(string address) =>
        Assert.True(PublicMediaFetcher.IsPublicAddress(IPAddress.Parse(address)));

    [Theory]
    [InlineData("http://cdn.example.com/a.png")]
    [InlineData("ftp://cdn.example.com/a.png")]
    [InlineData("/a.png")]
    [InlineData("")]
    public async Task Only_an_absolute_https_address_is_fetched(string address)
    {
        var seen = new List<string>();
        var fetched = await Fetcher(_ => File(new byte[10], "image/png"), seen).FetchAsync(address, MediaRules.Picture, CancellationToken.None);

        Assert.Equal(SocialFailureCodes.InvalidRequest, fetched.ErrorCode);
        Assert.Empty(seen);
    }

    [Theory]
    [InlineData("https://127.0.0.1/a.png")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://[::1]/a.png")]
    public async Task A_private_address_written_as_a_number_is_refused_without_a_call(string address)
    {
        var seen = new List<string>();
        var fetched = await Fetcher(_ => File(new byte[10], "image/png"), seen).FetchAsync(address, MediaRules.Picture, CancellationToken.None);

        Assert.Equal(SocialFailureCodes.InvalidRequest, fetched.ErrorCode);
        Assert.Contains("private or local network", fetched.Error, StringComparison.Ordinal);
        Assert.Empty(seen);
    }

    [Fact]
    public async Task A_name_that_resolves_to_this_machine_is_refused_at_the_connection()
    {
        // The app's real handler: localhost resolves from the hosts file, so no network or server is needed.
        var fetcher = new PublicMediaFetcher(new HttpClient(PublicMediaFetcher.CreateHandler()));

        var fetched = await fetcher.FetchAsync("https://localhost:9/a.png", MediaRules.Picture, CancellationToken.None);

        Assert.Equal(SocialFailureCodes.InvalidRequest, fetched.ErrorCode);
        Assert.Contains("private or local network", fetched.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_posts_picture_or_video_is_at_most_4_MB_one_LinkedIn_video_part()
    {
        Assert.Equal(4_194_304, MediaRules.PostMaxBytes);
        Assert.Equal(MediaRules.PostMaxBytes, MediaRules.Picture.MaxBytes);
        Assert.Equal(MediaRules.PostMaxBytes, MediaRules.Video.MaxBytes);
    }

    [Fact]
    public void Media_is_held_in_memory_only_never_in_a_file()
    {
        var fields = typeof(MediaBytes).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);

        Assert.All(fields, f => Assert.True(f.FieldType == typeof(byte[]) || f.FieldType == typeof(string), $"{f.Name} is {f.FieldType.Name}"));
        Assert.DoesNotContain(typeof(PublicMediaFetcher).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic),
            f => typeof(Stream).IsAssignableFrom(f.FieldType));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_of_exactly_4_MB_is_taken_and_one_byte_more_is_refused(bool sized)
    {
        var exactly = await Fetcher(_ => File(new byte[MediaRules.PostMaxBytes], "image/jpeg", sized))
            .FetchAsync("https://cdn.example.com/a.jpg", MediaRules.Picture, CancellationToken.None);
        Assert.True(exactly.IsSuccess, exactly.Error);
        Assert.Equal(MediaRules.PostMaxBytes, exactly.Value!.Length);

        var over = await Fetcher(_ => File(new byte[MediaRules.PostMaxBytes + 1], "video/mp4", sized))
            .FetchAsync("https://cdn.example.com/a.mp4", MediaRules.Video, CancellationToken.None);
        Assert.Equal(SocialFailureCodes.InvalidRequest, over.ErrorCode);
        Assert.Contains("larger than 4 MB", over.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_picture_is_held_with_its_size_and_type_and_reads_back_whole_or_in_part()
    {
        var bytes = Enumerable.Range(0, 300).Select(i => (byte)i).ToArray();

        var fetched = await Fetcher(_ => File(bytes, "image/PNG")).FetchAsync("https://cdn.example.com/a.png", MediaRules.Picture, CancellationToken.None);

        Assert.True(fetched.IsSuccess, fetched.Error);
        var media = fetched.Value!;
        Assert.Equal(300, media.Length);
        Assert.Equal("image/png", media.ContentType);

        using (var all = new MemoryStream())
        {
            await media.OpenAll().CopyToAsync(all);
            Assert.Equal(bytes, all.ToArray());
        }

        using var part = new MemoryStream();
        await media.OpenRange(100, 199).CopyToAsync(part);
        Assert.Equal(bytes[100..200], part.ToArray());
    }

    [Theory]
    [InlineData("text/html")]
    [InlineData("image/webp")]
    [InlineData(null)]
    public async Task A_type_LinkedIn_does_not_take_is_refused_and_named(string? type)
    {
        var fetched = await Fetcher(_ => File(new byte[10], type)).FetchAsync("https://cdn.example.com/a", MediaRules.Picture, CancellationToken.None);

        Assert.Equal(SocialFailureCodes.InvalidRequest, fetched.ErrorCode);
        Assert.Contains(type ?? "no content type", fetched.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_picture_is_not_a_video()
    {
        var fetched = await Fetcher(_ => File(new byte[100_000], "image/png")).FetchAsync("https://cdn.example.com/a.png", MediaRules.Video, CancellationToken.None);

        Assert.Equal(SocialFailureCodes.InvalidRequest, fetched.ErrorCode);
        Assert.Contains("video/mp4", fetched.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_larger_than_the_limit_is_refused_whether_or_not_it_says_its_size(bool sized)
    {
        var small = new MediaRules("picture", new[] { "image/png" }, 1, 10);

        var fetched = await Fetcher(_ => File(new byte[20], "image/png", sized)).FetchAsync("https://cdn.example.com/a.png", small, CancellationToken.None);

        Assert.Equal(SocialFailureCodes.InvalidRequest, fetched.ErrorCode);
        Assert.Contains("larger than", fetched.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_video_smaller_than_LinkedIns_75_KB_is_refused()
    {
        var fetched = await Fetcher(_ => File(new byte[1_000], "video/mp4")).FetchAsync("https://cdn.example.com/a.mp4", MediaRules.Video, CancellationToken.None);

        Assert.Equal(SocialFailureCodes.InvalidRequest, fetched.ErrorCode);
        Assert.Contains("at least 76800 bytes", fetched.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_address_that_answers_an_error_has_nothing_to_upload()
    {
        var fetched = await Fetcher(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)).FetchAsync("https://cdn.example.com/a.png", MediaRules.Picture, CancellationToken.None);

        Assert.Equal(SocialFailureCodes.InvalidRequest, fetched.ErrorCode);
        Assert.Contains("HTTP 403", fetched.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_address_that_cannot_be_reached_is_said_plainly()
    {
        var fetched = await Fetcher(_ => throw new HttpRequestException("PRIVATE detail")).FetchAsync("https://cdn.example.com/a.png", MediaRules.Picture, CancellationToken.None);

        Assert.Equal(SocialFailureCodes.PlatformUnavailable, fetched.ErrorCode);
        Assert.DoesNotContain("PRIVATE", fetched.Error, StringComparison.Ordinal);
    }
}
