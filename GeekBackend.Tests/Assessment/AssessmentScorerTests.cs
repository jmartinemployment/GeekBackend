using System.Text.Json;
using GeekApplication.Models.Assessment;

namespace GeekBackend.Tests.Assessment;

public sealed class AssessmentScorerTests
{
    [Theory]
    [InlineData("none", "under-5", "solo", "manual", ImplementationPreference.DiyLowBudget, 30, ReadinessTier.Beginner)]
    [InlineData("none", "5-15", "2-5", "manual", ImplementationPreference.DiyLowBudget, 43, ReadinessTier.Beginner)]
    [InlineData("occasional", "under-5", "2-5", "manual", ImplementationPreference.DiyLowBudget, 45, ReadinessTier.Intermediate)]
    [InlineData("occasional", "5-15", "2-5", "disconnected", ImplementationPreference.TurnkeySaaS, 63, ReadinessTier.Intermediate)]
    [InlineData("regular", "15-30", "2-5", "disconnected", ImplementationPreference.TurnkeySaaS, 74, ReadinessTier.Intermediate)]
    [InlineData("regular", "15-30", "6-20", "disconnected", ImplementationPreference.TurnkeySaaS, 77, ReadinessTier.Advanced)]
    [InlineData("automated", "30+", "21+", "connected", ImplementationPreference.DoneForYou, 100, ReadinessTier.Advanced)]
    public void Evaluate_computes_exact_score_and_tier_across_q2_to_q6(
        string aiMaturity,
        string weeklyHoursLost,
        string teamSize,
        string toolStack,
        ImplementationPreference preference,
        int expectedScore,
        ReadinessTier expectedTier)
    {
        var answers = new AssessmentAnswers(
            Department: AssessmentDepartment.Operations,
            AiMaturity: aiMaturity,
            WeeklyHoursLost: weeklyHoursLost,
            TeamSize: teamSize,
            ToolStack: toolStack,
            ImplementationPreference: preference);

        var result = AssessmentScorer.Evaluate(answers, hasActiveProprietarySaasForDepartment: false);

        Assert.Equal(expectedScore, result.Score);
        Assert.Equal(expectedTier, result.Tier);
    }

