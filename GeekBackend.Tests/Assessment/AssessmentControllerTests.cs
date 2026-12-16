using System.Net;
using System.Text;
using System.Text.Json;
using GeekAPI.Controllers.Assessment;
using GeekAPI.HttpClients;
using GeekAPI.Services.Assessment;
using GeekApplication.Interfaces.Assessment;
using GeekApplication.Interfaces.Voice;
using GeekApplication.Models.Assessment;
using GeekApplication.Models.Voice;
using GeekApplication.Results;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeekBackend.Tests.Assessment;

public sealed class AssessmentControllerTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 16, 18, 0, 0, TimeSpan.Zero);

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class FakeEmailSender : IEmailSender
    {
        public List<EmailMessage> Sent { get; } = [];
        public List<string> CancelledMessageIds { get; } = [];
        public Func<EmailMessage, int, Result<string>>? OnSend { get; set; }

        public Task<Result<string>> SendAsync(EmailMessage message, CancellationToken ct = default)
        {
            Sent.Add(message);
            var result = OnSend is not null
                ? OnSend(message, Sent.Count)
                : Result<string>.Success($"re_msg_{Sent.Count}");
            return Task.FromResult(result);
        }

        public Task<Result<bool>> CancelAsync(string messageId, CancellationToken ct = default)
        {
            CancelledMessageIds.Add(messageId);
            return Task.FromResult(Result<bool>.Success(true));
        }
    }

    private sealed class InMemoryAssessmentStore : IAssessmentStore
    {
        public Dictionary<Guid, AssessmentSubmissionRecord> Submissions { get; } = [];
        public List<PromptTemplateRecord> Prompts { get; } = [];
        public List<RecommendationOfferRecord> Offers { get; } = [];
        public List<EmailDeliveryRecord> Deliveries { get; } = [];
        public HashSet<AssessmentDepartment> ActiveProprietaryDepartments { get; } = [];

        public List<AssessmentDepartment> HasProprietaryChecks { get; } = [];
        public List<bool> PromptsOnScreenFlags { get; } = [];
        public CreateAssessmentSubmissionCommand? LastCreateCommand { get; private set; }

        public Task<Result<AssessmentSubmissionRecord>> CreateSubmissionAsync(
            CreateAssessmentSubmissionCommand command,
            CancellationToken ct = default)
        {
            LastCreateCommand = command;
            var record = new AssessmentSubmissionRecord(
                Id: Guid.NewGuid(),
                CreatedAt: FixedNow,
                SourceChannel: command.SourceChannel,
                CampaignOrVideoId: command.CampaignOrVideoId,
                DeviceType: command.DeviceType,
                BusinessName: command.BusinessName,
                Department: command.Department,
                AnswersJson: command.AnswersJson,
                ReadinessScore: command.ReadinessScore,
                ReadinessTier: command.ReadinessTier,
                EstimatedMonthlySavingsUsd: command.EstimatedMonthlySavingsUsd,
                RecommendedTrack: command.RecommendedTrack,
                Email: null,
                EmailCapturedAt: null,
                UnsubscribeToken: Guid.NewGuid(),
                UnsubscribedAt: null,
                ClickedCta: false,
                ClickedOfferSlug: null,
                ClickedAt: null);
            Submissions[record.Id] = record;
            return Task.FromResult(Result<AssessmentSubmissionRecord>.Success(record));
        }

        public Task<Result<AssessmentSubmissionRecord>> GetSubmissionAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult(Submissions.TryGetValue(id, out var found)
                ? Result<AssessmentSubmissionRecord>.Success(found)
                : Result<AssessmentSubmissionRecord>.NotFound("Submission not found."));

        public Task<Result<IReadOnlyList<RecommendationOfferRecord>>> GetOffersAsync(
            MonetizationTrack track,
            AssessmentDepartment department,
            ReadinessTier tier,
            CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<RecommendationOfferRecord>>.Success(
                Offers.Where(o => o.IsActive && o.Track == track && o.Department == department && o.ReadinessTier == tier)
                    .OrderBy(o => o.SortOrder)
                    .ToList()));

        public Task<Result<IReadOnlyList<PromptTemplateRecord>>> GetPromptsAsync(
            AssessmentDepartment department,
            ReadinessTier tier,
            bool onScreenOnly = true,
            CancellationToken ct = default)
        {
            PromptsOnScreenFlags.Add(onScreenOnly);
            var matched = Prompts
                .Where(p => p.IsActive && p.Department == department && p.ReadinessTier == tier && (!onScreenOnly || p.IsOnScreen))
                .OrderBy(p => p.SortOrder)
                .ToList();
            return Task.FromResult(Result<IReadOnlyList<PromptTemplateRecord>>.Success(matched));
        }

        public Task<Result<bool>> HasActiveProprietarySaasAsync(AssessmentDepartment department, CancellationToken ct = default)
        {
            HasProprietaryChecks.Add(department);
            return Task.FromResult(Result<bool>.Success(ActiveProprietaryDepartments.Contains(department)));
        }

        public Task<Result<bool>> TrackClickAsync(Guid submissionId, string offerSlug, CancellationToken ct = default)
        {
            if (!Submissions.TryGetValue(submissionId, out var current))
                return Task.FromResult(Result<bool>.NotFound("Submission not found."));

            Submissions[submissionId] = current with
            {
                ClickedCta = true,
                ClickedOfferSlug = offerSlug,
                ClickedAt = FixedNow,
            };
            return Task.FromResult(Result<bool>.Success(true));
        }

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
                Guid.NewGuid(),
                command.SubmissionId,
                command.Step,
                command.ScheduledFor,
                command.ProviderMessageId,
                command.Status,
                FixedNow);
            Deliveries.Add(record);
            return Task.FromResult(Result<EmailDeliveryRecord>.Success(record));
        }

        public Task<Result<IReadOnlyList<EmailDeliveryRecord>>> GetEmailDeliveriesAsync(Guid submissionId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<EmailDeliveryRecord>>.Success(
                Deliveries.Where(d => d.SubmissionId == submissionId).OrderBy(d => d.Step).ToList()));

        public Task<Result<AssessmentSubmissionRecord>> UnsubscribeByTokenAsync(Guid unsubscribeToken, CancellationToken ct = default)
        {
            var match = Submissions.Values.FirstOrDefault(s => s.UnsubscribeToken == unsubscribeToken);
            if (match is null)
                return Task.FromResult(Result<AssessmentSubmissionRecord>.NotFound("Unsubscribe token not found."));

            var updated = match with { UnsubscribedAt = match.UnsubscribedAt ?? FixedNow };
            Submissions[match.Id] = updated;
            return Task.FromResult(Result<AssessmentSubmissionRecord>.Success(updated));
        }
    }

    private static (AssessmentController Controller, InMemoryAssessmentStore Store, FakeEmailSender EmailSender) CreateSut(
        string? publicSiteUrl = "https://geekatyourspot.com")
    {
        var store = new InMemoryAssessmentStore();
        var sender = new FakeEmailSender();
        var sequenceService = new AssessmentEmailSequenceService(
            store,
            sender,
            new FixedTimeProvider(FixedNow),
            NullLogger<AssessmentEmailSequenceService>.Instance);

        var configValues = new Dictionary<string, string?>();
        if (publicSiteUrl is not null)
            configValues["PUBLIC_SITE_URL"] = publicSiteUrl;

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(configValues)
            .Build();

        var controller = new AssessmentController(
            store,
            sequenceService,
            config,
            NullLogger<AssessmentController>.Instance);

        return (controller, store, sender);
    }

    [Fact]
    public async Task Create_validates_answers_checks_proprietary_saas_persists_and_returns_201_with_on_screen_prompts_and_offers()
    {
        var (controller, store, _) = CreateSut();
        store.ActiveProprietaryDepartments.Add(AssessmentDepartment.CustomerService);

        store.Prompts.Add(new PromptTemplateRecord(
            Guid.NewGuid(), "cs-int-onscreen", AssessmentDepartment.CustomerService, ReadinessTier.Intermediate,
            "Missed-Call SMS Template", "Draft a friendly SMS reply.", "ChatGPT", IsOnScreen: true, SortOrder: 1, IsActive: true));
        store.Prompts.Add(new PromptTemplateRecord(
            Guid.NewGuid(), "cs-int-email-only", AssessmentDepartment.CustomerService, ReadinessTier.Intermediate,
            "Email-Only Escalation Prompt", "Classify urgent tickets.", "Claude", IsOnScreen: false, SortOrder: 2, IsActive: true));

        store.Offers.Add(new RecommendationOfferRecord(
            Guid.NewGuid(), "cs-int-geek-receptionist", MonetizationTrack.ProprietarySaaS, AssessmentDepartment.CustomerService, ReadinessTier.Intermediate,
            "Geek-Receptionist", "24/7 AI phone intake.", "Start Setup", "https://geekatyourspot.com/receptionist", SortOrder: 1, IsActive: true));
        store.Offers.Add(new RecommendationOfferRecord(
            Guid.NewGuid(), "cs-int-affiliate", MonetizationTrack.AffiliateTools, AssessmentDepartment.CustomerService, ReadinessTier.Intermediate,
            "Other Tool", "Affiliate option.", "Try Tool", "https://example.com/tool", SortOrder: 2, IsActive: true));

        var request = new CreateAssessmentRequest(
            Answers: new AssessmentAnswers(
                Department: AssessmentDepartment.CustomerService,
                AiMaturity: "occasional",
                WeeklyHoursLost: "5-15",
                TeamSize: "2-5",
                ToolStack: "disconnected",
                ImplementationPreference: ImplementationPreference.TurnkeySaaS,
                BusinessName: "Boca Air Conditioning"),
            SourceChannel: "YouTube",
            CampaignOrVideoId: "yt-abc123",
            DeviceType: "mobile");

        var result = await controller.Create(request, CancellationToken.None);

        var created = Assert.IsType<CreatedAtActionResult>(result);
        Assert.Equal(201, created.StatusCode);
        var body = Assert.IsType<AssessmentResultResponse>(created.Value);

        Assert.Single(store.HasProprietaryChecks);
        Assert.Equal(AssessmentDepartment.CustomerService, store.HasProprietaryChecks[0]);
        Assert.NotNull(store.LastCreateCommand);
        Assert.Equal("youtube", store.LastCreateCommand!.SourceChannel);
        Assert.Equal(MonetizationTrack.ProprietarySaaS, store.LastCreateCommand.RecommendedTrack);

        Assert.Equal(63, body.ReadinessScore);
        Assert.Equal(ReadinessTier.Intermediate, body.ReadinessTier);
        Assert.Equal(MonetizationTrack.ProprietarySaaS, body.RecommendedTrack);
        Assert.Equal("youtube", body.SourceChannel);
        Assert.False(body.EmailCaptured);

        // Only on-screen prompts returned
        Assert.Equal([true], store.PromptsOnScreenFlags);
        Assert.Single(body.Prompts);
        Assert.Equal("cs-int-onscreen", body.Prompts[0].Slug);

        // Only track-matched offers returned
        Assert.Single(body.Offers);
        Assert.Equal("cs-int-geek-receptionist", body.Offers[0].Slug);
    }

    [Fact]
    public async Task Create_returns_400_when_required_answers_are_missing_or_invalid()
    {
        var (controller, _, _) = CreateSut();

        var missingResult = await controller.Create(
            new CreateAssessmentRequest(
                new AssessmentAnswers(
                    AssessmentDepartment.Operations,
                    AiMaturity: "",
                    WeeklyHoursLost: "5-15",
                    TeamSize: "2-5",
                    ToolStack: "manual",
                    ImplementationPreference: ImplementationPreference.DiyLowBudget)),
            CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(missingResult);

        var invalidOptionResult = await controller.Create(
            new CreateAssessmentRequest(
                new AssessmentAnswers(
                    AssessmentDepartment.Operations,
                    AiMaturity: "invalid-maturity",
                    WeeklyHoursLost: "5-15",
                    TeamSize: "2-5",
                    ToolStack: "manual",
                    ImplementationPreference: ImplementationPreference.DiyLowBudget)),
            CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(invalidOptionResult);
    }

    [Fact]
    public async Task Create_TurnkeySaaS_for_Accounting_without_active_proprietary_saas_falls_back_to_AffiliateTools_with_offers()
    {
        // Review Focus #4: TurnkeySaaS for Accounting (HasActiveProprietarySaasAsync == false)
        // must persist RecommendedTrack = AffiliateTools and return non-empty AffiliateTools offers.
        var (controller, store, _) = CreateSut();

        store.Offers.Add(new RecommendationOfferRecord(
            Guid.NewGuid(), "acct-int-dext", MonetizationTrack.AffiliateTools, AssessmentDepartment.Accounting, ReadinessTier.Intermediate,
            "Dext + QuickBooks AI Bookkeeping", "Automate receipt capture and invoice coding.",
            "Try Dext", "https://geekatyourspot.com/go/dext", SortOrder: 1, IsActive: true));

        var request = new CreateAssessmentRequest(
            Answers: new AssessmentAnswers(
                Department: AssessmentDepartment.Accounting,
                AiMaturity: "occasional",
                WeeklyHoursLost: "5-15",
                TeamSize: "2-5",
                ToolStack: "disconnected",
                ImplementationPreference: ImplementationPreference.TurnkeySaaS));

        var result = await controller.Create(request, CancellationToken.None);

        var created = Assert.IsType<CreatedAtActionResult>(result);
        var body = Assert.IsType<AssessmentResultResponse>(created.Value);

        Assert.Equal(MonetizationTrack.AffiliateTools, store.LastCreateCommand!.RecommendedTrack);
        Assert.Equal(MonetizationTrack.AffiliateTools, body.RecommendedTrack);
        Assert.NotEmpty(body.Offers);
        Assert.All(body.Offers, o => Assert.Equal(MonetizationTrack.AffiliateTools, o.Track));
    }

    [Fact]
    public async Task GetById_returns_404_when_unknown_and_CaptureEmail_rejects_malformed_email_with_400()
    {
        // Review Focus #2: GET /api/assessment/{id} returns 404 when unknown;
        // PATCH /email rejects malformed email with 400.
        var (controller, store, sender) = CreateSut();

        var missing = await controller.GetById(Guid.NewGuid(), CancellationToken.None);
        Assert.IsType<NotFoundObjectResult>(missing);

        var createResult = await controller.Create(
            new CreateAssessmentRequest(
                new AssessmentAnswers(
                    AssessmentDepartment.Marketing,
                    "regular", "5-15", "2-5", "connected",
                    ImplementationPreference.DiyLowBudget)),
            CancellationToken.None);
        var createdBody = Assert.IsType<AssessmentResultResponse>(Assert.IsType<CreatedAtActionResult>(createResult).Value);

        var malformed1 = await controller.CaptureEmail(createdBody.Id, new AssessmentController.CaptureEmailRequest("not-an-email"), CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(malformed1);

        var malformed2 = await controller.CaptureEmail(createdBody.Id, new AssessmentController.CaptureEmailRequest("user@localhost"), CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(malformed2);

        var malformed3 = await controller.CaptureEmail(createdBody.Id, new AssessmentController.CaptureEmailRequest("   "), CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(malformed3);

        var valid = await controller.CaptureEmail(createdBody.Id, new AssessmentController.CaptureEmailRequest("owner@southfloridabiz.com"), CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(valid);
        var response = Assert.IsType<AssessmentController.CaptureEmailResponse>(ok.Value);
        Assert.True(response.Saved);
        Assert.True(response.SequenceScheduled);
        Assert.Equal(3, sender.Sent.Count);

        // GET now reflects EmailCaptured = true
        var fetched = await controller.GetById(createdBody.Id, CancellationToken.None);
        var fetchedBody = Assert.IsType<AssessmentResultResponse>(Assert.IsType<OkObjectResult>(fetched).Value);
        Assert.True(fetchedBody.EmailCaptured);
        Assert.Equal("owner@southfloridabiz.com", store.Submissions[createdBody.Id].Email);
    }

    [Fact]
    public async Task CaptureEmail_returns_503_when_all_email_sends_fail_and_200_with_false_when_already_unsubscribed()
    {
        var (controller, store, sender) = CreateSut();
        sender.OnSend = (_, _) => Result<string>.Failure("Resend unavailable.", "email_send_failed");

        var createResult = await controller.Create(
            new CreateAssessmentRequest(
                new AssessmentAnswers(
                    AssessmentDepartment.Operations,
                    "occasional", "5-15", "2-5", "disconnected",
                    ImplementationPreference.DiyLowBudget)),
            CancellationToken.None);
        var createdBody = Assert.IsType<AssessmentResultResponse>(Assert.IsType<CreatedAtActionResult>(createResult).Value);

        var failedSendResult = await controller.CaptureEmail(
            createdBody.Id,
            new AssessmentController.CaptureEmailRequest("owner@southfloridabiz.com"),
            CancellationToken.None);

        var serviceUnavailable = Assert.IsType<ObjectResult>(failedSendResult);
        Assert.Equal(503, serviceUnavailable.StatusCode);
        var errorJson = JsonSerializer.Serialize(serviceUnavailable.Value);
        Assert.Contains("We saved your email, but could not send your roadmap right now. Please try again shortly.", errorJson);
        Assert.Equal("owner@southfloridabiz.com", store.Submissions[createdBody.Id].Email);

        // If already unsubscribed, CaptureEmail returns 200 with SequenceScheduled = false
        var token = store.Submissions[createdBody.Id].UnsubscribeToken;
        await controller.Unsubscribe(new AssessmentController.UnsubscribeRequest(token), CancellationToken.None);

        var unsubCaptureResult = await controller.CaptureEmail(
            createdBody.Id,
            new AssessmentController.CaptureEmailRequest("owner@southfloridabiz.com"),
            CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(unsubCaptureResult);
        var response = Assert.IsType<AssessmentController.CaptureEmailResponse>(ok.Value);
        Assert.True(response.Saved);
        Assert.False(response.SequenceScheduled);
    }

    [Fact]
    public async Task TrackClick_records_clicked_cta_and_offer_slug_and_returns_204()
    {
        var (controller, store, _) = CreateSut();

        var createResult = await controller.Create(
            new CreateAssessmentRequest(
                new AssessmentAnswers(
                    AssessmentDepartment.Operations,
                    "occasional", "15-30", "6-20", "disconnected",
                    ImplementationPreference.DoneForYou)),
            CancellationToken.None);
        var createdBody = Assert.IsType<AssessmentResultResponse>(Assert.IsType<CreatedAtActionResult>(createResult).Value);

        var emptySlug = await controller.TrackClick(createdBody.Id, new AssessmentController.TrackClickRequest("  "), CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(emptySlug);

        var missingId = await controller.TrackClick(Guid.NewGuid(), new AssessmentController.TrackClickRequest("ops-audit"), CancellationToken.None);
        Assert.IsType<NotFoundObjectResult>(missingId);

        var clickResult = await controller.TrackClick(createdBody.Id, new AssessmentController.TrackClickRequest("ops-consulting-audit"), CancellationToken.None);
        Assert.IsType<NoContentResult>(clickResult);

        var stored = store.Submissions[createdBody.Id];
        Assert.True(stored.ClickedCta);
        Assert.Equal("ops-consulting-audit", stored.ClickedOfferSlug);
    }

    [Fact]
    public async Task Unsubscribe_returns_200_for_valid_token_and_404_for_unknown()
    {
        var (controller, store, sender) = CreateSut();

        var createResult = await controller.Create(
            new CreateAssessmentRequest(
                new AssessmentAnswers(
                    AssessmentDepartment.CustomerService,
                    "none", "5-15", "solo", "manual",
                    ImplementationPreference.DiyLowBudget)),
            CancellationToken.None);
        var createdBody = Assert.IsType<AssessmentResultResponse>(Assert.IsType<CreatedAtActionResult>(createResult).Value);

        await controller.CaptureEmail(createdBody.Id, new AssessmentController.CaptureEmailRequest("owner@example.com"), CancellationToken.None);
        var token = store.Submissions[createdBody.Id].UnsubscribeToken;

        var unknown = await controller.Unsubscribe(new AssessmentController.UnsubscribeRequest(Guid.NewGuid()), CancellationToken.None);
        Assert.IsType<NotFoundObjectResult>(unknown);

        var unsub = await controller.Unsubscribe(new AssessmentController.UnsubscribeRequest(token), CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(unsub);
        var body = Assert.IsType<AssessmentController.UnsubscribeResponse>(ok.Value);
        Assert.True(body.Unsubscribed);
        Assert.Equal(2, sender.CancelledMessageIds.Count);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string PathAndQuery)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!.PathAndQuery));
            return Task.FromResult(handler(request));
        }
    }

    [Fact]
    public async Task HttpAssessmentStore_routes_requests_and_maps_not_found_status()
    {
        var id = Guid.NewGuid();
        var handler = new StubHttpMessageHandler(req =>
        {
            if (req.RequestUri!.PathAndQuery == "/repo/assessment/offers/has-proprietary-saas?department=Accounting")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("false", Encoding.UTF8, "application/json"),
                };
            if (req.RequestUri.PathAndQuery == $"/repo/assessment/submissions/{id}")
                return new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("Not found.", Encoding.UTF8, "text/plain"),
                };
            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("Bad request.", Encoding.UTF8, "text/plain"),
            };
        });

        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://repo.local/") };
        var store = new HttpAssessmentStore(http, NullLogger<HttpAssessmentStore>.Instance);

        var hasSaas = await store.HasActiveProprietarySaasAsync(AssessmentDepartment.Accounting);
        Assert.True(hasSaas.IsSuccess);
        Assert.False(hasSaas.Value);

        var missing = await store.GetSubmissionAsync(id);
        Assert.False(missing.IsSuccess);
        Assert.Equal(ResultStatus.NotFound, missing.Status);
    }
}
