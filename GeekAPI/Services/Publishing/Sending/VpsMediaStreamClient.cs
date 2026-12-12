using System.Net;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.Services.Publishing.Sending;

/// <summary>
/// Owns a streaming HTTP response from the VPS media server so callers read bounded chunks directly
/// from the network stream without buffering the full video into Railway RAM.
/// </summary>
public sealed class VpsMediaStreamHandle : IAsyncDisposable, IDisposable
{
    private readonly HttpResponseMessage _response;
    private bool _disposed;

    internal VpsMediaStreamHandle(HttpResponseMessage response, Stream stream, long contentLength)
    {
        _response = response;
        Stream = stream;
        ContentLength = contentLength;
    }

    public Stream Stream { get; }

    public long ContentLength { get; }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await Stream.DisposeAsync().ConfigureAwait(false);
        _response.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stream.Dispose();
        _response.Dispose();
    }
}

/// <summary>
/// Dedicated streaming client for <c>GET /m/{token}</c> on the VPS media server for multi-megabyte videos.
/// Uses <see cref="Timeout.InfiniteTimeSpan"/> (like <see cref="VpsMediaPushClient"/>), <see cref="HttpCompletionOption.ResponseHeadersRead"/>,
/// and removes loggers so signed fetch URLs never enter logs and 30s small-file timeouts never abort video uploads.
/// </summary>
public sealed partial class VpsMediaStreamClient(
    HttpClient http,
    RepurposingMediaSettings settings,
    MediaUploadTokenSigner signer,
    ILogger<VpsMediaStreamClient> logger)
{
    private const string FetchRoute = "m/{token}";

    public async Task<Result<VpsMediaStreamHandle>> OpenFetchAsync(Guid workspaceId, Guid mediaId, long maxBytes, CancellationToken ct)
    {
        if (!settings.Configured)
            return Result<VpsMediaStreamHandle>.Failure(RepurposingMediaSettings.Unconfigured, StoreFailureCodes.NotConfigured);

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        var address = signer.CreateFetchAddress(workspaceId, mediaId);
        HttpResponseMessage? response = null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address.Address);
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                response.Dispose();
                return Result<VpsMediaStreamHandle>.Failure("The file is no longer on the media server.", StoreFailureCodes.NotFound);
            }

            if (response.StatusCode != HttpStatusCode.OK)
            {
                var status = (int)response.StatusCode;
                response.Dispose();
                return Unavailable($"answered {status}");
            }

            if (response.Content.Headers.ContentLength is not { } length || length <= 0 || length > maxBytes)
            {
                response.Dispose();
                return Unavailable("answered a file of no stated size, or one larger than it may be");
            }

            var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var handle = new VpsMediaStreamHandle(response, stream, length);
            response = null;
            return Result<VpsMediaStreamHandle>.Success(handle);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or NotSupportedException
                                   || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            response?.Dispose();
            return Unavailable(ex.GetType().Name);
        }
        catch
        {
            response?.Dispose();
            throw;
        }
    }

    private Result<VpsMediaStreamHandle> Unavailable(string what)
    {
        LogUnavailable(logger, what, FetchRoute);
        return Result<VpsMediaStreamHandle>.Failure(
            "The media server could not be reached just now. Nothing was posted.",
            StoreFailureCodes.MediaUnavailable);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The media server {What} on {Route}.")]
    private static partial void LogUnavailable(ILogger logger, string what, string route);
}
