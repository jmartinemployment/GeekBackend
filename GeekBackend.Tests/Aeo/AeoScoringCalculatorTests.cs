using GeekApplication.Models.Aeo;
using GeekApplication.Services.Aeo;

namespace GeekBackend.Tests.Aeo;

public sealed class AeoScoringCalculatorTests
{
    private static readonly string[] GeekBrandVariants = ["Geek at Your Spot"];
    private static readonly string[] GeekBrandVariantsMultiple = ["GeekAtYourSpot", "Geek at Your Spot"];
    private static readonly string[] GeekAtYourSpotOnly = ["GeekAtYourSpot"];
    private static readonly string[] GeekOnly = ["Geek"];

    [Fact]
    public void ComputeConditionsHash_IsDeterministicLowercaseSha256Hex()
    {
        var hash1 = AeoScoringCalculator.ComputeConditionsHash(
            "openai",
            "gpt-4o-search-preview",
            true,
            "Best IT support for small businesses in Orlando");

        var hash2 = AeoScoringCalculator.ComputeConditionsHash(
            "OpenAI",
            "GPT-4O-SEARCH-PREVIEW",
            true,
            "Best IT support for small businesses in Orlando");

        Assert.Equal(64, hash1.Length);
        Assert.Equal(hash1, hash1.ToLowerInvariant());
        Assert.Equal(hash1, hash2);
    }

    [Theory]
    [InlineData("gemini", "gpt-4o-search-preview", true, "Best IT support")]
    [InlineData("openai", "gpt-4.1", true, "Best IT support")]
    [InlineData("openai", "gpt-4o-search-preview", false, "Best IT support")]
    [InlineData("openai", "gpt-4o-search-preview", true, "Best managed IT support")]
    public void ComputeConditionsHash_ChangesWhenAnyConditionDiffers(
        string engine,
        string model,
        bool webSearchEnabled,
        string promptText)
    {
        var baseline = AeoScoringCalculator.ComputeConditionsHash(
            "openai",
            "gpt-4o-search-preview",
            true,
            "Best IT support");

        var changed = AeoScoringCalculator.ComputeConditionsHash(
            engine,
            model,
            webSearchEnabled,
            promptText);

        Assert.NotEqual(baseline, changed);
    }

    [Fact]
    public void EvaluateAnswer_MatchesNormalizedUriHostWithWwwUppercaseAndUtmParams()
    {
        var citedUrls = new[]
        {
            "https://example.com/other",
            "https://WWW.GeekAtYourSpot.com/blog/x?utm_source=chatgpt.com",
            "https://geekatyourspot.com/pricing/"
        };

        var result = AeoScoringCalculator.EvaluateAnswer(
            rawAnswer: "Here are some options.",
            citedUrls: citedUrls,
            siteDomain: "geekatyourspot.com",
            brandVariants: GeekBrandVariants,
            competitors: Array.Empty<AeoCompetitor>());

        Assert.True(result.Cited);
        Assert.Equal(2, result.Position);
        Assert.Equal(2, result.MatchedCitedUrls.Count);
        Assert.False(result.Mentioned);
    }

    [Fact]
    public void EvaluateAnswer_DoesNotMatchSubstringDomains()
    {
        var citedUrls = new[]
        {
            "https://notgeekatyourspot.com/blog/x",
            "https://geekatyourspot.com.evil.com/phish",
            "https://mygeekatyourspot.org/review"
        };

        var result = AeoScoringCalculator.EvaluateAnswer(
            rawAnswer: "Check out notgeekatyourspot.com for info.",
            citedUrls: citedUrls,
            siteDomain: "geekatyourspot.com",
            brandVariants: GeekAtYourSpotOnly,
            competitors: Array.Empty<AeoCompetitor>());

        Assert.False(result.Cited);
        Assert.Null(result.Position);
        Assert.Empty(result.MatchedCitedUrls);
        Assert.False(result.Mentioned);
    }

    [Fact]
    public void EvaluateAnswer_MatchesBrandVariantsCaseInsensitivelyWithWordBoundaries()
    {
        var result = AeoScoringCalculator.EvaluateAnswer(
            rawAnswer: "Many small businesses use geek at your spot for managed IT.",
            citedUrls: Array.Empty<string>(),
            siteDomain: "geekatyourspot.com",
            brandVariants: GeekBrandVariantsMultiple,
            competitors: Array.Empty<AeoCompetitor>());

        Assert.True(result.Mentioned);
        Assert.Contains("Geek at Your Spot", result.MatchedBrandVariants);
        Assert.False(result.Cited);
        Assert.Null(result.Position);
    }

    [Fact]
    public void EvaluateAnswer_DoesNotMatchBrandInsideLargerWord()
    {
        var result = AeoScoringCalculator.EvaluateAnswer(
            rawAnswer: "SuperGeekyTech is another provider.",
            citedUrls: Array.Empty<string>(),
            siteDomain: "geek.com",
            brandVariants: GeekOnly,
            competitors: Array.Empty<AeoCompetitor>());

        Assert.False(result.Mentioned);
        Assert.Empty(result.MatchedBrandVariants);
    }

    [Fact]
    public void EvaluateAnswer_ExtractsCompetitorMentionsWithoutDuplicates()
    {
        var competitors = new[]
        {
            new AeoCompetitor
            {
                Name = "Acme IT",
                Domain = "acmeit.com",
                BrandVariants = new List<string> { "Acme IT", "Acme Managed Services" }
            },
            new AeoCompetitor
            {
                Name = "Beta Tech",
                Domain = "betatech.io",
                BrandVariants = new List<string> { "Beta Tech" }
            },
            new AeoCompetitor
            {
                Name = "Gamma Corp",
                Domain = "gammacorp.com",
                BrandVariants = new List<string> { "Gamma" }
            }
        };

        var result = AeoScoringCalculator.EvaluateAnswer(
            rawAnswer: "Top choices include acme managed services, Acme IT, and Beta Tech.",
            citedUrls: Array.Empty<string>(),
            siteDomain: "geekatyourspot.com",
            brandVariants: GeekBrandVariants,
            competitors: competitors);

        Assert.Equal(2, result.CompetitorMentions.Count);
        Assert.Contains("Acme IT", result.CompetitorMentions);
        Assert.Contains("Beta Tech", result.CompetitorMentions);
        Assert.DoesNotContain("Gamma Corp", result.CompetitorMentions);
    }
}
