namespace GeekAPI.Services.Publishing.Sending;

/// <summary>
/// The bounded readiness check for an Instagram image container (a graphic or a carousel) before <c>media_publish</c>. Meta sends no
/// webhook when a container finishes, so its <c>status_code</c> is read at most <see cref="MaxChecks"/> times, a short delay apart:
/// <c>FINISHED</c> goes on, <c>ERROR</c> or <c>EXPIRED</c> is a refusal, <c>PUBLISHED</c> may have been sent, and anything still
/// unfinished after the last check fails as still processing. This is the one approved external exception to "no polling" in
/// GeekBackend/AGENTS.md: it is bounded, runs only inside one send, and never ticks, renews or reschedules anything. A Reel is not
/// checked here: its video is prepared ahead and read once at its time.
/// </summary>
internal static class InstagramContainerReadiness
{
    public const int MaxChecks = 5;

    public static readonly TimeSpan DefaultDelay = TimeSpan.FromSeconds(2);

    /// <summary>Null when the container is ready to publish; otherwise the send's outcome, with why.</summary>
    public static async Task<PublishOutcome?> CheckAsync(
        Reels.Session session, string containerId, string what, string network, TimeSpan delay, CancellationToken ct)
    {
        string? lastCode = null;
        string? lastDetail = null;

        for (var check = 1; check <= MaxChecks; check++)
        {
            var status = await session.Graph.GetAsync(
                Uri.EscapeDataString(containerId),
                session.Token,
                [new KeyValuePair<string, string>("fields", "status_code,status")],
                ct).ConfigureAwait(false);

            if (!status.IsSuccess)
            {
                await session.MarkIfAuthRefusedAsync(status.ErrorCode, status.Error, ct).ConfigureAwait(false);
                return PublishFailures.NotSent($"Instagram did not say whether the {what} was ready. {status.Error}");
            }

            lastCode = Reels.StringOf(status.Value, "status_code");
            lastDetail = Reels.StringOf(status.Value, "status") is { } said ? $": {said}" : string.Empty;

            switch (lastCode)
            {
                case "FINISHED":
                    return null;
                case "ERROR" or "EXPIRED":
                    return PublishFailures.Rejected($"Instagram could not prepare the {what} ({lastCode}{lastDetail}).");
                case "PUBLISHED":
                    return PublishFailures.MaybeSent(network, $"Instagram says the {what} container was published already.");
            }

            if (check < MaxChecks && delay > TimeSpan.Zero)
                await Task.Delay(delay, ct).ConfigureAwait(false);
        }

        return PublishFailures.StillProcessing(
            $"Instagram had not finished preparing the {what} after {MaxChecks} checks: its status was {lastCode ?? "not given"}{lastDetail}.");
    }
}
