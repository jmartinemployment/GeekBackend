using System.Globalization;
using System.Text.Json;
using GeekAPI.Services.Social.Meta;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.Sending;

/// <summary>
/// Publishes one image with a caption to an Instagram professional account, in the three calls Meta's
/// Content Publishing page lays out (docs/PLATFORM-CAPABILITIES.md 2d): <c>POST /{ig-id}/media</c> makes a
/// container that nothing sees, <c>GET /{container-id}?fields=status_code</c> is read until it is
/// <c>FINISHED</c>, and <c>POST /{ig-id}/media_publish</c> makes the post. Before the container is made the
/// account's <c>content_publishing_limit</c> is read, so a spent allowance is said in words and nothing is
/// sent. Only the last call makes anything visible, and it is one attempt: an answer that does not prove
/// Meta refused it is outcome_unknown, as for Facebook. The reads and the container are safe to repeat; a
/// container that never finishes is reported and nothing is published. Only <see cref="SocialSender"/> calls it.
/// </summary>
public sealed class InstagramPublisher : ISocialPublisher
{
    /// <summary>How long to wait between two reads of the container's status.</summary>
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(10);

    /// <summary>How many times the container's status is read: Meta's page says to read it up to five minutes.</summary>
    public const int DefaultMaxPolls = 30;

    private readonly MetaGraphClient _graph;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _pollInterval;
    private readonly int _maxPolls;

    public InstagramPublisher(MetaGraphClient graph, TimeProvider clock, TimeSpan? pollInterval = null, int maxPolls = DefaultMaxPolls)
    {
        if (maxPolls < 1)
            throw new ArgumentOutOfRangeException(nameof(maxPolls), "The container's status is read at least once.");

        _graph = graph;
        _clock = clock;
        _pollInterval = pollInterval ?? DefaultPollInterval;
        _maxPolls = maxPolls;
    }

    public string Platform => SocialPlatforms.Instagram;

    public async Task<Result<SocialPostResult>> PublishAsync(
        SocialAccount account, SocialToken token, SocialPostRequest request, CancellationToken ct = default)
    {
        if (account.Platform != SocialPlatforms.Instagram)
            return Result<SocialPostResult>.Failure("This publisher serves Instagram accounts only.", SocialFailureCodes.InvalidRequest);

        var valid = SocialPostRequestValidator.Validate(SocialPlatforms.Instagram, request, _clock.GetUtcNow().UtcDateTime);
        if (!valid.IsSuccess)
            return Result<SocialPostResult>.Failure(valid.Error!, valid.ErrorCode!);

        if (string.IsNullOrWhiteSpace(request.Text))
            return Result<SocialPostResult>.Failure("A post needs a caption.", SocialFailureCodes.InvalidRequest);

        var accountPath = Uri.EscapeDataString(account.PlatformAccountId);

        var allowance = await CheckAllowanceAsync(accountPath, token, ct).ConfigureAwait(false);
        if (!allowance.IsSuccess)
            return Result<SocialPostResult>.Failure(allowance.Error!, allowance.ErrorCode!);

        var container = await _graph.PostFormAsync($"{accountPath}/media", token, new[]
        {
            new KeyValuePair<string, string>("image_url", request.ImageUrl!),
            new("caption", request.Text),
        }, ct).ConfigureAwait(false);
        if (!container.IsSuccess)
            return Result<SocialPostResult>.Failure($"Instagram did not accept the image. {container.Error}", container.ErrorCode!);

        var containerId = MetaAnswers.IdOf(container.Value);
        if (containerId is null)
            return Result<SocialPostResult>.Failure(
                "Instagram answered the image without a container id. Nothing was published.", SocialFailureCodes.PlatformRejected);

        var ready = await WaitUntilFinishedAsync(containerId, token, ct).ConfigureAwait(false);
        if (!ready.IsSuccess)
            return Result<SocialPostResult>.Failure(ready.Error!, ready.ErrorCode!);

        var published = await _graph.PostWriteAsync($"{accountPath}/media_publish", token, new[]
        {
            new KeyValuePair<string, string>("creation_id", containerId),
        }, ct).ConfigureAwait(false);
        if (!published.IsSuccess)
            return Result<SocialPostResult>.Failure(published.Error!, published.ErrorCode!);

        var id = MetaAnswers.IdOf(published.Value);
        if (id is null)
            return Result<SocialPostResult>.Failure(
                "Instagram accepted the post and returned no id. It may be live: check the account.", SocialFailureCodes.OutcomeUnknown);

        return Result<SocialPostResult>.Success(new SocialPostResult { PlatformPostId = id, Scheduled = false });
    }

