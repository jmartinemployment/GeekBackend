using System.Text;
using System.Text.RegularExpressions;
using GeekApplication.Models.Publishing;

namespace GeekAPI.Services.ContentCreator.DailyPosts;

/// <summary>The words of one daily post: its caption (with the closing lines) and the words drawn on its graphic.</summary>
/// <param name="Place">One of the daily places (<c>DailyPostPlaces.All</c>).</param>
/// <param name="Caption">The whole caption as it is saved, the closing lines included.</param>
/// <param name="Headline">The short headline on the graphic, in Sora.</param>
/// <param name="Burst">The few words on the orange starburst.</param>
/// <param name="Line">The one sentence under the picture, in Figtree.</param>
public sealed record DailyPostText(string Place, string Caption, string Headline, string Burst, string Line);

/// <summary>
/// Jeff's copy rules (GEEK_PROJECT_BRIEF.md, "Brand and copy rules"), held by code rather than by a prompt: every daily post is checked
/// here before it is drawn or saved, the words on its graphic as well as its caption. Each broken rule is named in a sentence the writer
/// is given to fix, and a post that still breaks one is not saved.
/// <list type="bullet">
/// <item>No em dash, en dash or any other dash character, and no hyphen standing in for one (" - ", "--"). A hyphen inside a word is fine.</item>
/// <item>"small businesses", never "SMB" or "SMBs".</item>
/// <item>No "Hypothetical" label, and no "Example:" label line: a made-up person is marked as an example inside the sentence that names them.</item>
/// <item>Addresses are plain text: no link scheme (https://) and no "www.". No markup of any kind: no tags, no bold or italic marks, no
/// [text](address), no backticks, no hashtags, no headings or bullets.</item>
/// <item>"Geek @ Your Spot", written exactly so, in every caption, and never another spelling of it anywhere.</item>
/// <item>The caption ends with the call to action, "Get Your Free AI Assessment", then geekatyourspot.com, each on its own line.</item>
/// <item>Full sentences: each line of the caption above the closing lines, and the line on the graphic, is a sentence that ends with a full
/// stop, a question mark or an exclamation mark. The headline and the starburst's words are headings and are exempt.</item>
/// <item>Every figure (a number, a percentage, an amount) is one the retrieved passages or news headlines hold.</item>
/// <item>Lengths each place and the graphic can carry.</item>
/// </list>
/// </summary>
public static partial class DailyPostCopyRules
{
    public const string BrandName = "Geek @ Your Spot";
    public const string CallToAction = "Get Your Free AI Assessment";
    public const string SiteAddress = "geekatyourspot.com";

    /// <summary>The closing lines every caption ends with, after a blank line.</summary>
    public static string Closing => $"\n\n{CallToAction}\n{SiteAddress}";

    public const int MaxHeadlineWords = 8;
    public const int MaxHeadlineCharacters = 60;
    public const int MaxBurstWords = 4;
    public const int MaxBurstCharacters = 28;
    public const int MaxLineCharacters = 120;

    /// <summary>The most characters a caption may be on each place, the closing lines included.</summary>
    public static int MaxCaptionCharacters(string place) => place switch
    {
        PostPlatforms.Instagram => 2200,
        PostPlatforms.GoogleBusiness => 1500,
        PostPlatforms.LinkedIn => 3000,
        PostPlatforms.Facebook => 3000,
        _ => 0,
    };

    /// <summary>
    /// The caption as it is saved: the writer's words, then the partner's landing line when there is one, then the closing lines, added here
    /// and never by the writer. Words that already end with that landing line are not given it twice.
    /// </summary>
    public static string WithClosing(string words, string? landingUrl = null)
    {
        var body = (words ?? "").Trim();
        if (landingUrl is null) return body + Closing;
        var plainLine = LandingBlock(landingUrl).TrimStart('\n');
        var legacyLine = $"{LearnMore}{landingUrl.Trim()}";
        if (body.EndsWith(plainLine, StringComparison.Ordinal)) body = body[..^plainLine.Length].TrimEnd();
        else if (body.EndsWith(legacyLine, StringComparison.Ordinal)) body = body[..^legacyLine.Length].TrimEnd();
        return body + LandingBlock(landingUrl) + Closing;
    }

