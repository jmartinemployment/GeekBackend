using GeekAPI.Services.Assessment;
using GeekApplication.Interfaces.Assessment;
using GeekApplication.Interfaces.Voice;
using GeekApplication.Models.Assessment;
using GeekApplication.Models.Voice;
using GeekApplication.Results;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeekBackend.Tests.Assessment;

public sealed class AssessmentEmailSequenceServiceTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 16, 15, 0, 0, TimeSpan.Zero);

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class FakeEmailSender : IEmailSender
    {
        public List<EmailMessage> Sent { get; } = [];
        public List<string> CancelledMessageIds { get; } = [];
        public Func<EmailMessage, int, Result<string>>? OnSend { get; init; }
        public Func<string, Result<bool>>? OnCancel { get; init; }

        public Task<Result<string>> SendAsync(EmailMessage message, CancellationToken ct = default)
        {
            Sent.Add(message);
            var index = Sent.Count;
            var result = OnSend is not null
                ? OnSend(message, index)
                : Result<string>.Success($"re_msg_{index}");
            return Task.FromResult(result);
        }

        public Task<Result<bool>> CancelAsync(string messageId, CancellationToken ct = default)
        {
            CancelledMessageIds.Add(messageId);
            var result = OnCancel is not null
                ? OnCancel(messageId)
                : Result<bool>.Success(true);
            return Task.FromResult(result);
        }
    }

    private sealed class InMemoryAssessmentStore : IAssessmentStore
    {
        public Dictionary<Guid, AssessmentSubmissionRecord> Submissions { get; } = [];
        public List<EmailDeliveryRecord> Deliveries { get; } = [];
        public List<PromptTemplateRecord> Prompts { get; } = [];
        public List<RecommendationOfferRecord> Offers { get; } = [];
        public bool? LastPromptsOnScreenOnly { get; private set; }
        public int UnsubscribeCallCount { get; private set; }

        public Task<Result<AssessmentSubmissionRecord>> CreateSubmissionAsync(CreateAssessmentSubmissionCommand command, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<Result<AssessmentSubmissionRecord>> GetSubmissionAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult(Submissions.TryGetValue(id, out var s)
                ? Result<AssessmentSubmissionRecord>.Success(s)
                : Result<AssessmentSubmissionRecord>.NotFound("Not found."));

        public Task<Result<IReadOnlyList<RecommendationOfferRecord>>> GetOffersAsync(
            MonetizationTrack track, AssessmentDepartment department, ReadinessTier tier, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<RecommendationOfferRecord>>.Success(
                Offers.Where(o => o.Track == track && o.Department == department && o.ReadinessTier == tier).ToList()));

        public Task<Result<IReadOnlyList<PromptTemplateRecord>>> GetPromptsAsync(
            AssessmentDepartment department, ReadinessTier tier, bool onScreenOnly = true, CancellationToken ct = default)
        {
            LastPromptsOnScreenOnly = onScreenOnly;
            var matched = Prompts
                .Where(p => p.Department == department && p.ReadinessTier == tier && (!onScreenOnly || p.IsOnScreen))
                .ToList();
            return Task.FromResult(Result<IReadOnlyList<PromptTemplateRecord>>.Success(matched));
        }

        public Task<Result<bool>> HasActiveProprietarySaasAsync(AssessmentDepartment department, CancellationToken ct = default) =>
            Task.FromResult(Result<bool>.Success(false));

        public Task<Result<bool>> TrackClickAsync(Guid submissionId, string offerSlug, CancellationToken ct = default) =>
            Task.FromResult(Result<bool>.Success(true));

        public Task<Result<AssessmentSubmissionRecord>> AttachEmailAsync(Guid submissionId, string email, CancellationToken ct = default)
        {
            if (!Submissions.TryGetValue(submissionId, out var current))
                return Task.FromResult(Result<AssessmentSubmissionRecord>.NotFound("Submission not found."));

            var updated = current with
            {
                Email = email.Trim(),
                EmailCapturedAt = current.EmailCapturedAt ?? FixedNow,
            };
            Submissions[submissionId] = updated;
            return Task.FromResult(Result<AssessmentSubmissionRecord>.Success(updated));
        }

        public Task<Result<EmailDeliveryRecord>> RecordEmailDeliveryAsync(RecordEmailDeliveryCommand command, CancellationToken ct = default)
        {
            var index = Deliveries.FindIndex(d => d.SubmissionId == command.SubmissionId && d.Step == command.Step);
            if (index >= 0)
            {
                var existing = Deliveries[index];
                if (string.Equals(existing.Status, "sent", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(existing.Status, "scheduled", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(existing.Status, "cancelled", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(Result<EmailDeliveryRecord>.Success(existing));
                }

                var updated = existing with
                {
                    ScheduledFor = command.ScheduledFor,
                    ProviderMessageId = string.IsNullOrWhiteSpace(command.ProviderMessageId) ? null : command.ProviderMessageId.Trim(),
                    Status = command.Status.Trim(),
                };
                Deliveries[index] = updated;
                return Task.FromResult(Result<EmailDeliveryRecord>.Success(updated));
            }

            var record = new EmailDeliveryRecord(
                Id: Guid.NewGuid(),
                SubmissionId: command.SubmissionId,
                Step: command.Step,
                ScheduledFor: command.ScheduledFor,
                ProviderMessageId: string.IsNullOrWhiteSpace(command.ProviderMessageId) ? null : command.ProviderMessageId.Trim(),
                Status: command.Status.Trim(),
                CreatedAt: FixedNow);
            Deliveries.Add(record);
            return Task.FromResult(Result<EmailDeliveryRecord>.Success(record));
        }

        public Task<Result<IReadOnlyList<EmailDeliveryRecord>>> GetEmailDeliveriesAsync(Guid submissionId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<EmailDeliveryRecord>>.Success(
                Deliveries.Where(d => d.SubmissionId == submissionId).OrderBy(d => d.Step).ToList()));

        public Task<Result<AssessmentSubmissionRecord>> UnsubscribeByTokenAsync(Guid unsubscribeToken, CancellationToken ct = default)
        {
            UnsubscribeCallCount++;
            var match = Submissions.Values.FirstOrDefault(s => s.UnsubscribeToken == unsubscribeToken);
            if (match is null)
                return Task.FromResult(Result<AssessmentSubmissionRecord>.NotFound("Unsubscribe token not found."));

            var updated = match with { UnsubscribedAt = match.UnsubscribedAt ?? FixedNow };
            Submissions[match.Id] = updated;
            return Task.FromResult(Result<AssessmentSubmissionRecord>.Success(updated));
        }
    }

    private static (InMemoryAssessmentStore Store, AssessmentSubmissionRecord Submission) SeedStore(
        AssessmentDepartment department = AssessmentDepartment.CustomerService,
        ReadinessTier tier = ReadinessTier.Intermediate,
        MonetizationTrack track = MonetizationTrack.ProprietarySaaS)
    {
        var store = new InMemoryAssessmentStore();
        var submission = new AssessmentSubmissionRecord(
            Id: Guid.NewGuid(),
            CreatedAt: FixedNow.AddMinutes(-5),
            SourceChannel: "youtube",
            CampaignOrVideoId: "vid-123",
            DeviceType: "desktop",
            BusinessName: "Palm Beach Plumbing",
            Department: department,
            AnswersJson: "{}",
            ReadinessScore: 68,
            ReadinessTier: tier,
            EstimatedMonthlySavingsUsd: 1169,
            RecommendedTrack: track,
            Email: null,
            EmailCapturedAt: null,
            UnsubscribeToken: Guid.NewGuid(),
            UnsubscribedAt: null,
            ClickedCta: false,
            ClickedOfferSlug: null,
            ClickedAt: null);
        store.Submissions[submission.Id] = submission;

        store.Prompts.Add(new PromptTemplateRecord(
            Guid.NewGuid(), "prompt-1", department, tier,
            "Missed-Call SMS Follow-Up",
            "Write a friendly 2-sentence SMS to a missed caller for Palm Beach Plumbing.",
            "ChatGPT or Claude", IsOnScreen: true, SortOrder: 1, IsActive: true));
        store.Prompts.Add(new PromptTemplateRecord(
            Guid.NewGuid(), "prompt-2", department, tier,
            "Email-Only After-Hours Triage",
            "Classify urgent vs routine service requests from voicemail transcripts.",
            "Claude Projects", IsOnScreen: false, SortOrder: 2, IsActive: true));

        store.Offers.Add(new RecommendationOfferRecord(
            Guid.NewGuid(), "cs-intermediate-geek-receptionist", track, department, tier,
            "Geek-Receptionist — 24/7 AI Front Desk",
            "Answer every inbound call and book appointments automatically.",
            "Start Geek-Receptionist Setup",
            "https://geekatyourspot.com/receptionist/onboarding?tier=intermediate",
            SortOrder: 1, IsActive: true));

        return (store, submission);
    }

    [Fact]
    public async Task EnqueueSequenceAsync_sends_step1_immediately_and_schedules_step2_day3_and_step3_day7()
    {
        var (store, submission) = SeedStore();
        var sender = new FakeEmailSender();
        var service = new AssessmentEmailSequenceService(
            store, sender, new FixedTimeProvider(FixedNow), NullLogger<AssessmentEmailSequenceService>.Instance);

        var result = await service.EnqueueSequenceAsync(
            submission.Id, "owner@palmbeachplumbing.test", "https://geekatyourspot.com/");

        Assert.True(result.IsSuccess);
        Assert.Equal(false, store.LastPromptsOnScreenOnly);
        Assert.Equal(3, sender.Sent.Count);

        var expectedUnsubUrl = $"https://geekatyourspot.com/assessment/unsubscribe?token={submission.UnsubscribeToken}";

        // Step 1: immediate report with score, tier, monthly savings, full prompt pack, primary CTA
        var step1 = sender.Sent[0];
        Assert.Equal("owner@palmbeachplumbing.test", step1.To);
        Assert.Null(step1.ScheduledAt);
        Assert.Contains("68", step1.TextBody);
        Assert.Contains("Intermediate", step1.TextBody);
        Assert.Contains("1,169", step1.TextBody);
        Assert.Contains("Missed-Call SMS Follow-Up", step1.TextBody);
        Assert.Contains("Email-Only After-Hours Triage", step1.TextBody);
        Assert.Contains("https://geekatyourspot.com/receptionist/onboarding?tier=intermediate", step1.TextBody);

        // Step 2: Day 3 case study + unsubscribe link
        var step2 = sender.Sent[1];
        Assert.Equal(FixedNow.AddDays(3), step2.ScheduledAt);
        Assert.Contains("South Florida", step2.TextBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(expectedUnsubUrl, step2.TextBody);
        Assert.Contains(expectedUnsubUrl, step2.HtmlBody);

        // Step 3: Day 7 booking-agnostic safety-net pitch + unsubscribe link
        var step3 = sender.Sent[2];
        Assert.Equal(FixedNow.AddDays(7), step3.ScheduledAt);
        Assert.Contains("Want us to set this up for you instead?", step3.TextBody);
        Assert.Contains("Already booked a call with us?", step3.TextBody);
        Assert.Contains(expectedUnsubUrl, step3.TextBody);
        Assert.Contains(expectedUnsubUrl, step3.HtmlBody);

        // Recorded deliveries
        Assert.Equal(3, store.Deliveries.Count);
        Assert.Equal("sent", store.Deliveries.Single(d => d.Step == 1).Status);
        Assert.Equal("scheduled", store.Deliveries.Single(d => d.Step == 2).Status);
        Assert.Equal("scheduled", store.Deliveries.Single(d => d.Step == 3).Status);
        Assert.Equal("re_msg_1", store.Deliveries.Single(d => d.Step == 1).ProviderMessageId);
        Assert.Equal("re_msg_2", store.Deliveries.Single(d => d.Step == 2).ProviderMessageId);
        Assert.Equal("re_msg_3", store.Deliveries.Single(d => d.Step == 3).ProviderMessageId);
    }

    [Fact]
    public async Task EnqueueSequenceAsync_is_idempotent_and_skips_already_sent_or_scheduled_steps()
    {
        var (store, submission) = SeedStore();
        var sender = new FakeEmailSender();
        var service = new AssessmentEmailSequenceService(
            store, sender, new FixedTimeProvider(FixedNow), NullLogger<AssessmentEmailSequenceService>.Instance);

        var first = await service.EnqueueSequenceAsync(
            submission.Id, "owner@palmbeachplumbing.test", "https://geekatyourspot.com");
        Assert.True(first.IsSuccess);
        Assert.Equal(3, sender.Sent.Count);

        var second = await service.EnqueueSequenceAsync(
            submission.Id, "owner@palmbeachplumbing.test", "https://geekatyourspot.com");
        Assert.True(second.IsSuccess);

        // Zero duplicate Resend calls
        Assert.Equal(3, sender.Sent.Count);
        Assert.Equal(3, store.Deliveries.Count);
    }

    [Fact]
    public async Task UnsubscribeAsync_marks_unsubscribed_cancels_scheduled_steps_skips_sent_step1_and_tolerates_cancel_failure()
    {
        var (store, submission) = SeedStore();
        var sender = new FakeEmailSender
        {
            OnCancel = id => id == "re_msg_2"
                ? Result<bool>.Failure("Already cancelled or sent.", "email_send_failed")
                : Result<bool>.Success(true),
        };
        var service = new AssessmentEmailSequenceService(
            store, sender, new FixedTimeProvider(FixedNow), NullLogger<AssessmentEmailSequenceService>.Instance);

        await service.EnqueueSequenceAsync(
            submission.Id, "owner@palmbeachplumbing.test", "https://geekatyourspot.com");

        var unsubResult = await service.UnsubscribeAsync(submission.UnsubscribeToken);

        Assert.True(unsubResult.IsSuccess);
        Assert.Equal(1, store.UnsubscribeCallCount);
        Assert.NotNull(store.Submissions[submission.Id].UnsubscribedAt);

        // Only scheduled steps (2 & 3) attempted; already-sent Step 1 skipped
        Assert.Equal(new[] { "re_msg_2", "re_msg_3" }, sender.CancelledMessageIds);
        Assert.DoesNotContain("re_msg_1", sender.CancelledMessageIds);

        // Succeeded cleanly despite re_msg_2 returning already-cancelled failure
        Assert.Equal(1, unsubResult.Value!.CancelledCount);
    }

    [Fact]
    public async Task UnsubscribeAsync_returns_not_found_for_unknown_token()
    {
        var (store, _) = SeedStore();
        var sender = new FakeEmailSender();
        var service = new AssessmentEmailSequenceService(
            store, sender, new FixedTimeProvider(FixedNow), NullLogger<AssessmentEmailSequenceService>.Instance);

        var result = await service.UnsubscribeAsync(Guid.NewGuid());

        Assert.False(result.IsSuccess);
        Assert.Equal(ResultStatus.NotFound, result.Status);
        Assert.Empty(sender.CancelledMessageIds);
    }

    [Fact]
    public async Task EnqueueSequenceAsync_records_failed_status_when_sender_fails_a_step()
    {
        var (store, submission) = SeedStore();
        var sender = new FakeEmailSender
        {
            OnSend = (_, index) => index == 2
                ? Result<string>.Failure("Resend refused.", "email_send_failed")
                : Result<string>.Success($"re_msg_{index}"),
        };
        var service = new AssessmentEmailSequenceService(
            store, sender, new FixedTimeProvider(FixedNow), NullLogger<AssessmentEmailSequenceService>.Instance);

        var result = await service.EnqueueSequenceAsync(
            submission.Id, "owner@palmbeachplumbing.test", "https://geekatyourspot.com");

        Assert.True(result.IsSuccess);
        Assert.Equal("sent", store.Deliveries.Single(d => d.Step == 1).Status);
        Assert.Equal("failed", store.Deliveries.Single(d => d.Step == 2).Status);
        Assert.Null(store.Deliveries.Single(d => d.Step == 2).ProviderMessageId);
        Assert.Equal("scheduled", store.Deliveries.Single(d => d.Step == 3).Status);
    }

    [Fact]
    public async Task EnqueueSequenceAsync_retry_after_failure_updates_failed_step_and_prevents_duplicates_on_third_call()
    {
        var (store, submission) = SeedStore();
        var sender = new FakeEmailSender
        {
            OnSend = (_, index) => index == 2
                ? Result<string>.Failure("Transient Resend error.", "email_send_failed")
                : Result<string>.Success($"re_msg_{index}"),
        };
        var service = new AssessmentEmailSequenceService(
            store, sender, new FixedTimeProvider(FixedNow), NullLogger<AssessmentEmailSequenceService>.Instance);

        // First call: step 2 fails
        var first = await service.EnqueueSequenceAsync(
            submission.Id, "owner@palmbeachplumbing.test", "https://geekatyourspot.com");
        Assert.True(first.IsSuccess);
        Assert.Equal(3, sender.Sent.Count);
        Assert.Equal("failed", store.Deliveries.Single(d => d.Step == 2).Status);
        Assert.Null(store.Deliveries.Single(d => d.Step == 2).ProviderMessageId);

        // Second call: only step 2 is retried and updated in place
        var second = await service.EnqueueSequenceAsync(
            submission.Id, "owner@palmbeachplumbing.test", "https://geekatyourspot.com");
        Assert.True(second.IsSuccess);
        Assert.Equal(4, sender.Sent.Count);
        Assert.Equal(3, store.Deliveries.Count);
        var updatedStep2 = store.Deliveries.Single(d => d.Step == 2);
        Assert.Equal("scheduled", updatedStep2.Status);
        Assert.Equal("re_msg_4", updatedStep2.ProviderMessageId);
        Assert.Equal("scheduled", second.Value!.Deliveries.Single(d => d.Step == 2).Status);

        // Third call: all 3 steps are sent/scheduled, so zero additional sends occur
        var third = await service.EnqueueSequenceAsync(
            submission.Id, "owner@palmbeachplumbing.test", "https://geekatyourspot.com");
        Assert.True(third.IsSuccess);
        Assert.Equal(4, sender.Sent.Count);
        Assert.Equal(3, store.Deliveries.Count);
    }
}
