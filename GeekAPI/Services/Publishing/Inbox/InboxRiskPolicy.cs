using System.Text.RegularExpressions;
using GeekApplication.Models.Publishing;

namespace GeekAPI.Services.Publishing.Inbox;

/// <summary>Deterministic escalation and routing verdict produced in C# code (never overridden by LLM output).</summary>
public sealed record InboxRiskAssessment(
    string Intent,
    string Sentiment,
    string RiskLevel,
    string RouteToRole,
    bool EscalationRequired,
    IReadOnlyList<string> EscalationReasons,
    DateTimeOffset? TightenSlaDueAt);

/// <summary>
/// Deterministic prompt-injection delimiter escaping and high-risk keyword/complaint escalation lock.
/// Inbound comment text is always escaped and isolated inside <c>&lt;untrusted_comment&gt;...&lt;/untrusted_comment&gt;</c>
/// with ALL LLM tool calling disabled.
/// </summary>
public static partial class InboxRiskPolicy
{
    public static readonly TimeSpan HighRiskSlaWindow = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan ComplaintSlaWindow = TimeSpan.FromHours(1);

    [GeneratedRegex(@"\b(lawyer|lawsuit|attorney|legal\s+action|sue|suing|subpoena|ftc|gdpr|hipaa|regulator|compliance\s+violation)\b", RegexOptions.IgnoreCase)]
    private static partial Regex LegalKeywords();

    [GeneratedRegex(@"\b(refund|chargeback|dispute|unauthorized\s+charge|double\s+charged|billing\s+error|scam|fraud)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RefundKeywords();

    [GeneratedRegex(@"\b(outage|down|offline|unreachable|broken|cannot\s+log\s*in|site\s+is\s+down|service\s+down|500\s+error|critical\s+bug)\b", RegexOptions.IgnoreCase)]
    private static partial Regex OutageKeywords();

    [GeneratedRegex(@"\b(abuse|harass|harassment|threat|threaten|racist|slur|hate\s+speech|doxx)\b", RegexOptions.IgnoreCase)]
    private static partial Regex AbuseKeywords();

    [GeneratedRegex(@"\b(breach|data\s+breach|hacked|leaked|compromised|ransomware|malware|stolen\s+data|vulnerability|exploit)\b", RegexOptions.IgnoreCase)]
    private static partial Regex BreachKeywords();

    /// <summary>
    /// Escapes XML metacharacters so untrusted commenter text cannot close or inject tags,
    /// then wraps it strictly in <c>&lt;untrusted_comment&gt;...&lt;/untrusted_comment&gt;</c>.
    /// </summary>
    public static string WrapUntrustedComment(string? rawBody)
    {
        var safe = (rawBody ?? string.Empty)
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);
        return $"<untrusted_comment>\n{safe}\n</untrusted_comment>";
    }

    /// <summary>
    /// Applies deterministic keyword/risk/complaint locks on top of any LLM classification.
    /// Legal, refund, outage, abuse, or security breach keywords OR complaint/high-risk verdicts
    /// always lock <c>escalation_required = true</c>, enforce owner/support routing, and tighten SLA.
    /// </summary>
    public static InboxRiskAssessment Evaluate(
        string? commentBody,
        string? rawIntent,
        string? rawSentiment,
        string? rawRiskLevel,
        string? rawRouteToRole,
        DateTimeOffset now)
    {
        var intent = InboxTriageIntents.All.Contains(rawIntent ?? "") ? rawIntent! : InboxTriageIntents.ProductQuestion;
        var sentiment = InboxTriageSentiments.All.Contains(rawSentiment ?? "") ? rawSentiment! : InboxTriageSentiments.Neutral;
        var riskLevel = InboxTriageRiskLevels.All.Contains(rawRiskLevel ?? "") ? rawRiskLevel! : InboxTriageRiskLevels.Low;
        var route = InboxTriageRoutes.All.Contains(rawRouteToRole ?? "") ? rawRouteToRole! : InboxTriageRoutes.Community;

        var reasons = new List<string>();
        var text = commentBody ?? string.Empty;

        var hitLegal = LegalKeywords().IsMatch(text);
        var hitRefund = RefundKeywords().IsMatch(text);
        var hitOutage = OutageKeywords().IsMatch(text);
        var hitAbuse = AbuseKeywords().IsMatch(text);
        var hitBreach = BreachKeywords().IsMatch(text);

        if (hitLegal) reasons.Add("Matched legal escalation keywords.");
        if (hitBreach) reasons.Add("Matched security breach escalation keywords.");
        if (hitAbuse) reasons.Add("Matched abuse or harassment escalation keywords.");
        if (hitRefund) reasons.Add("Matched refund or billing dispute keywords.");
        if (hitOutage) reasons.Add("Matched service outage keywords.");

        if (hitLegal || hitBreach || hitAbuse || hitRefund || hitOutage)
        {
            riskLevel = InboxTriageRiskLevels.High;
            if (intent == InboxTriageIntents.Praise || intent == InboxTriageIntents.Spam)
                intent = InboxTriageIntents.Complaint;
        }

        var isComplaint = string.Equals(intent, InboxTriageIntents.Complaint, StringComparison.Ordinal);
        var isHighRisk = string.Equals(riskLevel, InboxTriageRiskLevels.High, StringComparison.Ordinal);

        if (isComplaint) reasons.Add("Classified as a customer complaint.");
        if (isHighRisk && reasons.Count == 0) reasons.Add("Classified as high risk.");

        var escalationRequired = reasons.Count > 0;
        DateTimeOffset? tightenSla = null;

        if (escalationRequired)
        {
            if (hitLegal || hitBreach || hitAbuse || (isHighRisk && !hitRefund && !hitOutage))
            {
                route = InboxTriageRoutes.Owner;
                tightenSla = now.ToUniversalTime() + HighRiskSlaWindow;
            }
            else
            {
                route = route == InboxTriageRoutes.Owner ? InboxTriageRoutes.Owner : InboxTriageRoutes.Support;
                tightenSla = now.ToUniversalTime() + (isHighRisk ? HighRiskSlaWindow : ComplaintSlaWindow);
            }
        }

        return new InboxRiskAssessment(
            intent,
            sentiment,
            riskLevel,
            route,
            escalationRequired,
            reasons,
            tightenSla);
    }
}