    /// <summary>The words before the partner's landing page (Jeff, 9 Dec 2026), on its own line just before the closing lines.</summary>
    public const string LearnMore = "Learn more: ";

    /// <summary>
    /// Plain URL text without a link scheme or <c>www.</c> prefix (and without a trailing slash), so ad captions carry plain URL text
    /// rather than clickable <c>https://</c> links.
    /// </summary>
    public static string PlainAddress(string landingUrl)
    {
        var text = (landingUrl ?? "").Trim();
        if (text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) text = text[8..];
        else if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) text = text[7..];
        if (text.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) text = text[4..];
        return text.TrimEnd('/');
    }

    /// <summary>The landing page's paragraph as a caption carries it: a blank line, then "Learn more: " and the address as plain URL text.</summary>
    public static string LandingBlock(string landingUrl) => $"\n\n{LearnMore}{PlainAddress(landingUrl)}";

    /// <summary>Why <paramref name="landingUrl"/> cannot be a partner's landing page in a caption, or null when it can be (one rule, the plan's).</summary>
    public static string? LandingUrlProblem(string? landingUrl) =>
        GeekApplication.Models.ContentCreator.MultiAgent.DailyPostPlanLimits.LandingUrlProblem(landingUrl);

    /// <summary>
    /// The caption with the partner's landing page put on its own line just before the closing lines, every other character kept as it
    /// is; the caption as it is when that line is already there. A caption without the closing lines, or with another landing line, is
    /// refused.
    /// </summary>
    public static string WithLandingLine(string caption, string landingUrl)
    {
        if (LandingUrlProblem(landingUrl) is { } problem) throw new ArgumentException(problem, nameof(landingUrl));
        var text = caption ?? "";
        if (!text.EndsWith(Closing, StringComparison.Ordinal)) throw new ArgumentException("The caption does not end with its closing lines.", nameof(caption));
        var body = text[..^Closing.Length];
        if (body.EndsWith(LandingBlock(landingUrl), StringComparison.Ordinal)) return text;
        var legacyBlock = $"\n\n{LearnMore}{landingUrl.Trim()}";
        if (body.EndsWith(legacyBlock, StringComparison.Ordinal))
            return body[..^legacyBlock.Length].TrimEnd() + LandingBlock(landingUrl) + Closing;
        if (StrayLearnMore().IsMatch(body))
            throw new ArgumentException("The caption already has a landing line for another address.", nameof(caption));
        return body.TrimEnd() + LandingBlock(landingUrl) + Closing;
    }

    private const int Timeout = 2000;

    /// <summary>Every dash character there is, and the minus sign, which reads as one. The plain hyphen-minus is not among them.</summary>
    private static readonly char[] Dashes = ['‐', '‑', '‒', '–', '—', '―', '⸺', '⸻', '﹘', '﹣', '－', '−'];

    [GeneratedRegex(@"\bSMBs?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout)]
    private static partial Regex Smb();

    [GeneratedRegex(@"hypothetical", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout)]
    private static partial Regex Hypothetical();

    [GeneratedRegex(@"\b[a-z][a-z0-9+.\-]*://", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout)]
    private static partial Regex Scheme();

    [GeneratedRegex(@"\bwww\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout)]
    private static partial Regex Www();

    [GeneratedRegex(@"<\s*/?\s*[a-z!]|\*\*|__|\[[^\]]*\]\([^)]*\)|`|(?<![\w&])#[\p{L}\p{N}_]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout)]
    private static partial Regex Markup();

    [GeneratedRegex(@"^\s*(?:[*•>#]|-\s|\d+[.)]\s)", RegexOptions.CultureInvariant, Timeout)]
    private static partial Regex ListOrHeading();

    [GeneratedRegex(@"geek\s*@\s*your\s*spot|geek\s+at\s+your\s+spot|geekatyourspot(?!\.com\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout)]
    private static partial Regex BrandSpellings();

    [GeneratedRegex(@"^\s*(?:example|for example|hypothetical|note|disclaimer)\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout)]
    private static partial Regex LabelLine();

    /// <summary>A made-up person brought on stage: "Meet Maria", "Take Dan", or "Maria, a bakery owner".</summary>
    [GeneratedRegex(
        @"\b(?:Meet|Take|Consider|Picture|Imagine)\s+[A-Z][a-z]+\b|\b[A-Z][a-z]+,\s+(?:a|an|the)\s+(?:[a-z]+\s+){0,3}(?:owner|manager|founder|marketer|director|consultant|agent|realtor|dentist|plumber|baker|chef|coach)\b",
        RegexOptions.CultureInvariant, Timeout)]
    private static partial Regex Persona();

    [GeneratedRegex(@"\bexample\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout)]
    private static partial Regex ExampleWord();

    /// <summary>"Learn more:" anywhere, as the landing line starts; "learn more about" in a sentence is not it.</summary>
    [GeneratedRegex(@"\blearn\s+more\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout)]
    private static partial Regex StrayLearnMore();

    /// <summary>A figure as written: digits with their separators, an optional decimal part and an optional percent sign.</summary>
    [GeneratedRegex(@"\d[\d,]*(?:\.\d+)?%?", RegexOptions.CultureInvariant, Timeout)]
    private static partial Regex Figure();

    [GeneratedRegex(@"[.!?][""')\]]*$", RegexOptions.CultureInvariant, Timeout)]
    private static partial Regex SentenceEnd();

    [GeneratedRegex(@"(?<=[.!?])\s+", RegexOptions.CultureInvariant, Timeout)]
    private static partial Regex SentenceBreak();

    /// <summary>
    /// Every rule <paramref name="post"/> breaks, each as a sentence naming where; none when it keeps them all. <paramref name="sources"/>
    /// is the text every figure must come from: the retrieved passages, and on a News day the headlines.
    /// </summary>
    public static IReadOnlyList<string> Check(DailyPostText post, string sources) => Check(post, sources, null);

    /// <summary>
    /// <see cref="Check(DailyPostText, string)"/>, with the partner's landing page allowed in exactly one place: its own line, "Learn more: "
    /// and <paramref name="landingUrl"/> as plain text, just before the closing lines, which the caption must then carry. Any other link,
    /// or that address anywhere else, is refused as before. With no landing page, a caption may carry no link at all.
    /// </summary>
    public static IReadOnlyList<string> Check(DailyPostText post, string sources, string? landingUrl) =>
        Check(post, sources, landingUrl, MaxBurstWords, MaxBurstCharacters);

    /// <summary>
    /// <see cref="Check(DailyPostText, string, string?)"/> with the starburst held to <paramref name="maxBurstWords"/> words and
    /// <paramref name="maxBurstCharacters"/> characters: a campaign's callouts are longer than a daily post's starburst words.
    /// </summary>
    public static IReadOnlyList<string> Check(DailyPostText post, string sources, string? landingUrl, int maxBurstWords, int maxBurstCharacters)
    {
        ArgumentNullException.ThrowIfNull(post);
        var problems = new List<string>();
        if (landingUrl is not null)
        {
            if (LandingUrlProblem(landingUrl) is { } wrong) return [wrong];
            var full = (post.Caption ?? "").Replace("\r\n", "\n", StringComparison.Ordinal);
            var block = LandingBlock(landingUrl) + Closing;
            if (!full.EndsWith(block, StringComparison.Ordinal))
                problems.Add($"The caption does not carry \"{LearnMore}{PlainAddress(landingUrl)}\" on its own line just before its closing lines.");
            else
            {
                var max = MaxCaptionCharacters(post.Place);
                if (max > 0 && full.Length > max) problems.Add($"The caption is {full.Length:N0} characters; on {post.Place} it is at most {max:N0}. Use fewer words.");
                // The one allowed link is taken out, and the rest is held to every rule as a caption with no link.
                post = post with { Caption = full[..^block.Length] + Closing };
            }
        }

        // The landing line is added in one place and carried once: any other "Learn more:" (a second one, or one with no landing page) is refused.
        if (StrayLearnMore().IsMatch(post.Caption ?? ""))
            problems.Add(landingUrl is null
                ? $"The caption has a \"{LearnMore.Trim()}\" line; this plan names no landing page, so the caption carries none."
                : $"The caption has a \"{LearnMore.Trim()}\" line besides the one just before its closing lines; it carries exactly one.");

        var parts = new (string Name, string Text)[]
        {
            ("the caption", post.Caption ?? ""),
            ("the headline on the graphic", post.Headline ?? ""),
            ("the starburst's words", post.Burst ?? ""),
            ("the line on the graphic", post.Line ?? ""),
        };

        foreach (var (name, text) in parts) DrawnWordProblems(name, text, problems);

        CheckCaption(post, problems);
        CheckGraphicWords(post, problems, maxBurstWords, maxBurstCharacters);
        CheckPersonas(parts.Select(p => (p.Name, p.Text)), problems);
        CheckFigures(parts, sources ?? "", problems);
        return problems.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// The rules that hold for any words drawn on a graphic, as code writes them (the orange line, the tagline): no dash, no SMB, no
    /// "hypothetical", no link scheme or www., no markup, and the company named only as Geek @ Your Spot. None when it keeps them all.
    /// </summary>
    public static IReadOnlyList<string> CheckDrawnWords(string name, string text)
    {
        var problems = new List<string>();
        DrawnWordProblems(name, text ?? "", problems);
        return problems;
    }

    private static void DrawnWordProblems(string name, string text, List<string> problems)
    {
        {
            if (text.IndexOfAny(Dashes) >= 0) problems.Add($"{Cap(name)} has a dash character. Use a comma, a colon or a full stop; never an em or en dash.");
            if (text.Contains(" - ", StringComparison.Ordinal) || text.Contains("--", StringComparison.Ordinal))
                problems.Add($"{Cap(name)} uses a hyphen as a dash. Use a comma, a colon or a full stop.");
            if (Smb().IsMatch(text)) problems.Add($"{Cap(name)} says SMB. Say small businesses.");
            if (Hypothetical().IsMatch(text)) problems.Add($"{Cap(name)} says hypothetical. Mark a made-up person as an example inside the sentence instead.");
            if (Scheme().IsMatch(text)) problems.Add($"{Cap(name)} has a link scheme such as https://. Write an address as plain text with no scheme.");
            if (Www().IsMatch(text)) problems.Add($"{Cap(name)} has www. Write an address as plain text without it.");
            if (Markup().IsMatch(text)) problems.Add($"{Cap(name)} has markup or a hashtag. Write plain text only.");
            foreach (Match spelling in BrandSpellings().Matches(text))
            {
                if (!string.Equals(spelling.Value, BrandName, StringComparison.Ordinal))
                    problems.Add($"{Cap(name)} spells the company \"{spelling.Value}\". Write {BrandName}, exactly so.");
            }
        }
    }

    private static void CheckCaption(DailyPostText post, List<string> problems)
    {
        var caption = (post.Caption ?? "").Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!caption.EndsWith(Closing, StringComparison.Ordinal))
        {
            problems.Add($"The caption does not end with \"{CallToAction}\" and then {SiteAddress}, each on its own line after a blank line.");
            return;
        }

        var body = caption[..^Closing.Length];
        if (string.IsNullOrWhiteSpace(body)) problems.Add("The caption has no words before its closing lines.");
        if (body.Contains(CallToAction, StringComparison.OrdinalIgnoreCase))
            problems.Add("The caption says the call to action before its closing lines. It is said once, at the end, by code.");
        if (!body.Contains(BrandName, StringComparison.Ordinal)) problems.Add($"The caption does not name {BrandName}.");
        var max = MaxCaptionCharacters(post.Place);
        if (max == 0) problems.Add($"\"{post.Place}\" is not a place a daily post is written for.");
        else if (caption.Length > max) problems.Add($"The caption is {caption.Length:N0} characters; on {post.Place} it is at most {max:N0}. Use fewer words.");

        foreach (var line in body.Split('\n'))
        {
            var text = line.Trim();
            if (text.Length == 0) continue;
            if (ListOrHeading().IsMatch(line)) problems.Add($"The caption has a list or heading line (\"{Short(text)}\"). Write full sentences.");
            else if (LabelLine().IsMatch(text)) problems.Add($"The caption has a label line (\"{Short(text)}\"). Mark an example inside its sentence.");
            else if (!IsSentence(text)) problems.Add($"The caption line \"{Short(text)}\" is not a full sentence. End it with a full stop, a question mark or an exclamation mark.");
        }
    }

    private static void CheckGraphicWords(DailyPostText post, List<string> problems, int maxBurstWords, int maxBurstCharacters)
    {
        var headline = (post.Headline ?? "").Trim();
        if (headline.Length == 0) problems.Add("The graphic has no headline.");
        else if (Words(headline) > MaxHeadlineWords || headline.Length > MaxHeadlineCharacters)
            problems.Add($"The headline on the graphic is too long: at most {MaxHeadlineWords} words and {MaxHeadlineCharacters} characters.");
        if (headline.Contains('\n', StringComparison.Ordinal)) problems.Add("The headline on the graphic is one line.");

        var burst = (post.Burst ?? "").Trim();
        if (burst.Length == 0) problems.Add("The starburst has no words.");
        else if (Words(burst) > maxBurstWords || burst.Length > maxBurstCharacters)
            problems.Add($"The starburst's words are too long: at most {maxBurstWords} words and {maxBurstCharacters} characters.");

        var line = (post.Line ?? "").Trim();
        if (line.Length == 0) problems.Add("The graphic has no line under the picture.");
        else
        {
            if (line.Length > MaxLineCharacters) problems.Add($"The line on the graphic is {line.Length} characters; it is at most {MaxLineCharacters}.");
            if (!IsSentence(line)) problems.Add("The line on the graphic is not a full sentence. End it with a full stop, a question mark or an exclamation mark.");
        }
    }

    private static void CheckPersonas(IEnumerable<(string Name, string Text)> parts, List<string> problems)
    {
        foreach (var (name, text) in parts)
        {
            foreach (var sentence in SentenceBreak().Split(text.Replace('\n', ' ')))
            {
                if (Persona().IsMatch(sentence) && !ExampleWord().IsMatch(sentence))
                    problems.Add($"{Cap(name)} brings on a person (\"{Short(sentence.Trim())}\") without marking them as an example in that sentence. Say \"for example\" in it.");
            }
        }
    }

    private static void CheckFigures(IEnumerable<(string Name, string Text)> parts, string sources, List<string> problems)
    {
        var held = new HashSet<string>(Figure().Matches(sources).Select(m => Normal(m.Value)), StringComparer.Ordinal);
        foreach (var (name, text) in parts)
        {
            var words = name == "the caption" && text.EndsWith(Closing, StringComparison.Ordinal) ? text[..^Closing.Length] : text;
            foreach (Match figure in Figure().Matches(words))
            {
                var value = Normal(figure.Value);
                if (!held.Contains(value) && !held.Contains(value.TrimEnd('%')))
                    problems.Add($"{Cap(name)} states {figure.Value}, which no retrieved passage or headline holds. Use only figures from the sources, or none.");
            }
        }
    }

    /// <summary>A figure as compared: its thousands separators and a trailing separator dropped.</summary>
    private static string Normal(string figure) => figure.Replace(",", "", StringComparison.Ordinal).TrimEnd('.');

    private static bool IsSentence(string text)
    {
        if (!SentenceEnd().IsMatch(text)) return false;
        var first = text.TrimStart('"', '\'', '(');
        return first.Length > 0 && (char.IsUpper(first[0]) || char.IsDigit(first[0])) && Words(text) >= 3;
    }

    private static int Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    private static string Short(string text) => text.Length <= 60 ? text : text[..57] + "...";

    private static string Cap(string text) => text.Length == 0 ? text : new StringBuilder(text).Replace(text[0], char.ToUpperInvariant(text[0]), 0, 1).ToString();
}
