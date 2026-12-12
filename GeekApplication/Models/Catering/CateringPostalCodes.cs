using System.Text.RegularExpressions;

namespace GeekApplication.Models.Catering;

/// <summary>
/// Postal codes a delivery zone serves (blueprint 1.4). A code is trimmed, upper-cased and its spaces collapsed, and a US ZIP+4
/// ("33131-1234" or "331311234") is reduced to its five digits, so an address typed either way matches the stored code.
/// </summary>
public static partial class CateringPostalCodes
{
    public const int MaxPerZone = 500;

    /// <summary>The normalized code, or null when the text is not a postal code (2 to 12 letters, digits, spaces or hyphens).</summary>
    public static string? Normalize(string? raw)
    {
        var text = Spaces().Replace(raw?.Trim() ?? "", " ").ToUpperInvariant();
        var zip = ZipPlusFour().Match(text);
        if (zip.Success) text = zip.Groups[1].Value;
        return Shape().IsMatch(text) ? text : null;
    }

    /// <summary>A list typed in Settings, one code per line or separated by commas or semicolons. Null names the first bad entry.</summary>
    public static (IReadOnlyList<string>? Codes, string? Error) ParseList(IEnumerable<string> raw)
    {
        var codes = new List<string>();
        foreach (var entry in raw.SelectMany(x => (x ?? "").Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries)))
        {
            if (entry.Trim().Length == 0) continue;
            var code = Normalize(entry);
            if (code is null) return (null, $"\"{entry.Trim()}\" is not a postal code.");
            if (!codes.Contains(code)) codes.Add(code);
        }
        if (codes.Count > MaxPerZone) return (null, $"A zone lists at most {MaxPerZone} postal codes.");
        return (codes, null);
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"^(\d{5})-?\d{4}$")]
    private static partial Regex ZipPlusFour();

    [GeneratedRegex(@"^[A-Z0-9][A-Z0-9 -]{0,10}[A-Z0-9]$")]
    private static partial Regex Shape();
}
