using System.Globalization;
using System.Net;
using System.Text;
using GeekApplication.Interfaces.Assessment;
using GeekApplication.Interfaces.Voice;
using GeekApplication.Models.Assessment;
using GeekApplication.Models.Voice;
using GeekApplication.Results;

namespace GeekAPI.Services.Assessment;

public sealed record EmailSequenceResult(
    AssessmentSubmissionRecord Submission,
    IReadOnlyList<EmailDeliveryRecord> Deliveries);

public sealed record UnsubscribeResult(
    Guid SubmissionId,
    DateTimeOffset UnsubscribedAt,
    int CancelledCount);

/// <summary>
/// Orchestrates the 3-part AI Readiness &amp; ROI Assessment email sequence (Step 1 immediate full report + Starter Prompt Pack,
/// Step 2 Day 3 South Florida SMB case study, Step 3 Day 7 booking-agnostic safety-net follow-up) and one-click unsubscribe
/// cancellation via Resend. Strictly idempotent per (submissionId, step) and never logs visitor email addresses or message bodies.
/// </summary>
public sealed class AssessmentEmailSequenceService(
    IAssessmentStore store,
    IEmailSender emailSender,
    TimeProvider clock,
    ILogger<AssessmentEmailSequenceService> logger)
{
    private const string DefaultPublicBaseUrl = "https://geekatyourspot.com";
    private const string StatusSent = "sent";
    private const string StatusScheduled = "scheduled";
    private const string StatusFailed = "failed";

    public async Task<Result<EmailSequenceResult>> EnqueueSequenceAsync(
        Guid submissionId,
        string email,
        string publicBaseUrl,
        CancellationToken ct = default)
    {
        if (submissionId == Guid.Empty)
            return Result<EmailSequenceResult>.Failure("Submission id is required.", "invalid_request");
        if (string.IsNullOrWhiteSpace(email))
            return Result<EmailSequenceResult>.Failure("Email address is required.", "invalid_request");

        var trimmedEmail = email.Trim();
        var baseUrl = string.IsNullOrWhiteSpace(publicBaseUrl)
            ? DefaultPublicBaseUrl
            : publicBaseUrl.Trim().TrimEnd('/');

        var attachResult = await store.AttachEmailAsync(submissionId, trimmedEmail, ct).ConfigureAwait(false);
        if (!attachResult.IsSuccess)
            return PropagateFailure<AssessmentSubmissionRecord, EmailSequenceResult>(attachResult);

        var submission = attachResult.Value!;

        var existingResult = await store.GetEmailDeliveriesAsync(submissionId, ct).ConfigureAwait(false);
        if (!existingResult.IsSuccess)
            return PropagateFailure<IReadOnlyList<EmailDeliveryRecord>, EmailSequenceResult>(existingResult);

        var existingDeliveries = existingResult.Value!.ToList();
        if (submission.UnsubscribedAt is not null)
        {
            logger.LogInformation("Skipping assessment email sequence for submission {SubmissionId}: already unsubscribed.", submissionId);
            return Result<EmailSequenceResult>.Success(new EmailSequenceResult(submission, existingDeliveries));
        }

        var completedSteps = existingDeliveries
            .Where(d => string.Equals(d.Status, StatusSent, StringComparison.OrdinalIgnoreCase)
                || string.Equals(d.Status, StatusScheduled, StringComparison.OrdinalIgnoreCase))
            .Select(d => d.Step)
            .ToHashSet();

        if (completedSteps.Contains(1) && completedSteps.Contains(2) && completedSteps.Contains(3))
        {
            logger.LogInformation("Skipping assessment email sequence for submission {SubmissionId}: all 3 steps already recorded.", submissionId);
            return Result<EmailSequenceResult>.Success(new EmailSequenceResult(submission, existingDeliveries));
        }

        var promptsResult = await store.GetPromptsAsync(submission.Department, submission.ReadinessTier, onScreenOnly: false, ct).ConfigureAwait(false);
        if (!promptsResult.IsSuccess)
            return PropagateFailure<IReadOnlyList<PromptTemplateRecord>, EmailSequenceResult>(promptsResult);

        var offersResult = await store.GetOffersAsync(submission.RecommendedTrack, submission.Department, submission.ReadinessTier, ct).ConfigureAwait(false);
        if (!offersResult.IsSuccess)
            return PropagateFailure<IReadOnlyList<RecommendationOfferRecord>, EmailSequenceResult>(offersResult);

        var prompts = promptsResult.Value!;
        var offers = offersResult.Value!;
        var primaryOffer = offers.FirstOrDefault();

        var now = clock.GetUtcNow();
        var day3 = now.AddDays(3);
        var day7 = now.AddDays(7);
        var unsubscribeUrl = $"{baseUrl}/assessment/unsubscribe?token={submission.UnsubscribeToken}";

        var steps = new (int Step, DateTimeOffset ScheduledFor, DateTimeOffset? ScheduledAt, EmailMessage Message)[]
        {
            (1, now, null, BuildStep1ReportEmail(trimmedEmail, submission, prompts, primaryOffer, baseUrl)),
            (2, day3, day3, BuildStep2CaseStudyEmail(trimmedEmail, submission, primaryOffer, baseUrl, unsubscribeUrl, day3)),
            (3, day7, day7, BuildStep3FollowUpEmail(trimmedEmail, submission, primaryOffer, baseUrl, unsubscribeUrl, day7)),
        };

        var deliveriesByStep = existingDeliveries.ToDictionary(d => d.Step);

        foreach (var (step, scheduledFor, scheduledAt, message) in steps)
        {
            if (completedSteps.Contains(step))
                continue;

            var sendResult = await emailSender.SendAsync(message, ct).ConfigureAwait(false);
            var status = sendResult.IsSuccess
                ? (scheduledAt is null ? StatusSent : StatusScheduled)
                : StatusFailed;
            var providerMessageId = sendResult.IsSuccess ? sendResult.Value : null;

            if (sendResult.IsSuccess)
            {
                logger.LogInformation(
                    "Assessment email step {Step} recorded as {Status} for submission {SubmissionId} (messageId={MessageId}).",
                    step, status, submissionId, providerMessageId);
            }
            else
            {
                logger.LogWarning(
                    "Assessment email step {Step} failed for submission {SubmissionId} (errorCode={ErrorCode}).",
                    step, submissionId, sendResult.ErrorCode);
            }

            var recordResult = await store.RecordEmailDeliveryAsync(
                new RecordEmailDeliveryCommand(submissionId, step, scheduledFor, providerMessageId, status),
                ct).ConfigureAwait(false);

            if (recordResult.IsSuccess)
                deliveriesByStep[step] = recordResult.Value!;
        }

        var finalDeliveries = deliveriesByStep.Values.OrderBy(d => d.Step).ToList();
        return Result<EmailSequenceResult>.Success(new EmailSequenceResult(submission, finalDeliveries));
    }

    public async Task<Result<UnsubscribeResult>> UnsubscribeAsync(
        Guid unsubscribeToken,
        CancellationToken ct = default)
    {
        if (unsubscribeToken == Guid.Empty)
            return Result<UnsubscribeResult>.Failure("Unsubscribe token is required.", "invalid_request");

        var unsubResult = await store.UnsubscribeByTokenAsync(unsubscribeToken, ct).ConfigureAwait(false);
        if (!unsubResult.IsSuccess)
            return PropagateFailure<AssessmentSubmissionRecord, UnsubscribeResult>(unsubResult);

        var submission = unsubResult.Value!;
        var unsubscribedAt = submission.UnsubscribedAt ?? clock.GetUtcNow();

        var deliveriesResult = await store.GetEmailDeliveriesAsync(submission.Id, ct).ConfigureAwait(false);
        if (!deliveriesResult.IsSuccess)
        {
            logger.LogWarning(
                "Unsubscribed submission {SubmissionId} but failed to load email deliveries for cancellation.",
                submission.Id);
            return Result<UnsubscribeResult>.Success(new UnsubscribeResult(submission.Id, unsubscribedAt, 0));
        }

        var cancelledCount = 0;
        foreach (var delivery in deliveriesResult.Value!)
        {
            if (!string.Equals(delivery.Status, StatusScheduled, StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.IsNullOrWhiteSpace(delivery.ProviderMessageId))
                continue;

            var cancelResult = await emailSender.CancelAsync(delivery.ProviderMessageId, ct).ConfigureAwait(false);
            if (cancelResult.IsSuccess)
            {
                cancelledCount++;
                logger.LogInformation(
                    "Cancelled scheduled assessment email step {Step} for submission {SubmissionId} (messageId={MessageId}).",
                    delivery.Step, submission.Id, delivery.ProviderMessageId);
            }
            else
            {
                logger.LogWarning(
                    "Could not cancel scheduled assessment email step {Step} for submission {SubmissionId} (messageId={MessageId}, errorCode={ErrorCode}); continuing unsubscribe.",
                    delivery.Step, submission.Id, delivery.ProviderMessageId, cancelResult.ErrorCode);
            }
        }

        return Result<UnsubscribeResult>.Success(new UnsubscribeResult(submission.Id, unsubscribedAt, cancelledCount));
    }

    private static EmailMessage BuildStep1ReportEmail(
        string email,
        AssessmentSubmissionRecord submission,
        IReadOnlyList<PromptTemplateRecord> prompts,
        RecommendationOfferRecord? primaryOffer,
        string baseUrl)
    {
        var departmentLabel = FormatDepartment(submission.Department);
        var savingsFormatted = submission.EstimatedMonthlySavingsUsd.ToString("N0", CultureInfo.InvariantCulture);
        var greeting = string.IsNullOrWhiteSpace(submission.BusinessName)
            ? "Hi there,"
            : $"Hi {submission.BusinessName} team,";

        var ctaUrl = primaryOffer?.TargetUrl ?? $"{baseUrl}/assessment";
        var ctaLabel = primaryOffer?.CtaLabel ?? "Explore Your Recommended Next Step";
        var offerTitle = primaryOffer?.Title ?? "Your Personalized AI Next Step";
        var offerSummary = primaryOffer?.Summary ?? "Review your tailored roadmap and start capturing your weekly time savings.";

        var text = new StringBuilder();
        text.AppendLine(greeting);
        text.AppendLine();
        text.AppendLine("Here is your full AI Opportunity Report & Starter Prompt Pack from Geek At Your Spot.");
        text.AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"AI Readiness Score: {submission.ReadinessScore}/100 ({submission.ReadinessTier})");
        text.AppendLine(CultureInfo.InvariantCulture, $"Focus Department: {departmentLabel}");
        text.AppendLine(CultureInfo.InvariantCulture, $"Estimated Monthly Savings Potential: ${savingsFormatted}/month");
        text.AppendLine();
        text.AppendLine("=== Your Starter Prompt Pack ===");
        if (prompts.Count == 0)
        {
            text.AppendLine("Use your highest-volume weekly repetitive workflow as your first AI pilot this week.");
        }
        else
        {
            for (var i = 0; i < prompts.Count; i++)
            {
                var p = prompts[i];
                text.AppendLine(CultureInfo.InvariantCulture, $"{i + 1}. {p.Title} (Recommended tool: {p.RecommendedToolHint})");
                text.AppendLine(p.PromptText);
                text.AppendLine();
            }
        }

        text.AppendLine("=== Recommended Next Step ===");
        text.AppendLine(offerTitle);
        text.AppendLine(offerSummary);
        text.AppendLine(CultureInfo.InvariantCulture, $"{ctaLabel}: {ctaUrl}");
        text.AppendLine();
        text.AppendLine("— The Geek At Your Spot Team");

        var html = new StringBuilder();
        html.Append("<div style=\"font-family:Arial,sans-serif;max-width:640px;margin:0 auto;color:#111827;line-height:1.6;\">");
        html.Append("<p>").Append(HtmlEncode(greeting)).Append("</p>");
        html.Append("<p>Here is your full <strong>AI Opportunity Report &amp; Starter Prompt Pack</strong> from Geek At Your Spot.</p>");
        html.Append("<div style=\"background:#f3f4f6;padding:16px;border-radius:8px;margin:16px 0;\">");
        html.Append("<p style=\"margin:4px 0;\"><strong>AI Readiness Score:</strong> ")
            .Append(submission.ReadinessScore.ToString(CultureInfo.InvariantCulture))
            .Append("/100 (").Append(HtmlEncode(submission.ReadinessTier.ToString())).Append(")</p>");
        html.Append("<p style=\"margin:4px 0;\"><strong>Focus Department:</strong> ").Append(HtmlEncode(departmentLabel)).Append("</p>");
        html.Append("<p style=\"margin:4px 0;\"><strong>Estimated Monthly Savings Potential:</strong> $").Append(HtmlEncode(savingsFormatted)).Append("/month</p>");
        html.Append("</div>");

        html.Append("<h2>Your Starter Prompt Pack</h2>");
        foreach (var p in prompts)
        {
            html.Append("<div style=\"border:1px solid #e5e7eb;border-radius:8px;padding:12px;margin-bottom:12px;\">");
            html.Append("<h3 style=\"margin:0 0 4px 0;\">").Append(HtmlEncode(p.Title)).Append("</h3>");
            html.Append("<p style=\"margin:0 0 8px 0;font-size:13px;color:#4b5563;\">Recommended tool: ").Append(HtmlEncode(p.RecommendedToolHint)).Append("</p>");
            html.Append("<pre style=\"white-space:pre-wrap;background:#f9fafb;padding:10px;border-radius:6px;font-family:monospace;font-size:13px;\">")
                .Append(HtmlEncode(p.PromptText)).Append("</pre>");
            html.Append("</div>");
        }

        html.Append("<h2>Recommended Next Step</h2>");
        html.Append("<p><strong>").Append(HtmlEncode(offerTitle)).Append("</strong></p>");
        html.Append("<p>").Append(HtmlEncode(offerSummary)).Append("</p>");
        html.Append("<p><a href=\"").Append(HtmlEncode(ctaUrl))
            .Append("\" style=\"display:inline-block;background:#2563eb;color:#ffffff;padding:12px 20px;border-radius:6px;text-decoration:none;font-weight:bold;\">")
            .Append(HtmlEncode(ctaLabel)).Append("</a></p>");
        html.Append("<p>— The Geek At Your Spot Team</p>");
        html.Append("</div>");

        var subject = string.Create(
            CultureInfo.InvariantCulture,
            $"Your AI Opportunity Report: {submission.ReadinessScore}/100 ({submission.ReadinessTier}) — ~${savingsFormatted}/mo potential");

        return new EmailMessage(email, subject, text.ToString(), html.ToString(), Purpose: "assessment-report-step-1")
        {
            ScheduledAt = null,
        };
    }

    private static EmailMessage BuildStep2CaseStudyEmail(
        string email,
        AssessmentSubmissionRecord submission,
        RecommendationOfferRecord? primaryOffer,
        string baseUrl,
        string unsubscribeUrl,
        DateTimeOffset scheduledAt)
    {
        var (headline, story) = GetSouthFloridaCaseStudy(submission.Department);
        var savingsFormatted = submission.EstimatedMonthlySavingsUsd.ToString("N0", CultureInfo.InvariantCulture);
        var ctaUrl = primaryOffer?.TargetUrl ?? $"{baseUrl}/assessment";
        var ctaLabel = primaryOffer?.CtaLabel ?? "See How It Works";

        var text = new StringBuilder();
        text.AppendLine(headline);
        text.AppendLine();
        text.AppendLine(story);
        text.AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"Based on your assessment, you have an estimated ${savingsFormatted}/month in recoverable team time sitting in the same area.");
        text.AppendLine(CultureInfo.InvariantCulture, $"{ctaLabel}: {ctaUrl}");
        text.AppendLine();
        text.AppendLine("— The Geek At Your Spot Team");
        text.AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"Unsubscribe from follow-up emails: {unsubscribeUrl}");

        var html = new StringBuilder();
        html.Append("<div style=\"font-family:Arial,sans-serif;max-width:640px;margin:0 auto;color:#111827;line-height:1.6;\">");
        html.Append("<h2>").Append(HtmlEncode(headline)).Append("</h2>");
        html.Append("<p>").Append(HtmlEncode(story)).Append("</p>");
        html.Append("<p>Based on your assessment, you have an estimated <strong>$")
            .Append(HtmlEncode(savingsFormatted))
            .Append("/month</strong> in recoverable team time sitting in the same area.</p>");
        html.Append("<p><a href=\"").Append(HtmlEncode(ctaUrl))
            .Append("\" style=\"display:inline-block;background:#2563eb;color:#ffffff;padding:12px 20px;border-radius:6px;text-decoration:none;font-weight:bold;\">")
            .Append(HtmlEncode(ctaLabel)).Append("</a></p>");
        html.Append("<p>— The Geek At Your Spot Team</p>");
        html.Append("<hr style=\"border:none;border-top:1px solid #e5e7eb;margin:24px 0;\" />");
        html.Append("<p style=\"font-size:12px;color:#6b7280;\">Don't want follow-up emails? <a href=\"")
            .Append(HtmlEncode(unsubscribeUrl)).Append("\">Unsubscribe with one click</a>.</p>");
        html.Append("</div>");

        return new EmailMessage(email, headline, text.ToString(), html.ToString(), Purpose: "assessment-case-study-step-2")
        {
            ScheduledAt = scheduledAt,
        };
    }

    private static EmailMessage BuildStep3FollowUpEmail(
        string email,
        AssessmentSubmissionRecord submission,
        RecommendationOfferRecord? primaryOffer,
        string baseUrl,
        string unsubscribeUrl,
        DateTimeOffset scheduledAt)
    {
        const string subject = "Want us to set this up for you instead?";
        var savingsFormatted = submission.EstimatedMonthlySavingsUsd.ToString("N0", CultureInfo.InvariantCulture);
        var ctaUrl = primaryOffer?.TargetUrl ?? $"{baseUrl}/assessment";
        var ctaLabel = primaryOffer?.CtaLabel ?? "Book Your Setup Call";

        var text = new StringBuilder();
        text.AppendLine("Want us to set this up for you instead?");
        text.AppendLine();
        text.AppendLine("Already booked a call with us? Feel free to ignore this email — we're looking forward to speaking with you.");
        text.AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"If you haven't had time to roll out your Starter Prompt Pack yet, our team can configure the workflow for you so you start capturing your estimated ${savingsFormatted}/month in time savings without losing another week.");
        text.AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"{ctaLabel}: {ctaUrl}");
        text.AppendLine();
        text.AppendLine("— The Geek At Your Spot Team");
        text.AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"Unsubscribe from follow-up emails: {unsubscribeUrl}");

        var html = new StringBuilder();
        html.Append("<div style=\"font-family:Arial,sans-serif;max-width:640px;margin:0 auto;color:#111827;line-height:1.6;\">");
        html.Append("<h2>Want us to set this up for you instead?</h2>");
        html.Append("<p><em>Already booked a call with us? Feel free to ignore this email — we're looking forward to speaking with you.</em></p>");
        html.Append("<p>If you haven't had time to roll out your Starter Prompt Pack yet, our team can configure the workflow for you so you start capturing your estimated <strong>$")
            .Append(HtmlEncode(savingsFormatted))
            .Append("/month</strong> in time savings without losing another week.</p>");
        html.Append("<p><a href=\"").Append(HtmlEncode(ctaUrl))
            .Append("\" style=\"display:inline-block;background:#2563eb;color:#ffffff;padding:12px 20px;border-radius:6px;text-decoration:none;font-weight:bold;\">")
            .Append(HtmlEncode(ctaLabel)).Append("</a></p>");
        html.Append("<p>— The Geek At Your Spot Team</p>");
        html.Append("<hr style=\"border:none;border-top:1px solid #e5e7eb;margin:24px 0;\" />");
        html.Append("<p style=\"font-size:12px;color:#6b7280;\">Don't want follow-up emails? <a href=\"")
            .Append(HtmlEncode(unsubscribeUrl)).Append("\">Unsubscribe with one click</a>.</p>");
        html.Append("</div>");

        return new EmailMessage(email, subject, text.ToString(), html.ToString(), Purpose: "assessment-followup-step-3")
        {
            ScheduledAt = scheduledAt,
        };
    }

    private static (string Headline, string Story) GetSouthFloridaCaseStudy(AssessmentDepartment department) => department switch
    {
        AssessmentDepartment.CustomerService => (
            "How a South Florida service business stopped losing leads to missed calls",
            "A Boca Raton home-services team was missing 25% of inbound calls while technicians were on job sites. By pairing AI call intake with instant SMS follow-up, they cut response times from 4 hours to under 60 seconds and recovered over 12 hours of front-desk time every week."
        ),
        AssessmentDepartment.Marketing => (
            "How a South Florida SMB turned 15 minutes a week into a full content engine",
            "A Fort Lauderdale multi-location local business struggled to stay consistent across email, Google Business Profile, and social media. Using a repeatable AI prompt workflow built around one 15-minute weekly voice note, they now publish 4x more local content while saving 10+ hours every week."
        ),
        AssessmentDepartment.Accounting => (
            "How a Palm Beach County contractor cut 14 hours/week of bookkeeping busywork",
            "A South Florida specialty contractor was buried in manual invoice entry, receipt matching, and Friday afternoon cash-flow spreadsheets. With an automated AI intake and categorization workflow, they eliminated 14 hours of manual reconciliation per week and closed their books twice as fast."
        ),
        AssessmentDepartment.Operations => (
            "How a South Florida operations team automated dispatch & vendor follow-ups",
            "A Miami-Dade field-service operator was juggling job schedules, crew notes, and vendor updates across text messages and spreadsheets. By connecting their intake forms and daily dispatch summaries with AI automation, they reclaimed 15+ hours a week and cut scheduling errors in half."
        ),
        _ => (
            "How a South Florida SMB reclaimed 12+ hours a week with practical AI",
            "A local South Florida small business started with a single repetitive weekly bottleneck, automated the handoffs with practical AI tools, and freed up over 12 hours of owner and staff time every week."
        ),
    };

    private static string FormatDepartment(AssessmentDepartment department) => department switch
    {
        AssessmentDepartment.CustomerService => "Customer Service",
        AssessmentDepartment.Marketing => "Marketing",
        AssessmentDepartment.Accounting => "Accounting",
        AssessmentDepartment.Operations => "Operations",
        _ => department.ToString(),
    };

    private static string HtmlEncode(string value) => WebUtility.HtmlEncode(value);

    private static Result<TOut> PropagateFailure<TIn, TOut>(Result<TIn> source)
    {
        var error = source.Error ?? "Operation failed.";
        if (source.Status == ResultStatus.NotFound)
            return Result<TOut>.NotFound(error);

        return source.ErrorCode is not null
            ? Result<TOut>.Failure(error, source.ErrorCode)
            : Result<TOut>.Failure(error);
    }
}
