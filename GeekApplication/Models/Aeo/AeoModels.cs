namespace GeekApplication.Models.Aeo;

/// <summary>A tracked website/brand in the AEO optimization workspace, scoped to an owner.</summary>
public sealed class AeoSite
{
    public Guid Id { get; set; }
    public string OwnerUserId { get; set; } = string.Empty;
    public string Domain { get; set; } = string.Empty;
    public string BrandName { get; set; } = string.Empty;
    public List<string> BrandVariants { get; set; } = new();
    public List<AeoCompetitor> Competitors { get; set; } = new();
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>A competitor tracked alongside a site for share-of-voice comparisons.</summary>
public sealed class AeoCompetitor
{
    public string Name { get; set; } = string.Empty;
    public string Domain { get; set; } = string.Empty;
    public List<string> BrandVariants { get; set; } = new();
}

/// <summary>A buyer prompt monitored across AI answer engines.</summary>
public sealed class AeoPrompt
{
    public Guid Id { get; set; }
    public Guid SiteId { get; set; }
    public string PromptText { get; set; } = string.Empty;
    public string Topic { get; set; } = string.Empty;
    public string BuyingStage { get; set; } = string.Empty;
    public string? TargetUrl { get; set; }
    public string Source { get; set; } = "manual";
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; }
}

/// <summary>One execution of a multi-engine, multi-sample AEO sweep for a site.</summary>
public sealed class AeoSweepRun
{
    public Guid Id { get; set; }
    public Guid SiteId { get; set; }
    public string TriggerType { get; set; } = "manual";
    public string Status { get; set; } = "queued";
    public List<string> Engines { get; set; } = new();
    public int SampleCount { get; set; } = 3;
    public int TotalSamples { get; set; }
    public int CompletedSamples { get; set; }
    public int FailedSamples { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
}

/// <summary>One raw answer sample collected from an AI engine for a single prompt.</summary>
public sealed class AeoSweepResult
{
    public Guid Id { get; set; }
    public Guid SweepRunId { get; set; }
    public Guid SiteId { get; set; }
    public Guid PromptId { get; set; }
    public string Engine { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public bool WebSearchEnabled { get; set; } = true;
    public string ConditionsHash { get; set; } = string.Empty;
    public int SampleIndex { get; set; }
    public string RawAnswer { get; set; } = string.Empty;
    public List<string> CitedUrls { get; set; } = new();
    public bool Mentioned { get; set; }
    public bool Cited { get; set; }
    public int? Position { get; set; }
    public List<string> CompetitorMentions { get; set; } = new();
    public string Status { get; set; } = "completed";
    public string? ErrorMessage { get; set; }
    public DateTime ExecutedAt { get; set; }
}

/// <summary>Point-in-time technical AEO readiness snapshot for a site.</summary>
public sealed class AeoAuditSnapshot
{
    public Guid Id { get; set; }
    public Guid SiteId { get; set; }
    public Dictionary<string, bool> RobotsAllowedBots { get; set; } = new();
    public int PagesChecked { get; set; }
    public int DirectAnswerCount { get; set; }
    public int FaqSchemaCount { get; set; }
    public int ArticleSchemaCount { get; set; }
    public int HowToSchemaCount { get; set; }
    public List<AeoAuditFinding> Findings { get; set; } = new();
    public DateTime CreatedAt { get; set; }
}

/// <summary>A single page-level or robots.txt check outcome within an audit snapshot.</summary>
public sealed class AeoAuditFinding
{
    public string Url { get; set; } = string.Empty;
    public string Check { get; set; } = string.Empty;
    public bool Passed { get; set; }
    public string Detail { get; set; } = string.Empty;
}

/// <summary>A prioritized content or technical fix queued from AEO gaps.</summary>
public sealed class AeoGapAction
{
    public Guid Id { get; set; }
    public Guid SiteId { get; set; }
    public Guid? PromptId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string? TargetUrl { get; set; }
    public string Priority { get; set; } = "medium";
    public string Status { get; set; } = "open";
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>An operator-logged site change annotated on AEO trend charts.</summary>
public sealed class AeoChangeTag
{
    public Guid Id { get; set; }
    public Guid SiteId { get; set; }
    public DateOnly TagDate { get; set; }
    public string Category { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Notes { get; set; }
    public string? Url { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>Condition-matched aggregate AEO metrics for a site, engine, and time bucket.</summary>
public sealed class AeoScoreSummary
{
    public Guid SiteId { get; set; }
    public string Engine { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public bool WebSearchEnabled { get; set; }
    public string ConditionsHash { get; set; } = string.Empty;
    public DateTime PeriodStart { get; set; }
    public int TotalSamples { get; set; }
    public int SuccessfulSamples { get; set; }
    public int MentionCount { get; set; }
    public int CitationCount { get; set; }
    public double MentionRate { get; set; }
    public double CitationRate { get; set; }
    public double ShareOfVoice { get; set; }
    public Dictionary<string, int> CompetitorMentionCounts { get; set; } = new();
}

/// <summary>Input passed to an <c>IAeoEngineCollector</c> for a single prompt sample.</summary>
public sealed class AeoCollectRequest
{
    public string PromptText { get; set; } = string.Empty;
    public string SiteDomain { get; set; } = string.Empty;
    public string? Model { get; set; }
    public bool WebSearchEnabled { get; set; } = true;
}

/// <summary>Normalized output returned by an <c>IAeoEngineCollector</c>.</summary>
public sealed class AeoCollectResponse
{
    public string Engine { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public bool WebSearchEnabled { get; set; }
    public string RawAnswer { get; set; } = string.Empty;
    public List<string> CitedUrls { get; set; } = new();
    public bool Success { get; set; }
    public string? ErrorMessage { get; set; }
    public string? ErrorCode { get; set; }
}

/// <summary>Deterministic scoring outcome for one raw AI answer and its cited URLs.</summary>
public sealed class AeoAnswerEvaluation
{
    public bool Mentioned { get; set; }
    public bool Cited { get; set; }
    public int? Position { get; set; }
    public IReadOnlyList<string> MatchedBrandVariants { get; set; } = Array.Empty<string>();
    public IReadOnlyList<string> MatchedCitedUrls { get; set; } = Array.Empty<string>();
    public IReadOnlyList<string> CompetitorMentions { get; set; } = Array.Empty<string>();
}
