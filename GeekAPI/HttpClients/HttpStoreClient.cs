using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

/// <summary>
/// The transport GeekAPI's store clients share over the GeekRepository client: the same store interfaces GeekRepository implements over
/// Postgres, so GeekAPI's routes and its workers call one shape on either side. A refusal is read from GeekRepository's body
/// (<c>{ code, message }</c>, the StoreRefusal its controllers send) and answered with that code: invalid_request, not_found, conflict or
/// lock_lost. Anything else, an unreachable or slow GeekRepository, a 404 with no refusal (a route it does not have), a 5xx or a body
/// that does not parse, is store_unavailable and logged. Nothing here turns a failure into an empty list, so a store that is down is
/// never read as "nothing there". Logs carry the status and the route, never a body or a query string: a body is a person's text.
/// </summary>
public abstract class HttpStoreClient(HttpClient http, ILogger logger)
{
    /// <summary>The header every workspace-scoped call carries; GeekRepository refuses a workspace-scoped call without it.</summary>
    public const string WorkspaceHeader = "X-Workspace-Id";

    /// <summary>Header name sent for workspace-scoped calls; subclasses targeting a different middleware header override this.</summary>
    protected virtual string HeaderName => WorkspaceHeader;

    /// <summary>Allows domain store clients to recognize additional named HTTP refusal status/code pairs (e.g. 429 rate_limited).</summary>
    protected virtual bool IsNamedRefusal(HttpStatusCode statusCode, string code) => false;

    private const int MessageLimit = 300;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly TimeSpan[] TransientGetRetryDelays =
    [
        TimeSpan.FromMilliseconds(150),
        TimeSpan.FromMilliseconds(400),
    ];

    // ----- Transport -----

    protected async Task<Result<T>> SendAsync<T>(Guid? workspaceId, HttpMethod method, string path, object? body, CancellationToken ct)
    {
        if (workspaceId is { } checkWorkspace && checkWorkspace == Guid.Empty)
            return Result<T>.Failure("A workspace is required.", StoreFailureCodes.InvalidRequest);

        var maxRetries = method == HttpMethod.Get ? TransientGetRetryDelays.Length : 0;

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(method, path);
                if (workspaceId is { } workspace)
                    request.Headers.Add(HeaderName, workspace.ToString());
                if (body is not null)
                    request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOpts), Encoding.UTF8, "application/json");

                using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
                return await ReadAsync<T>(response, method, path, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (attempt < maxRetries && !ct.IsCancellationRequested)
            {
                var delay = TransientGetRetryDelays[attempt];
                logger.LogWarning(ex,
                    "GeekRepository transient connection drop for {Method} {Path} (attempt {Attempt}/{MaxAttempts}); retrying in {DelayMs}ms.",
                    method.Method, Route(path), attempt + 1, maxRetries + 1, (int)delay.TotalMilliseconds);
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                logger.LogError(ex, "GeekRepository unreachable for {Method} {Path}.", method.Method, Route(path));
                return Unavailable<T>("GeekRepository could not be reached.");
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                logger.LogError("GeekRepository timed out for {Method} {Path}.", method.Method, Route(path));
                return Unavailable<T>("GeekRepository did not answer in time.");
            }
        }
    }

    private async Task<Result<T>> ReadAsync<T>(HttpResponseMessage response, HttpMethod method, string path, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
        {
            var refusal = await ReadRefusalAsync(response, ct).ConfigureAwait(false);
            var named = refusal is not null && response.StatusCode switch
            {
                HttpStatusCode.BadRequest => refusal.Code == StoreFailureCodes.InvalidRequest,
                HttpStatusCode.NotFound => refusal.Code == StoreFailureCodes.NotFound,
                HttpStatusCode.Conflict => refusal.Code is StoreFailureCodes.Conflict or StoreFailureCodes.LockLost,
                _ => IsNamedRefusal(response.StatusCode, refusal.Code),
            };
            if (named) return Result<T>.Failure(refusal!.Message, refusal.Code);

            // A 404 with no refusal is a route GeekRepository does not have, not a missing row; a 5xx is a fault it did not name.
            logger.LogError("GeekRepository answered {Status} ({Code}) for {Method} {Path}.",
                (int)response.StatusCode, refusal?.Code ?? "no refusal", method.Method, Route(path));
            return Unavailable<T>($"GeekRepository answered {(int)response.StatusCode}.");
        }

        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var value = await JsonSerializer.DeserializeAsync<T>(stream, JsonOpts, ct).ConfigureAwait(false);
            if (value is not null) return Result<T>.Success(value);

            logger.LogError("GeekRepository answered an empty body for {Method} {Path}.", method.Method, Route(path));
            return Unavailable<T>("GeekRepository answered an empty body.");
        }
        catch (JsonException)
        {
            logger.LogError("GeekRepository answered a body that did not parse for {Method} {Path}.", method.Method, Route(path));
            return Unavailable<T>("GeekRepository answered a body that did not parse.");
        }
    }

    /// <summary>GeekRepository's refusal (<c>{ code, message }</c>), or null when the body is empty or is not one.</summary>
    private static async Task<Refusal?> ReadRefusalAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var text = (await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Trim();
        if (text.Length == 0) return null;
        try
        {
            var refusal = JsonSerializer.Deserialize<Refusal>(text, JsonOpts);
            if (refusal is null || string.IsNullOrWhiteSpace(refusal.Code) || string.IsNullOrWhiteSpace(refusal.Message)) return null;
            var message = refusal.Message.Trim();
            return refusal with { Message = message.Length <= MessageLimit ? message : message[..MessageLimit] };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    protected static Result<IReadOnlyList<T>> AsReadOnly<T>(Result<List<T>> result) =>
        result.IsSuccess
            ? Result<IReadOnlyList<T>>.Success(result.Value!)
            : Result<IReadOnlyList<T>>.Failure(result.Error ?? "The list failed.", result.ErrorCode ?? StoreFailureCodes.StoreUnavailable);

    private static Result<T> Unavailable<T>(string message) => Result<T>.Failure(message, StoreFailureCodes.StoreUnavailable);

    protected static string Num(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>The route without its query string.</summary>
    private static string Route(string path)
    {
        var query = path.IndexOf('?', StringComparison.Ordinal);
        return query < 0 ? path : path[..query];
    }

    private sealed record Refusal(string Code, string Message);
}
