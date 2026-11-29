using System.Text;
using GeekAPI.Services.Social.Media;
using GeekApplication.Models.Social;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace GeekBackend.Tests.Social;

/// <summary>
/// Files sent from the person's computer in pieces: checked before anything is kept, written only where the last piece
/// ended, readable to post only when whole and only by the tenant that sent them, and deleted an hour after the upload
/// started, posted or not.
/// </summary>
public sealed class SocialUploadsTests : IDisposable
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid OtherTenant = Guid.NewGuid();
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "geeksocial-uploads-tests-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 29, 18, 0, 0, TimeSpan.Zero));
    private readonly SocialUploads _uploads;

    public SocialUploadsTests() => _uploads = new SocialUploads(_clock, NullLogger<SocialUploads>.Instance, _folder);

    public void Dispose()
    {
        _uploads.Dispose();
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    /// <summary>A PNG's signature followed by readable bytes, <paramref name="length"/> in all.</summary>
    private static byte[] Png(int length)
    {
        var bytes = new byte[length];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(bytes, 0);
        for (var i = 8; i < length; i++)
            bytes[i] = (byte)('a' + i % 26);
        return bytes;
    }

    private static Stream Piece(byte[] bytes, int start, int count) => new MemoryStream(bytes, start, count, writable: false);

    private async Task<Guid> SendWhole(byte[] bytes, string type = "image/png", string kind = "picture")
    {
        var started = _uploads.Start(Tenant, kind, type, bytes.Length);
        Assert.True(started.IsSuccess, started.Error);
        var id = started.Value!.UploadId;
        for (var at = 0; at < bytes.Length; at += 1000)
        {
            var sent = await _uploads.AppendAsync(Tenant, id, at, Piece(bytes, at, Math.Min(1000, bytes.Length - at)), CancellationToken.None);
            Assert.True(sent.IsSuccess, sent.Error);
        }

        return id;
    }

    [Fact]
    public async Task A_file_sent_in_pieces_is_read_back_whole_with_its_type_and_says_when_it_is_deleted()
    {
        var bytes = Png(2_500);

        var started = _uploads.Start(Tenant, "picture", "image/png", bytes.Length);
        var id = started.Value!.UploadId;
        var first = await _uploads.AppendAsync(Tenant, id, 0, Piece(bytes, 0, 1000), CancellationToken.None);
        var second = await _uploads.AppendAsync(Tenant, id, 1000, Piece(bytes, 1000, 1500), CancellationToken.None);

        Assert.Equal(_clock.GetUtcNow() + TimeSpan.FromHours(1), started.Value.ExpiresAt);
        Assert.Equal(SocialUploads.MaxPartBytes, started.Value.MaxPartBytes);
        Assert.Equal(new SocialUploadProgress(id, 1000, 2_500, false), first.Value);
        Assert.Equal(new SocialUploadProgress(id, 2_500, 2_500, true), second.Value);

        var opened = _uploads.Open(Tenant, id, MediaRules.Picture);
        Assert.True(opened.IsSuccess, opened.Error);
        await using var media = opened.Value!;
        Assert.Equal("image/png", media.ContentType);
        Assert.Equal(2_500, media.Length);
        using var copy = new MemoryStream();
        await media.OpenAll().CopyToAsync(copy);
        Assert.Equal(bytes, copy.ToArray());
    }

    [Fact]
    public async Task Posting_does_not_delete_the_file_so_a_failed_post_can_be_tried_again_within_the_hour()
    {
        var id = await SendWhole(Png(1_200));

        var posted = _uploads.Open(Tenant, id, MediaRules.Picture);
        await posted.Value!.DisposeAsync();
        var again = _uploads.Open(Tenant, id, MediaRules.Picture);

        Assert.True(again.IsSuccess, again.Error);
        await again.Value!.DisposeAsync();
    }

    [Fact]
    public async Task An_hour_after_the_upload_started_the_file_is_deleted_whether_it_was_posted_or_not()
    {
        var id = await SendWhole(Png(1_200));
        Assert.Single(Directory.GetFiles(_folder));

        _clock.Advance(TimeSpan.FromMinutes(59));
        var kept = _uploads.Open(Tenant, id, MediaRules.Picture);
        Assert.True(kept.IsSuccess, kept.Error);
        await kept.Value!.DisposeAsync();

        _clock.Advance(TimeSpan.FromMinutes(1));

        Assert.Empty(Directory.GetFiles(_folder));
        var gone = _uploads.Open(Tenant, id, MediaRules.Picture);
        Assert.Equal(SocialFailureCodes.NotFound, gone.ErrorCode);
        Assert.Contains("an hour", gone.Error, StringComparison.Ordinal);
        Assert.Equal(0, _uploads.Count);
    }

    [Fact]
    public async Task Another_tenants_upload_answers_as_one_that_does_not_exist()
    {
        var bytes = Png(1_200);
        var id = _uploads.Start(Tenant, "picture", "image/png", bytes.Length).Value!.UploadId;

        var append = await _uploads.AppendAsync(OtherTenant, id, 0, Piece(bytes, 0, 1_200), CancellationToken.None);
        await _uploads.AppendAsync(Tenant, id, 0, Piece(bytes, 0, 1_200), CancellationToken.None);
        var open = _uploads.Open(OtherTenant, id, MediaRules.Picture);
        var nowhere = _uploads.Open(Tenant, Guid.NewGuid(), MediaRules.Picture);

        Assert.Equal(SocialFailureCodes.NotFound, append.ErrorCode);
        Assert.Equal(SocialFailureCodes.NotFound, open.ErrorCode);
        Assert.Equal(nowhere.Error, open.Error);
    }

    [Fact]
    public async Task A_piece_that_does_not_start_where_the_last_ended_is_refused_and_nothing_is_written()
    {
        var bytes = Png(2_000);
        var id = _uploads.Start(Tenant, "picture", "image/png", bytes.Length).Value!.UploadId;
        await _uploads.AppendAsync(Tenant, id, 0, Piece(bytes, 0, 1000), CancellationToken.None);

        var skipped = await _uploads.AppendAsync(Tenant, id, 1500, Piece(bytes, 1500, 500), CancellationToken.None);
        var repeated = await _uploads.AppendAsync(Tenant, id, 0, Piece(bytes, 0, 1000), CancellationToken.None);

        Assert.Equal(SocialFailureCodes.Conflict, skipped.ErrorCode);
        Assert.Contains("byte 1000", skipped.Error, StringComparison.Ordinal);
        Assert.Equal(SocialFailureCodes.Conflict, repeated.ErrorCode);
        Assert.Equal(1000, new FileInfo(Directory.GetFiles(_folder).Single()).Length);
    }

    [Fact]
    public async Task A_file_is_not_posted_before_every_byte_has_arrived_or_as_the_wrong_kind()
    {
        var bytes = Png(2_000);
        var id = _uploads.Start(Tenant, "picture", "image/png", bytes.Length).Value!.UploadId;
        await _uploads.AppendAsync(Tenant, id, 0, Piece(bytes, 0, 1000), CancellationToken.None);

        var early = _uploads.Open(Tenant, id, MediaRules.Picture);
        await _uploads.AppendAsync(Tenant, id, 1000, Piece(bytes, 1000, 1000), CancellationToken.None);
        var asVideo = _uploads.Open(Tenant, id, MediaRules.Video);

        Assert.Equal(SocialFailureCodes.InvalidRequest, early.ErrorCode);
        Assert.Contains("not finished", early.Error, StringComparison.Ordinal);
        Assert.Equal(SocialFailureCodes.InvalidRequest, asVideo.ErrorCode);
    }

    [Fact]
    public async Task A_file_that_is_not_what_its_type_says_is_refused_on_its_first_piece_and_deleted()
    {
        var text = Encoding.ASCII.GetBytes(new string('x', 1_200));
        var id = _uploads.Start(Tenant, "picture", "image/png", text.Length).Value!.UploadId;

        var sent = await _uploads.AppendAsync(Tenant, id, 0, Piece(text, 0, text.Length), CancellationToken.None);

        Assert.Equal(SocialFailureCodes.InvalidRequest, sent.ErrorCode);
        Assert.Contains("not a PNG", sent.Error, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(_folder));
        Assert.Equal(0, _uploads.Count);
    }

    [Fact]
    public async Task An_MP4_JPG_and_GIF_are_each_recognised_by_their_first_bytes()
    {
        var mp4 = new byte[80 * 1024];
        Encoding.ASCII.GetBytes("\0\0\0\u0018ftypmp42").CopyTo(mp4, 0);
        var jpg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4, 5, 6, 7, 8, 9 };
        var gif = Encoding.ASCII.GetBytes("GIF89a-small-picture");

        await SendWhole(mp4, "video/mp4", "video");
        await SendWhole(jpg, "image/jpeg");
        await SendWhole(gif, "image/gif");

        Assert.Equal(3, _uploads.Count);
    }

    [Fact]
    public async Task A_piece_running_past_the_stated_size_ends_the_upload_and_deletes_what_arrived()
    {
        var bytes = Png(2_000);
        var id = _uploads.Start(Tenant, "picture", "image/png", 1_500).Value!.UploadId;
        await _uploads.AppendAsync(Tenant, id, 0, Piece(bytes, 0, 1000), CancellationToken.None);

        var over = await _uploads.AppendAsync(Tenant, id, 1000, Piece(bytes, 1000, 1000), CancellationToken.None);

        Assert.Equal(SocialFailureCodes.InvalidRequest, over.ErrorCode);
        Assert.Empty(Directory.GetFiles(_folder));
        Assert.Equal(SocialFailureCodes.NotFound, _uploads.Open(Tenant, id, MediaRules.Picture).ErrorCode);
    }

    [Theory]
    [InlineData("sound", "image/png", 1_000L)]
    [InlineData("picture", "image/webp", 1_000L)]
    [InlineData("picture", null, 1_000L)]
    [InlineData("video", "image/png", 100_000L)]
    [InlineData("picture", "image/png", 21L * 1024 * 1024)]
    [InlineData("video", "video/mp4", 10_000L)]
    [InlineData("video", "video/mp4", 501L * 1024 * 1024)]
    public void A_kind_type_or_size_the_network_does_not_take_is_refused_and_nothing_is_kept(string kind, string? type, long length)
    {
        var started = _uploads.Start(Tenant, kind, type, length);

        Assert.Equal(SocialFailureCodes.InvalidRequest, started.ErrorCode);
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Fact]
    public void One_tenant_holds_at_most_three_files_and_another_tenant_is_not_held_back()
    {
        for (var i = 0; i < SocialUploads.MaxUploadsPerTenant; i++)
            Assert.True(_uploads.Start(Tenant, "picture", "image/png", 1_000).IsSuccess);

        var fourth = _uploads.Start(Tenant, "picture", "image/png", 1_000);
        var other = _uploads.Start(OtherTenant, "picture", "image/png", 1_000);

        Assert.Equal(SocialFailureCodes.RateLimited, fourth.ErrorCode);
        Assert.True(other.IsSuccess, other.Error);
    }

    [Fact]
    public void Files_an_earlier_run_left_behind_are_deleted_when_GeekAPI_starts()
    {
        var folder = Path.Combine(Path.GetTempPath(), "geeksocial-uploads-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "left-behind"), new byte[] { 1, 2, 3 });
        try
        {
            using var uploads = new SocialUploads(_clock, NullLogger<SocialUploads>.Instance, folder);

            Assert.Empty(Directory.GetFiles(folder));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