    /// <summary>
    /// Reads <c>content_publishing_limit</c>. An account that has used its whole allowance is refused in
    /// words, and an answer that cannot be read is a failure, not a go-ahead.
    /// </summary>
    private async Task<Result> CheckAllowanceAsync(string accountPath, SocialToken token, CancellationToken ct)
    {
        var limit = await _graph.GetAsync($"{accountPath}/content_publishing_limit", token,
            new[] { new KeyValuePair<string, string>("fields", "quota_usage,config") }, ct).ConfigureAwait(false);
        if (!limit.IsSuccess)
            return Result.Failure($"Instagram did not say how many posts the account may still publish. {limit.Error}", limit.ErrorCode!);

        if (!limit.Value.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0)
            return Result.Failure("Instagram answered the publishing limit without a data list.", SocialFailureCodes.PlatformRejected);

        var entry = data[0];
        if (!(entry.ValueKind == JsonValueKind.Object
            && entry.TryGetProperty("quota_usage", out var usageValue) && usageValue.ValueKind == JsonValueKind.Number && usageValue.TryGetInt64(out var used)
            && entry.TryGetProperty("config", out var config) && config.ValueKind == JsonValueKind.Object
            && config.TryGetProperty("quota_total", out var totalValue) && totalValue.ValueKind == JsonValueKind.Number && totalValue.TryGetInt64(out var total)))
            return Result.Failure("Instagram answered the publishing limit without its usage and total.", SocialFailureCodes.PlatformRejected);

        if (used >= total)
            return Result.Failure(
                $"This Instagram account has published {used.ToString(CultureInfo.InvariantCulture)} of the {total.ToString(CultureInfo.InvariantCulture)} posts Instagram allows in 24 hours. Nothing was sent.",
                SocialFailureCodes.RateLimited);

        return Result.Success();
    }

    /// <summary>
    /// Reads the container until Instagram says it is <c>FINISHED</c>. <c>ERROR</c> and <c>EXPIRED</c> are
    /// refusals; a container still <c>IN_PROGRESS</c> after the last read is reported, and nothing is published.
    /// </summary>
    private async Task<Result> WaitUntilFinishedAsync(string containerId, SocialToken token, CancellationToken ct)
    {
        var containerPath = Uri.EscapeDataString(containerId);
        string? last = null;
        for (var read = 0; read < _maxPolls; read++)
        {
            var status = await _graph.GetAsync(containerPath, token,
                new[] { new KeyValuePair<string, string>("fields", "status_code,status") }, ct).ConfigureAwait(false);
            if (!status.IsSuccess)
                return Result.Failure($"Instagram did not say whether the image was ready. {status.Error}", status.ErrorCode!);

            last = MetaAnswers.StringOf(status.Value, "status_code");
            switch (last)
            {
                case "FINISHED":
                    return Result.Success();
                case "ERROR":
                case "EXPIRED":
                    return Result.Failure(
                        $"Instagram could not process the image ({last}{DescribeStatus(status.Value)}). Nothing was published.", SocialFailureCodes.PlatformRejected);
                case "IN_PROGRESS":
                    break;
                default:
                    return Result.Failure(
                        $"Instagram answered the image's status with '{last ?? "nothing"}', which GeekSocial does not know. Nothing was published.",
                        SocialFailureCodes.PlatformRejected);
            }

            if (read < _maxPolls - 1)
                await Task.Delay(_pollInterval, _clock, ct).ConfigureAwait(false);
        }

        return Result.Failure(
            $"Instagram was still processing the image ({last}) after {_maxPolls} checks. Nothing was published; try again.",
            SocialFailureCodes.PlatformUnavailable);
    }

    private static string DescribeStatus(JsonElement answer)
    {
        var text = MetaAnswers.StringOf(answer, "status");
        return text is null ? string.Empty : $": {text}";
    }
}
