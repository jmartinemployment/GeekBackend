using System.Net;
using System.Text;
using System.Text.Json;
using GeekAPI.Services.Catering;
using GeekAPI.Services.Voice.Email;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Interfaces.Voice;
using GeekApplication.Models.Catering;
using GeekApplication.Models.Voice;
using GeekApplication.Results;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeekBackend.Tests.Catering;

/// <summary>Track P4: each business's email carries its own name, logo and reply-to, from the platform sending domain.</summary>
public class CateringEmailTests
{
    private sealed class Sender : IEmailSender
    {
        public List<EmailMessage> Sent { get; } = [];
        public Task<Result<string>> SendAsync(EmailMessage message, CancellationToken ct = default)
        {
            Sent.Add(message);
            return Task.FromResult(Result<string>.Success($"re_{Sent.Count}"));
        }

        public Task<Result<bool>> CancelAsync(string messageId, CancellationToken ct = default) =>
            Task.FromResult(Result<bool>.Success(true));
    }

    private sealed class Emails : ICateringEmailStore
    {
        public List<RecordCateringEmailCommand> Records { get; } = [];
        public HashSet<string> Suppressed { get; } = [];
        public Task<Result<bool>> IsSuppressedAsync(string address, CancellationToken ct = default) => Task.FromResult(Result<bool>.Success(Suppressed.Contains(address)));
        public Task<Result<CateringEmailRecord>> RecordAsync(RecordCateringEmailCommand c, CancellationToken ct = default)
        {
            Records.Add(c);
            return Task.FromResult(Result<CateringEmailRecord>.Success(new CateringEmailRecord(Guid.NewGuid(), c.ProviderId, c.Recipient, c.Purpose, c.Subject, c.FulfillmentId, c.Status, c.Detail, DateTime.UtcNow)));
        }
        public Task<Result<bool>> ApplyProviderEventAsync(string providerId, string status, string? detail, string? address, CancellationToken ct = default) => Task.FromResult(Result<bool>.Success(true));
        public Task<Result<IReadOnlyList<CateringEmailRecord>>> ForJobAsync(Guid fulfillmentId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<CateringEmailRecord>>.Success([]));
    }

