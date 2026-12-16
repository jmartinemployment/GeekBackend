namespace GeekApplication.Models.Assessment;

public static class AssessmentScorer
{
    public const decimal RecoveryRate = 0.60m;
    public const decimal WeeksPerMonth = 4.33m;
    public const decimal DefaultHourlyRateUsd = 45m;

    public static AssessmentEvaluation Evaluate(
        AssessmentAnswers answers,
        bool hasActiveProprietarySaasForDepartment)
    {
        ArgumentNullException.ThrowIfNull(answers);

        var q2Points = ScoreAiMaturity(answers.AiMaturity);
        var (q3Points, weeklyHoursMidpoint) = ScoreWeeklyHoursLost(answers.WeeklyHoursLost);
        var (q4Points, isTeamSixOrMore) = ScoreTeamSize(answers.TeamSize);
        var q5Points = ScoreToolStack(answers.ToolStack);
        var q6Points = ScoreImplementationPreference(answers.ImplementationPreference);

        var score = q2Points + q3Points + q4Points + q5Points + q6Points;
        var tier = ResolveTier(score);
        var estimatedMonthlySavingsUsd = (int)Math.Round(
            weeklyHoursMidpoint * RecoveryRate * WeeksPerMonth * DefaultHourlyRateUsd,
            MidpointRounding.AwayFromZero);

        var recommendedTrack = ResolveMonetizationTrack(
            answers.ImplementationPreference,
            tier,
            isTeamSixOrMore,
            hasActiveProprietarySaasForDepartment);

        return new AssessmentEvaluation(
            Score: score,
            Tier: tier,
            EstimatedMonthlySavingsUsd: estimatedMonthlySavingsUsd,
            RecommendedTrack: recommendedTrack);
    }

    public static string NormalizeSourceChannel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "direct";
        }

        var trimmed = raw.Trim();
        if (trimmed.Equals("youtube", StringComparison.OrdinalIgnoreCase))
        {
            return "youtube";
        }

        if (trimmed.Equals("instagram", StringComparison.OrdinalIgnoreCase))
        {
            return "instagram";
        }

        if (trimmed.Equals("facebook", StringComparison.OrdinalIgnoreCase))
        {
            return "facebook";
        }

        if (trimmed.Equals("linkedin", StringComparison.OrdinalIgnoreCase))
        {
            return "linkedin";
        }

        if (trimmed.Equals("gbp", StringComparison.OrdinalIgnoreCase))
        {
            return "gbp";
        }

        return "direct";
    }

    private static int ScoreAiMaturity(string? value)
    {
        var trimmed = value?.Trim();
        if (string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase))
        {
            return 5;
        }

        if (string.Equals(trimmed, "occasional", StringComparison.OrdinalIgnoreCase))
        {
            return 15;
        }

        if (string.Equals(trimmed, "regular", StringComparison.OrdinalIgnoreCase))
        {
            return 22;
        }

        if (string.Equals(trimmed, "automated", StringComparison.OrdinalIgnoreCase))
        {
            return 30;
        }

        throw new ArgumentException($"Unsupported AiMaturity option '{value}'.", nameof(value));
    }

    private static (int Points, int WeeklyHoursMidpoint) ScoreWeeklyHoursLost(string? value)
    {
        var trimmed = value?.Trim();
        if (string.Equals(trimmed, "under-5", StringComparison.OrdinalIgnoreCase))
        {
            return (10, 3);
        }

        if (string.Equals(trimmed, "5-15", StringComparison.OrdinalIgnoreCase))
        {
            return (18, 10);
        }

        if (string.Equals(trimmed, "15-30", StringComparison.OrdinalIgnoreCase))
        {
            return (22, 22);
        }

        if (string.Equals(trimmed, "30+", StringComparison.OrdinalIgnoreCase))
        {
            return (25, 35);
        }

        throw new ArgumentException($"Unsupported WeeklyHoursLost option '{value}'.", nameof(value));
    }

    private static (int Points, bool IsSixOrMore) ScoreTeamSize(string? value)
    {
        var trimmed = value?.Trim();
        if (string.Equals(trimmed, "solo", StringComparison.OrdinalIgnoreCase))
        {
            return (5, false);
        }

        if (string.Equals(trimmed, "2-5", StringComparison.OrdinalIgnoreCase))
        {
            return (10, false);
        }

        if (string.Equals(trimmed, "6-20", StringComparison.OrdinalIgnoreCase))
        {
            return (13, true);
        }

        if (string.Equals(trimmed, "21+", StringComparison.OrdinalIgnoreCase))
        {
            return (15, true);
        }

        throw new ArgumentException($"Unsupported TeamSize option '{value}'.", nameof(value));
    }

    private static int ScoreToolStack(string? value)
    {
        var trimmed = value?.Trim();
        if (string.Equals(trimmed, "manual", StringComparison.OrdinalIgnoreCase))
        {
            return 5;
        }

        if (string.Equals(trimmed, "disconnected", StringComparison.OrdinalIgnoreCase))
        {
            return 10;
        }

        if (string.Equals(trimmed, "connected", StringComparison.OrdinalIgnoreCase))
        {
            return 15;
        }

        throw new ArgumentException($"Unsupported ToolStack option '{value}'.", nameof(value));
    }

    private static int ScoreImplementationPreference(ImplementationPreference preference) =>
        preference switch
        {
            ImplementationPreference.DiyLowBudget => 5,
            ImplementationPreference.TurnkeySaaS => 10,
            ImplementationPreference.DoneForYou => 15,
            _ => throw new ArgumentOutOfRangeException(nameof(preference), preference, "Unsupported ImplementationPreference value.")
        };

    private static ReadinessTier ResolveTier(int score) =>
        score switch
        {
            < 45 => ReadinessTier.Beginner,
            < 75 => ReadinessTier.Intermediate,
            _ => ReadinessTier.Advanced
        };

    private static MonetizationTrack ResolveMonetizationTrack(
        ImplementationPreference preference,
        ReadinessTier tier,
        bool isTeamSixOrMore,
        bool hasActiveProprietarySaasForDepartment)
    {
        // Rule 1: Always respect explicit DIY / low-budget preference.
        if (preference == ImplementationPreference.DiyLowBudget)
        {
            return MonetizationTrack.AffiliateTools;
        }

        // Rule 2: Done-for-you or Advanced + team >= 6 (non-DIY) routes to ConsultingAudit.
        if (preference == ImplementationPreference.DoneForYou
            || (tier == ReadinessTier.Advanced && isTeamSixOrMore))
        {
            return MonetizationTrack.ConsultingAudit;
        }

        // Rule 3: TurnkeySaaS (or Intermediate) routes to ProprietarySaaS only when active for the department.
        if ((preference == ImplementationPreference.TurnkeySaaS || tier == ReadinessTier.Intermediate)
            && hasActiveProprietarySaasForDepartment)
        {
            return MonetizationTrack.ProprietarySaaS;
        }

        // Rule 4: Fallback to AffiliateTools so the primary CTA block is never empty.
        return MonetizationTrack.AffiliateTools;
    }
}
