using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using GeekAPI.Services.Social.Media;
using GeekApplication.Models.Social;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.LinkedIn;

/// <summary>
/// Puts a picture or a video on LinkedIn so a post can use it, as LinkedIn's Images and Videos API pages describe
/// (read 2026-11-29). A picture: <c>POST /rest/images?action=initializeUpload</c> with the Page or person as owner, then the bytes
/// PUT to the answer's <c>uploadUrl</c> with the token (the Assets API page, which the Images page defers to for this step:
/// "The upload call requires a valid OAuth token"); the answer's <c>image</c> URN is what the post names. A video:
/// <c>POST /rest/videos?action=initializeUpload</c> with its size, each part PUT to its <c>uploadUrl</c> without the token
/// ("The upload call shouldn't include an OAuth token"), every part's ETag kept in order, then
/// <c>POST /rest/videos?action=finalizeUpload</c> with them; the <c>video</c> URN is what the post names.
/// </summary>
/// <remarks>
/// Nothing people see is created here: a failure at any step means no post was made, and an upload left behind is not
/// shown anywhere. The token is sent only to an upload address on linkedin.com, so an answer naming another host never
/// receives it. Upload addresses carry LinkedIn's signature and are never logged (the HTTP client's loggers are removed).
/// Not proven against LinkedIn. Whether LinkedIn accepts a
/// post naming a video that is still processing is not stated on its pages; this sends the post right after the finalize
/// step and reports LinkedIn's answer.
/// </remarks>
public sealed class LinkedInMediaUploader
{
    public const int MaxPartBytes = 4 * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly LinkedInClient _api;
    private readonly HttpClient _uploads;

    /// <param name="api">The versioned API at api.linkedin.com.</param>
    /// <param name="uploads">Sends bytes to LinkedIn's upload addresses; its timeout covers one part.</param>
    public LinkedInMediaUploader(LinkedInClient api, HttpClient uploads)
    {
        _api = api;
        _uploads = uploads;
    }

    /// <summary>Uploads a picture owned by <paramref name="ownerUrn"/>. Success carries its <c>urn:li:image:</c> URN.</summary>
    public async Task<Result<string>> UploadImageAsync(string ownerUrn, MediaBytes picture, SocialToken token, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new { initializeUploadRequest = new { owner = ownerUrn } }, Json);
        var started = await _api.ActionAsync("images?action=initializeUpload", body, token, ct).ConfigureAwait(false);
        if (!started.IsSuccess)
            return Result<string>.Failure($"LinkedIn did not start the picture's upload. {started.Error}", started.ErrorCode!);