    private static (CateringMailer Mailer, Sender Sender, Emails Emails, Guid A, Guid B) World(string? domain = "mail.geekatyourspot.com")
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var db = new CateringDbContext(new DbContextOptionsBuilder<CateringDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, CateringTenant.For(a));
        db.Businesses.Add(new CateringBusinessRow { Id = a, Name = "Sabor Catering", Slug = "sabor", LogoKey = $"{a:N}/logo.png", ReplyToEmail = "events@sabor.example",
            Brand = """{"accent":"#7A1F1F","footerText":"Sabor Catering · 12 Ocean Dr, Miami"}""" });
        db.Businesses.Add(new CateringBusinessRow { Id = b, Name = "Lumen Kitchen", Slug = "lumen", ReplyToEmail = "hello@lumen.example" });
        db.SaveChanges();
        var sender = new Sender();
        var emails = new Emails();
        var settings = new CateringEmailSettings(domain, "whsec_x", new Uri("https://api.geekatyourspot.com/"), CateringBusinessRules.PlatformHostSuffix);
        var mailer = new CateringMailer(sender, emails, new CateringBusinessRepository(db, CateringTenant.For(a)), new CateringLedgerRepository(db, TimeProvider.System),
            new CateringJobRepository(db), new CateringMenuRepository(db), settings, NullLogger<CateringMailer>.Instance);
        return (mailer, sender, emails, a, b);
    }

    private static readonly CateringEmailOrder Order = new("Ana Ruiz", new DateTime(2026, 12, 20, 17, 0, 0, DateTimeKind.Utc), "America/New_York", 40, "drop_off", "Brickell office", 82724);

    [Fact]
    public async Task Two_businesses_confirmation_emails_each_carry_their_own_name_logo_and_reply_to()
    {
        var (mailer, sender, _, a, b) = World();
        await mailer.SendAsync(a, null, CateringEmailPurposes.OrderConfirmation, "ana@example.com", brand => CateringEmailTemplates.OrderConfirmation(brand, Order), default);
        await mailer.SendAsync(b, null, CateringEmailPurposes.OrderConfirmation, "bo@example.com", brand => CateringEmailTemplates.OrderConfirmation(brand, Order), default);

        var (first, second) = (sender.Sent[0], sender.Sent[1]);
        Assert.Equal("\"Sabor Catering\" <noreply@mail.geekatyourspot.com>", first.From);
        Assert.Equal("events@sabor.example", first.ReplyTo);
        Assert.Equal("Your order with Sabor Catering is confirmed", first.Subject);
        Assert.Contains($"https://api.geekatyourspot.com/api/catering/public/logos/{a:N}", first.HtmlBody);
        Assert.Contains("#7A1F1F", first.HtmlBody);
        Assert.Contains("12 Ocean Dr", first.TextBody);
        Assert.Contains(first.Tags!, t => t.Key == "business" && t.Value == a.ToString("N"));

        Assert.Equal("\"Lumen Kitchen\" <noreply@mail.geekatyourspot.com>", second.From);
        Assert.Equal("hello@lumen.example", second.ReplyTo);
        Assert.DoesNotContain("<img", second.HtmlBody); // no logo: its name instead
        Assert.DoesNotContain("Sabor", second.HtmlBody + second.TextBody);
        // Guests never see the platform's name.
        Assert.DoesNotContain("Geek", first.HtmlBody + first.TextBody + second.HtmlBody + second.TextBody);
    }

    [Fact]
    public async Task An_address_that_bounced_is_not_mailed_and_mail_without_a_sending_domain_is_logged_not_sent()
    {
        var (mailer, sender, emails, a, _) = World();
        emails.Suppressed.Add("gone@example.com");
        await mailer.SendAsync(a, null, CateringEmailPurposes.Receipt, "gone@example.com", brand => CateringEmailTemplates.SignInCode(brand, "123456", 10), default);
        Assert.Empty(sender.Sent);
        Assert.Equal(CateringEmailStatuses.Suppressed, Assert.Single(emails.Records).Status);

        var (unset, unsetSender, unsetEmails, ua, _) = World(domain: null);
        await unset.SendAsync(ua, null, CateringEmailPurposes.Receipt, "ana@example.com", brand => CateringEmailTemplates.SignInCode(brand, "123456", 10), default);
        Assert.Empty(unsetSender.Sent);
        Assert.Equal(CateringEmailStatuses.Failed, Assert.Single(unsetEmails.Records).Status);
    }

    [Fact]
    public void Templates_escape_what_a_guest_or_business_typed_and_keep_a_plain_text_twin()
    {
        var brand = new TenantBrand("Bad <script> Co", null, "javascript:alert(1)", "x@y.example", null);
        var content = CateringEmailTemplates.ProposalSent(brand, "<b>Ana</b>", "https://sabor.geek-cater.geekatyourspot.com/p/tok", null, null);
        Assert.DoesNotContain("<script>", content.Html);
        Assert.DoesNotContain("<b>Ana</b>", content.Html);
        Assert.Contains(CateringEmailTemplates.DefaultAccent, content.Html); // a bad accent falls back to the platform palette
        Assert.Contains("Review the proposal: https://sabor.geek-cater.geekatyourspot.com/p/tok", content.Text);
    }

    [Fact]
    public async Task The_Resend_sender_sends_the_business_From_its_reply_to_and_tags()
    {
        var handler = new Capture();
        var resend = new ResendEmailSender(new HttpClient(handler), new EmailOptions("re_key", null, null), NullLogger<ResendEmailSender>.Instance);
        var sent = await resend.SendAsync(new EmailMessage("ana@example.com", "Hi", "text", "<p>html</p>", "catering:receipt")
        {
            From = "\"Sabor Catering\" <noreply@mail.example>", ReplyTo = "events@sabor.example", Tags = [new("business", "abc")],
        });
        Assert.True(sent.IsSuccess, sent.Error);
        var body = JsonDocument.Parse(handler.Body!).RootElement;
        Assert.Equal("\"Sabor Catering\" <noreply@mail.example>", body.GetProperty("from").GetString());
        Assert.Equal("events@sabor.example", body.GetProperty("reply_to")[0].GetString());
        Assert.Equal("abc", body.GetProperty("tags")[0].GetProperty("value").GetString());
    }

    private sealed class Capture : HttpMessageHandler
    {
        public string? Body { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":"re_1"}""", Encoding.UTF8, "application/json") };
        }
    }
}
