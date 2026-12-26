using System.Net;
using System.Text;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Voice;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Voice;
using GeekApplication.Models.Workspaces;

namespace GeekAPI.Services.Publishing.Notifications;

/// <summary>
/// Sends automated transactional publishing alerts (failed posts, client review activity)
/// and executive analytics performance digest reports on behalf of a workspace.
/// Failures are caught and logged for event hooks so publishing and client review actions never crash.
/// </summary>
public sealed class PublishingAlertMailer(
    IAgencyPortalStore portals,
    IWorkspaceStore workspaces,
    IEmailSender? emailSender = null,
    IAnalyticsStore? analytics = null,
    ILogger<PublishingAlertMailer>? logger = null)
{
    public sealed record ReportDispatchOutcome(int SentCount, bool EmailConfigured, int WindowDays, string? Note = null);

    public async Task<int> SendFailedPostAlertAsync(Guid workspaceId, Post post, string? errorMessage, CancellationToken ct = default)
    {
        if (emailSender is null) return 0;

        try
        {
            var settingsResult = await portals.GetAlertSettingsAsync(workspaceId, ct).ConfigureAwait(false);
            if (!settingsResult.IsSuccess || settingsResult.Value is not { } settings) return 0;
            if (!settings.NotifyPostFailed || settings.AlertEmails.Count == 0) return 0;

            var workspaceName = await ResolveWorkspaceNameAsync(workspaceId, ct).ConfigureAwait(false);
            var reason = string.IsNullOrWhiteSpace(errorMessage) ? "The social network rejected the post." : errorMessage.Trim();
            var snippet = TrimSnippet(post.BodyText, 180);
            var subject = $"[Action Required] Post failed on {post.Platform} ({workspaceName})";

            var textBody = $"""
                A scheduled post failed to publish in {workspaceName}.

                Platform: {post.Platform}
                Format: {post.PostType}
                Scheduled for: {post.ScheduledFor:MMM d, yyyy 'at' HH:mm 'UTC'}
                Reason: {reason}

                Copy preview:
                {snippet}

                Open your calendar or queue to review the error and retry.
                """;

            var htmlBody = $"""
                <p><strong>A scheduled post failed to publish in {WebUtility.HtmlEncode(workspaceName)}.</strong></p>
                <table style="border-collapse:collapse;font-size:14px;margin:12px 0;">
                  <tr><td style="padding:4px 12px 4px 0;color:#555;">Platform</td><td style="padding:4px 0;"><strong>{WebUtility.HtmlEncode(post.Platform)}</strong></td></tr>
                  <tr><td style="padding:4px 12px 4px 0;color:#555;">Format</td><td style="padding:4px 0;">{WebUtility.HtmlEncode(post.PostType)}</td></tr>
                  <tr><td style="padding:4px 12px 4px 0;color:#555;">Scheduled</td><td style="padding:4px 0;">{post.ScheduledFor:MMM d, yyyy 'at' HH:mm 'UTC'}</td></tr>
                  <tr><td style="padding:4px 12px 4px 0;color:#555;">Error</td><td style="padding:4px 0;color:#b91c1c;">{WebUtility.HtmlEncode(reason)}</td></tr>
                </table>
                <p style="font-size:13px;color:#334155;background:#f8fafc;padding:10px 12px;border-radius:6px;">{WebUtility.HtmlEncode(snippet)}</p>
                <p style="font-size:12px;color:#64748b;">Open your publishing calendar to inspect the failure and retry.</p>
                """;

            return await SendToManyAsync(settings.AlertEmails, subject, textBody, htmlBody, "publishing_post_failed", ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "Failed to dispatch failed-post alert for workspace {WorkspaceId} post {PostId}.", workspaceId, post.Id);
            return 0;
        }
    }

    public async Task<int> SendClientReviewActionAlertAsync(
        Guid workspaceId,
        AgentRunDraft draft,
        string action,
        string actorLabel,
        string? comment,
        CancellationToken ct = default)
    {
        if (emailSender is null) return 0;

        try
        {
            var settingsResult = await portals.GetAlertSettingsAsync(workspaceId, ct).ConfigureAwait(false);
            if (!settingsResult.IsSuccess || settingsResult.Value is not { } settings) return 0;
            if (!settings.NotifyClientReviewAction || settings.AlertEmails.Count == 0) return 0;

            var workspaceName = await ResolveWorkspaceNameAsync(workspaceId, ct).ConfigureAwait(false);
            var verb = action switch
            {
                "approve" => "approved a draft",
                "request_changes" => "requested changes on a draft",
                _ => "commented on a draft",
            };
            var title = string.IsNullOrWhiteSpace(draft.Title) ? $"{draft.Platform} {draft.PostType}" : draft.Title.Trim();
            var subject = $"Client review update: {actorLabel} {verb} ({workspaceName})";

            var noteSection = string.IsNullOrWhiteSpace(comment) ? "" : $"\nClient note:\n{comment.Trim()}\n";
            var textBody = $"""
                {actorLabel} {verb} in {workspaceName}.

                Draft: {title}
                Platform: {draft.Platform}
                {noteSection}
                Open Approvals in your workspace to review or schedule.
                """;

            var htmlNote = string.IsNullOrWhiteSpace(comment)
                ? ""
                : $"<p style=\"font-size:13px;color:#0f172a;background:#f8fafc;padding:10px 12px;border-left:3px solid #0b162a;\">{WebUtility.HtmlEncode(comment.Trim())}</p>";
            var htmlBody = $"""
                <p><strong>{WebUtility.HtmlEncode(actorLabel)}</strong> {WebUtility.HtmlEncode(verb)} in <strong>{WebUtility.HtmlEncode(workspaceName)}</strong>.</p>
                <p style="font-size:14px;">Draft: <strong>{WebUtility.HtmlEncode(title)}</strong> ({WebUtility.HtmlEncode(draft.Platform)})</p>
                {htmlNote}
                <p style="font-size:12px;color:#64748b;">Open Approvals in your workspace to follow up or release this post.</p>
                """;

            return await SendToManyAsync(settings.AlertEmails, subject, textBody, htmlBody, "client_review_action", ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "Failed to dispatch client review action alert for workspace {WorkspaceId} draft {DraftId}.", workspaceId, draft.Id);
            return 0;
        }
    }

    public async Task<ReportDispatchOutcome> SendAnalyticsReportNowAsync(
        Guid workspaceId,
        IReadOnlyList<string> recipients,
        int windowDays,
        CancellationToken ct = default)
    {
        var days = windowDays is 7 or 30 ? windowDays : 30;
        if (emailSender is null)
            return new ReportDispatchOutcome(0, false, days, "Transactional email sender is not configured on this server.");

        var workspaceName = await ResolveWorkspaceNameAsync(workspaceId, ct).ConfigureAwait(false);
        AnalyticsOverview? overview = null;
        if (analytics is not null)
        {
            var res = await analytics.GetOverviewAsync(workspaceId, days, ct).ConfigureAwait(false);
            if (res.IsSuccess) overview = res.Value;
        }

        var published = overview?.PublishedPosts ?? 0;
        var impressions = overview?.Impressions ?? 0;
        var reach = overview?.Reach ?? 0;
        var engagements = overview?.Engagements ?? 0;
        var clicks = overview?.Clicks ?? 0;
        var erText = overview?.WeightedEngagementRateBps is { } bps ? $"{bps / 100.0:0.00}%" : "N/A";

        var subject = $"{workspaceName} Social Performance Report (Last {days} Days)";
        var textBuilder = new StringBuilder();
        textBuilder.AppendLine($"{workspaceName} - Social Performance Digest (Last {days} Days)");
        textBuilder.AppendLine();
        textBuilder.AppendLine($"Published Posts: {published}");
        textBuilder.AppendLine($"Impressions: {impressions:N0}");
        textBuilder.AppendLine($"Reach: {reach:N0}");
        textBuilder.AppendLine($"Engagements: {engagements:N0}");
        textBuilder.AppendLine($"Clicks: {clicks:N0}");
        textBuilder.AppendLine($"Weighted Engagement Rate: {erText}");

        var platformRowsHtml = new StringBuilder();
        if (overview is { ByPlatform.Count: > 0 })
        {
            textBuilder.AppendLine();
            textBuilder.AppendLine("Channel Breakdown:");
            foreach (var row in overview.ByPlatform)
            {
                var rowEr = row.WeightedEngagementRateBps is { } rowBps ? $"{rowBps / 100.0:0.00}%" : "N/A";
                textBuilder.AppendLine($"- {row.Platform}: {row.PublishedPosts} posts, {row.Impressions:N0} impressions, {row.Engagements:N0} engagements ({rowEr})");
                platformRowsHtml.Append($"""
                    <tr>
                      <td style="padding:8px;border-bottom:1px solid #e2e8f0;font-weight:600;">{WebUtility.HtmlEncode(row.Platform)}</td>
                      <td style="padding:8px;border-bottom:1px solid #e2e8f0;text-align:right;">{row.PublishedPosts}</td>
                      <td style="padding:8px;border-bottom:1px solid #e2e8f0;text-align:right;">{row.Impressions:N0}</td>
                      <td style="padding:8px;border-bottom:1px solid #e2e8f0;text-align:right;">{row.Engagements:N0}</td>
                      <td style="padding:8px;border-bottom:1px solid #e2e8f0;text-align:right;">{rowEr}</td>
                    </tr>
                    """);
            }
        }

        var breakdownSection = platformRowsHtml.Length > 0
            ? $"""
              <h3 style="margin:20px 0 8px;font-size:15px;">Channel Breakdown</h3>
              <table style="width:100%;border-collapse:collapse;font-size:13px;">
                <thead>
                  <tr style="background:#f8fafc;color:#475569;">
                    <th style="padding:8px;text-align:left;">Channel</th>
                    <th style="padding:8px;text-align:right;">Posts</th>
                    <th style="padding:8px;text-align:right;">Impressions</th>
                    <th style="padding:8px;text-align:right;">Engagements</th>
                    <th style="padding:8px;text-align:right;">Eng. Rate</th>
                  </tr>
                </thead>
                <tbody>{platformRowsHtml}</tbody>
              </table>
              """
            : "<p style=\"font-size:13px;color:#64748b;\">No per-channel metrics were recorded during this window.</p>";

        var htmlBody = $"""
            <div style="font-family:system-ui,-apple-system,sans-serif;max-width:640px;color:#0f172a;">
              <h2 style="margin:0 0 4px;">{WebUtility.HtmlEncode(workspaceName)}</h2>
              <p style="margin:0 0 16px;color:#475569;font-size:14px;">Social Performance Digest (Last {days} Days)</p>
              <table style="width:100%;border-collapse:collapse;margin-bottom:16px;font-size:14px;">
                <tr>
                  <td style="padding:10px;background:#f8fafc;border:1px solid #e2e8f0;"><strong>{published}</strong><br /><span style="font-size:12px;color:#64748b;">Published</span></td>
                  <td style="padding:10px;background:#f8fafc;border:1px solid #e2e8f0;"><strong>{impressions:N0}</strong><br /><span style="font-size:12px;color:#64748b;">Impressions</span></td>
                  <td style="padding:10px;background:#f8fafc;border:1px solid #e2e8f0;"><strong>{engagements:N0}</strong><br /><span style="font-size:12px;color:#64748b;">Engagements</span></td>
                  <td style="padding:10px;background:#f8fafc;border:1px solid #e2e8f0;"><strong>{erText}</strong><br /><span style="font-size:12px;color:#64748b;">Eng. Rate</span></td>
                </tr>
              </table>
              {breakdownSection}
              <p style="margin-top:20px;font-size:12px;color:#64748b;">Generated automatically on {DateTimeOffset.UtcNow:MMM d, yyyy 'at' HH:mm 'UTC'}.</p>
            </div>
            """;

        var sentCount = await SendToManyAsync(recipients, subject, textBuilder.ToString(), htmlBody, "workspace_analytics_report", ct).ConfigureAwait(false);
        if (sentCount > 0)
        {
            await portals.MarkReportSentAsync(workspaceId, ct).ConfigureAwait(false);
        }

        return new ReportDispatchOutcome(sentCount, true, days, sentCount == 0 ? "Email provider declined delivery." : null);
    }

    private async Task<int> SendToManyAsync(
        IReadOnlyList<string> recipients,
        string subject,
        string textBody,
        string htmlBody,
        string purpose,
        CancellationToken ct)
    {
        if (emailSender is null) return 0;
        var sent = 0;
        foreach (var email in recipients.Where(e => !string.IsNullOrWhiteSpace(e)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var res = await emailSender.SendAsync(new EmailMessage(email.Trim(), subject, textBody, htmlBody, purpose), ct).ConfigureAwait(false);
            if (res.IsSuccess) sent++;
        }
        return sent;
    }

    private async Task<string> ResolveWorkspaceNameAsync(Guid workspaceId, CancellationToken ct)
    {
        var ws = await workspaces.GetAsync(workspaceId, ct).ConfigureAwait(false);
        return ws.IsSuccess && !string.IsNullOrWhiteSpace(ws.Value?.Name) ? ws.Value.Name : "Your Workspace";
    }

    private static string TrimSnippet(string? body, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(body)) return "(No caption)";
        var clean = body.Trim();
        return clean.Length <= maxChars ? clean : clean[..maxChars] + "...";
    }
}
