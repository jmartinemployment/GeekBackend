using Microsoft.Extensions.Configuration;

namespace GeekAPI.Services.Video;

/// <summary>
/// Configuration for delivering CloudEvents 1.0 video render usage events to <c>geek-accounting</c>
/// using Standard Webhooks HMAC-SHA256 signatures (<c>whsec_*</c>). When unconfigured, the outbox
/// dispatcher stays cleanly idle with zero background HTTP traffic.
/// </summary>
public sealed record VideoAccountingWebhookOptions(
    Uri? WebhookUrl = null,
    string? WebhookSecret = null,
    int MaxAttempts = VideoAccountingWebhookOptions.DefaultMaxAttempts,
    int BatchSize = VideoAccountingWebhookOptions.DefaultBatchSize,
    int ClaimLeaseSeconds = VideoAccountingWebhookOptions.DefaultClaimLeaseSeconds)
{
    public const string ConfigSection = "GeekVideo:AccountingWebhook";
    public const string UrlEnv = "GEEK_VIDEO_ACCOUNTING_WEBHOOK_URL";
    public const string SecretEnv = "GEEK_VIDEO_ACCOUNTING_WEBHOOK_SECRET";
    public const string MaxAttemptsEnv = "GEEK_VIDEO_ACCOUNTING_MAX_ATTEMPTS";

    public const int DefaultMaxAttempts = 8;
    public const int MinMaxAttempts = 1;
    public const int MaxMaxAttempts = 20;

    public const int DefaultBatchSize = 20;
    public const int DefaultClaimLeaseSeconds = 60;

    public static VideoAccountingWebhookOptions Empty { get; } = new();

    public bool IsConfigured =>
        WebhookUrl is { IsAbsoluteUri: true }
        && (string.Equals(WebhookUrl.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || string.Equals(WebhookUrl.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        && VideoWebhookSigner.IsValidSecret(WebhookSecret);

    public static VideoAccountingWebhookOptions FromConfiguration(
        IConfiguration? configuration,
        Func<string, string?>? getEnvironmentVariable = null)
    {
        var readEnv = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;

        var rawUrl = FirstNonEmpty(
            configuration?[$"{ConfigSection}:Url"],
            configuration?[UrlEnv],
            readEnv(UrlEnv));
        var rawSecret = FirstNonEmpty(
            configuration?[$"{ConfigSection}:Secret"],
            configuration?[SecretEnv],
            readEnv(SecretEnv));
        var rawMaxAttempts = FirstNonEmpty(
            configuration?[$"{ConfigSection}:MaxAttempts"],
            configuration?[MaxAttemptsEnv],
            readEnv(MaxAttemptsEnv));

        Uri? parsedUrl = null;
        if (!string.IsNullOrWhiteSpace(rawUrl)
            && Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var candidate)
            && (string.Equals(candidate.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || string.Equals(candidate.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
        {
            parsedUrl = candidate;
        }

        var normalizedSecret = string.IsNullOrWhiteSpace(rawSecret) ? null : rawSecret.Trim();
        var maxAttempts = int.TryParse(rawMaxAttempts?.Trim(), out var parsedAttempts)
            ? Math.Clamp(parsedAttempts, MinMaxAttempts, MaxMaxAttempts)
            : DefaultMaxAttempts;

        return new VideoAccountingWebhookOptions(
            WebhookUrl: parsedUrl,
            WebhookSecret: normalizedSecret,
            MaxAttempts: maxAttempts);
    }

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
                return candidate;
        }

        return null;
    }
}