    [Theory]
    [InlineData("under-5", 351)]   // Math.Round(3 * 0.60 * 4.33 * 45) = 350.73 -> 351
    [InlineData("5-15", 1169)]     // Math.Round(10 * 0.60 * 4.33 * 45) = 1169.10 -> 1169
    [InlineData("15-30", 2572)]    // Math.Round(22 * 0.60 * 4.33 * 45) = 2572.02 -> 2572
    [InlineData("30+", 4092)]      // Math.Round(35 * 0.60 * 4.33 * 45) = 4091.85 -> 4092
    public void Evaluate_computes_monthly_savings_for_all_four_hour_brackets(
        string weeklyHoursLost,
        int expectedMonthlySavingsUsd)
    {
        var answers = new AssessmentAnswers(
            Department: AssessmentDepartment.CustomerService,
            AiMaturity: "none",
            WeeklyHoursLost: weeklyHoursLost,
            TeamSize: "solo",
            ToolStack: "manual",
            ImplementationPreference: ImplementationPreference.DiyLowBudget);

        var result = AssessmentScorer.Evaluate(answers, hasActiveProprietarySaasForDepartment: true);

        Assert.Equal(expectedMonthlySavingsUsd, result.EstimatedMonthlySavingsUsd);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Evaluate_diy_low_budget_with_advanced_score_and_large_team_always_routes_to_affiliate_tools(
        bool hasActiveProprietarySaas)
    {
        // Review Focus #3: 30 + 25 + 15 + 15 + 5 = 90 (Advanced) + TeamSize = 21+ + DiyLowBudget
        var answers = new AssessmentAnswers(
            Department: AssessmentDepartment.CustomerService,
            AiMaturity: "automated",
            WeeklyHoursLost: "30+",
            TeamSize: "21+",
            ToolStack: "connected",
            ImplementationPreference: ImplementationPreference.DiyLowBudget);

        var result = AssessmentScorer.Evaluate(answers, hasActiveProprietarySaas);

        Assert.Equal(90, result.Score);
        Assert.Equal(ReadinessTier.Advanced, result.Tier);
        Assert.Equal(MonetizationTrack.AffiliateTools, result.RecommendedTrack);
    }

    [Theory]
    [InlineData(false, MonetizationTrack.AffiliateTools)]
    [InlineData(true, MonetizationTrack.ProprietarySaaS)]
    public void Evaluate_turnkey_saas_routes_to_proprietary_saas_only_when_active_for_department(
        bool hasActiveProprietarySaas,
        MonetizationTrack expectedTrack)
    {
        // Review Focus #4: TurnkeySaaS with no active proprietary SaaS falls back to AffiliateTools
        var answers = new AssessmentAnswers(
            Department: AssessmentDepartment.Marketing,
            AiMaturity: "occasional",
            WeeklyHoursLost: "5-15",
            TeamSize: "2-5",
            ToolStack: "disconnected",
            ImplementationPreference: ImplementationPreference.TurnkeySaaS);

        var result = AssessmentScorer.Evaluate(answers, hasActiveProprietarySaas);

        Assert.Equal(expectedTrack, result.RecommendedTrack);
    }

    [Fact]
    public void Evaluate_done_for_you_routes_to_consulting_audit_even_for_beginner_solo()
    {
        var answers = new AssessmentAnswers(
            Department: AssessmentDepartment.CustomerService,
            AiMaturity: "none",
            WeeklyHoursLost: "under-5",
            TeamSize: "solo",
            ToolStack: "manual",
            ImplementationPreference: ImplementationPreference.DoneForYou);

        var result = AssessmentScorer.Evaluate(answers, hasActiveProprietarySaasForDepartment: true);

        Assert.Equal(40, result.Score);
        Assert.Equal(ReadinessTier.Beginner, result.Tier);
        Assert.Equal(MonetizationTrack.ConsultingAudit, result.RecommendedTrack);
    }

    [Theory]
    [InlineData("6-20")]
    [InlineData("21+")]
    public void Evaluate_advanced_non_diy_with_team_size_six_or_more_routes_to_consulting_audit(string teamSize)
    {
        var answers = new AssessmentAnswers(
            Department: AssessmentDepartment.CustomerService,
            AiMaturity: "automated",
            WeeklyHoursLost: "15-30",
            TeamSize: teamSize,
            ToolStack: "connected",
            ImplementationPreference: ImplementationPreference.TurnkeySaaS);

        var result = AssessmentScorer.Evaluate(answers, hasActiveProprietarySaasForDepartment: true);

        Assert.Equal(ReadinessTier.Advanced, result.Tier);
        Assert.Equal(MonetizationTrack.ConsultingAudit, result.RecommendedTrack);
    }

    [Fact]
    public void Evaluate_advanced_turnkey_saas_with_small_team_does_not_force_consulting_audit()
    {
        var answers = new AssessmentAnswers(
            Department: AssessmentDepartment.CustomerService,
            AiMaturity: "automated",
            WeeklyHoursLost: "30+",
            TeamSize: "2-5",
            ToolStack: "connected",
            ImplementationPreference: ImplementationPreference.TurnkeySaaS);

        var result = AssessmentScorer.Evaluate(answers, hasActiveProprietarySaasForDepartment: true);

        Assert.Equal(90, result.Score);
        Assert.Equal(ReadinessTier.Advanced, result.Tier);
        Assert.Equal(MonetizationTrack.ProprietarySaaS, result.RecommendedTrack);
    }

    [Theory]
    [InlineData("YouTube ", "youtube")]
    [InlineData("  YOUTUBE", "youtube")]
    [InlineData("instagram", "instagram")]
    [InlineData("Facebook", "facebook")]
    [InlineData("LinkedIn", "linkedin")]
    [InlineData("GBP", "gbp")]
    [InlineData("direct", "direct")]
    [InlineData("unknown-site", "direct")]
    [InlineData("", "direct")]
    [InlineData("   ", "direct")]
    [InlineData(null, "direct")]
    public void NormalizeSourceChannel_maps_known_channels_and_defaults_unknown_or_null_to_direct(
        string? raw,
        string expected)
    {
        Assert.Equal(expected, AssessmentScorer.NormalizeSourceChannel(raw));
    }

    [Fact]
    public void Assessment_enums_serialize_as_strings_in_json()
    {
        Assert.Equal("\"CustomerService\"", JsonSerializer.Serialize(AssessmentDepartment.CustomerService));
        Assert.Equal("\"Beginner\"", JsonSerializer.Serialize(ReadinessTier.Beginner));
        Assert.Equal("\"AffiliateTools\"", JsonSerializer.Serialize(MonetizationTrack.AffiliateTools));
        Assert.Equal("\"DiyLowBudget\"", JsonSerializer.Serialize(ImplementationPreference.DiyLowBudget));
    }
}