        if (started.Value is not { } root
            || !TryGetValue(root, out var value)
            || !TryGetString(value, "uploadUrl", out var address)
            || !TryGetString(value, "image", out var image)
            || !image.StartsWith("urn:li:image:", StringComparison.Ordinal))
            return Result<string>.Failure("LinkedIn's answer to the picture's upload named no upload address or image.", SocialFailureCodes.PlatformRejected);

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uploadUrl) || !IsLinkedInHttps(uploadUrl))
            return Result<string>.Failure(
                "LinkedIn's answer named an upload address that is not on linkedin.com, so the picture and the sign-in were not sent to it.",
                SocialFailureCodes.PlatformRejected);

        var content = new StreamContent(picture.OpenAll());
        content.Headers.ContentLength = picture.Length;
        using var request = new HttpRequestMessage(HttpMethod.Put, uploadUrl) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Reveal());
        var sent = await SendPartAsync(request, "the picture", ct).ConfigureAwait(false);
        return sent.IsSuccess ? Result<string>.Success(image) : Result<string>.Failure(sent.Error!, sent.ErrorCode!);
    }

    /// <summary>Uploads a video owned by <paramref name="ownerUrn"/>, part by part. Success carries its <c>urn:li:video:</c> URN.</summary>
    public async Task<Result<string>> UploadVideoAsync(string ownerUrn, MediaBytes video, SocialToken token, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(video);
        await using var stream = video.OpenAll();
        return await UploadVideoAsync(ownerUrn, stream, video.Length, video.ContentType, token, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Streams a video owned by <paramref name="ownerUrn"/> directly from <paramref name="videoStream"/> in bounded 4 MB
    /// chunks into LinkedIn's multipart upload endpoints without buffering the full file into memory.
    /// </summary>
    public async Task<Result<string>> UploadVideoAsync(
        string ownerUrn,
        Stream videoStream,
        long totalBytes,
        string contentType,
        SocialToken token,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerUrn);
        ArgumentNullException.ThrowIfNull(videoStream);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(totalBytes);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);
        ArgumentNullException.ThrowIfNull(token);

        var body = JsonSerializer.Serialize(new
        {
            initializeUploadRequest = new
            {
                owner = ownerUrn,
                fileSizeBytes = totalBytes,
                uploadCaptions = false,
                uploadThumbnail = false,
            },
        }, Json);
        var started = await _api.ActionAsync("videos?action=initializeUpload", body, token, ct).ConfigureAwait(false);
        if (!started.IsSuccess)
            return Result<string>.Failure($"LinkedIn did not start the video's upload. {started.Error}", started.ErrorCode!);

        if (started.Value is not { } root
            || !TryGetValue(root, out var value)
            || !TryGetString(value, "video", out var videoUrn)
            || !videoUrn.StartsWith("urn:li:video:", StringComparison.Ordinal))
            return Result<string>.Failure("LinkedIn's answer to the video's upload named no video.", SocialFailureCodes.PlatformRejected);

        // Every sample on the Videos page returns "uploadToken": "", and the finalize step takes it back as given.
        var uploadToken = value.TryGetProperty("uploadToken", out var tokenElement) && tokenElement.ValueKind == JsonValueKind.String
            ? tokenElement.GetString()!
            : string.Empty;

        var parts = Parts(value, totalBytes);
        if (!parts.IsSuccess)
            return Result<string>.Failure(parts.Error!, parts.ErrorCode!);

        var etags = new List<string>(parts.Value!.Count);
        var bufferSize = (int)Math.Min(MaxPartBytes, totalBytes);
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            for (var i = 0; i < parts.Value.Count; i++)
            {
                var part = parts.Value[i];
                var partLength = part.LastByte - part.FirstByte + 1;
                var what = parts.Value.Count == 1 ? "the video" : $"part {i + 1} of {parts.Value.Count} of the video";

                HttpContent content;
                if (partLength <= MaxPartBytes)
                {
                    var read = await ReadPartExactAsync(videoStream, buffer, (int)partLength, what, ct).ConfigureAwait(false);
                    if (!read.IsSuccess)
                        return Result<string>.Failure(read.Error!, read.ErrorCode!);

                    content = new ByteArrayContent(buffer, 0, (int)partLength);
                }
                else
                {
                    content = new BoundedStreamPartContent(videoStream, partLength, buffer);
                }

                content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                content.Headers.ContentLength = partLength;
                using var request = new HttpRequestMessage(HttpMethod.Put, part.Address) { Content = content };
                var sent = await SendPartAsync(request, what, ct).ConfigureAwait(false);
                if (!sent.IsSuccess)
                    return Result<string>.Failure(sent.Error!, sent.ErrorCode!);
                if (string.IsNullOrWhiteSpace(sent.Value))
                    return Result<string>.Failure($"LinkedIn took {what} but returned no ETag, which the finalize step needs.", SocialFailureCodes.PlatformRejected);
                etags.Add(sent.Value);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        var finalize = JsonSerializer.Serialize(new
        {
            finalizeUploadRequest = new { video = videoUrn, uploadToken, uploadedPartIds = etags },
        }, Json);
        var finished = await _api.ActionAsync("videos?action=finalizeUpload", finalize, token, ct).ConfigureAwait(false);
        return finished.IsSuccess
            ? Result<string>.Success(videoUrn)
            : Result<string>.Failure($"LinkedIn did not finish the video's upload. {finished.Error}", finished.ErrorCode!);
    }

    private static async Task<Result<bool>> ReadPartExactAsync(
        Stream source,
        byte[] buffer,
        int expectedBytes,
        string what,
        CancellationToken ct)
    {
        var totalRead = 0;
        while (totalRead < expectedBytes)
        {
            int n;
            try
            {
                n = await source.ReadAsync(buffer.AsMemory(totalRead, expectedBytes - totalRead), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException
                                       || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                return Result<bool>.Failure(
                    $"Reading {what} from the media stream failed before upload completed. Nothing was posted.",
                    StoreFailureCodes.MediaUnavailable);
            }

            if (n == 0)
            {
                return Result<bool>.Failure(
                    $"The media stream ended before {what} could be read. Nothing was posted.",
                    StoreFailureCodes.MediaUnavailable);
            }

            totalRead += n;
        }

        return Result<bool>.Success(true);
    }

    private sealed class BoundedStreamPartContent(Stream source, long length, byte[] sharedBuffer) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream target, TransportContext? context) =>
            await SerializeToStreamAsync(target, context, CancellationToken.None).ConfigureAwait(false);

        protected override async Task SerializeToStreamAsync(Stream target, TransportContext? context, CancellationToken cancellationToken)
        {
            var remaining = length;
            while (remaining > 0)
            {
                var toRead = (int)Math.Min(sharedBuffer.Length, remaining);
                var read = await source.ReadAsync(sharedBuffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    throw new EndOfStreamException("The media stream ended before the requested part length was read.");
                await target.WriteAsync(sharedBuffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                remaining -= read;
            }
        }

        protected override bool TryComputeLength(out long computedLength)
        {
            computedLength = length;
            return true;
        }
    }

    private readonly record struct Part(Uri Address, long FirstByte, long LastByte);

    /// <summary>
    /// The parts LinkedIn asked for, in byte order, each checked: an https address, contiguous ranges starting at byte 0 and
    /// covering the whole file. A range that runs past the file's end is cut at it (the Videos page's own sample gives a
    /// 1,055,736-byte file one part ending at byte 4,194,303).
    /// </summary>
    private static Result<List<Part>> Parts(JsonElement value, long length)
    {
        if (!value.TryGetProperty("uploadInstructions", out var instructions)
            || instructions.ValueKind != JsonValueKind.Array || instructions.GetArrayLength() == 0)
            return Result<List<Part>>.Failure("LinkedIn's answer to the video's upload gave no upload instructions.", SocialFailureCodes.PlatformRejected);

        var parts = new List<Part>();
        foreach (var instruction in instructions.EnumerateArray())
        {
            if (instruction.ValueKind != JsonValueKind.Object
                || !TryGetString(instruction, "uploadUrl", out var address)
                || !Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
                || !instruction.TryGetProperty("firstByte", out var first) || !first.TryGetInt64(out var firstByte)
                || !instruction.TryGetProperty("lastByte", out var last) || !last.TryGetInt64(out var lastByte)
                || firstByte < 0 || lastByte < firstByte)
                return Result<List<Part>>.Failure("LinkedIn's upload instructions for the video are not usable.", SocialFailureCodes.PlatformRejected);
            parts.Add(new Part(uri, firstByte, lastByte));
        }

        parts.Sort((a, b) => a.FirstByte.CompareTo(b.FirstByte));
        var expected = 0L;
        for (var i = 0; i < parts.Count; i++)
        {
            if (parts[i].FirstByte != expected || parts[i].FirstByte >= length)
                return Result<List<Part>>.Failure("LinkedIn's upload instructions for the video do not cover the file in order.", SocialFailureCodes.PlatformRejected);
            parts[i] = parts[i] with { LastByte = Math.Min(parts[i].LastByte, length - 1) };
            expected = parts[i].LastByte + 1;
        }

        return expected == length
            ? Result<List<Part>>.Success(parts)
            : Result<List<Part>>.Failure("LinkedIn's upload instructions for the video stop before the end of the file.", SocialFailureCodes.PlatformRejected);
    }

    /// <summary>
    /// One PUT of bytes. One attempt. Success carries the ETag LinkedIn answered with, read as sent (the Videos page's
    /// sample ETag is not a quoted entity tag, so it is not parsed). A refusal is never token_invalid: the upload address
    /// carries its own signature, and LinkedIn's page says an expired one answers 401.
    /// </summary>
    private async Task<Result<string?>> SendPartAsync(HttpRequestMessage request, string what, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await _uploads.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (EndOfStreamException)
        {
            return Result<string?>.Failure($"The media stream ended before {what} could be uploaded. Nothing was posted.", StoreFailureCodes.MediaUnavailable);
        }
        catch (HttpRequestException)
        {
            return Result<string?>.Failure($"LinkedIn could not be reached to upload {what}. Nothing was posted.", SocialFailureCodes.PlatformUnavailable);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result<string?>.Failure($"LinkedIn did not answer in time while {what} was uploading. Nothing was posted.", SocialFailureCodes.PlatformUnavailable);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                return Result<string?>.Failure(
                    $"LinkedIn refused {what} (HTTP {(int)response.StatusCode}). Nothing was posted.",
                    response.StatusCode >= HttpStatusCode.InternalServerError ? SocialFailureCodes.PlatformUnavailable : SocialFailureCodes.PlatformRejected);

            var etag = response.Headers.NonValidated.TryGetValues("ETag", out var values) ? values.FirstOrDefault()?.Trim() : null;
            return Result<string?>.Success(etag);
        }
    }

    /// <summary>True for an https address on linkedin.com or one of its subdomains: the only hosts the sign-in is sent to.</summary>
    private static bool IsLinkedInHttps(Uri address) =>
        address.Scheme == Uri.UriSchemeHttps
        && (address.IdnHost.Equals("linkedin.com", StringComparison.OrdinalIgnoreCase)
            || address.IdnHost.EndsWith(".linkedin.com", StringComparison.OrdinalIgnoreCase));

    private static bool TryGetValue(JsonElement root, out JsonElement value)
    {
        value = default;
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("value", out value) && value.ValueKind == JsonValueKind.Object;
    }

    private static bool TryGetString(JsonElement element, string name, out string text)
    {
        text = string.Empty;
        if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(property.GetString()))
            return false;
        text = property.GetString()!;
        return true;
    }
}
