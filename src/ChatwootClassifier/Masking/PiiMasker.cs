using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ChatwootClassifier.Masking;

/// <summary>Known people of a conversation, whose names are replaced by a role placeholder.</summary>
public record KnownNames(IReadOnlyCollection<string> Customers, IReadOnlyCollection<string> Agents)
{
    public static readonly KnownNames None = new([], []);
}

/// <summary>
/// Replaces personal data with placeholders such as [TELEFONE] or [CLIENTE].
/// Pure and deterministic: no I/O, safe to run again on already-masked text.
/// </summary>
public static class PiiMasker
{
    public const string CustomerPlaceholder = "[CLIENTE]";
    public const string AgentPlaceholder = "[AGENTE]";

    // Name parts that are too common to mask on their own.
    private static readonly HashSet<string> IgnoredNameParts = new(StringComparer.OrdinalIgnoreCase)
    {
        "da", "de", "do", "das", "dos", "e", "di", "du", "van", "von",
        "sr", "sra", "dr", "dra", "jr", "filho", "neto",
    };

    public static string Mask(string text, KnownNames names)
    {
        if (string.IsNullOrEmpty(text)) return text;

        foreach (var rule in PiiPatterns.BeforeNames)
            text = rule.Regex.Replace(text, rule.Placeholder);

        // Customer names win over agent names when a part appears in both.
        text = ReplaceNames(text, names.Customers, CustomerPlaceholder);
        text = ReplaceNames(text, names.Agents, AgentPlaceholder);

        foreach (var rule in PiiPatterns.AfterNames)
            text = rule.Regex.Replace(text, rule.Placeholder);

        return text;
    }

    private static string ReplaceNames(string text, IEnumerable<string> fullNames, string placeholder)
    {
        var parts = fullNames
            .SelectMany(SplitName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(p => p.Length); // longer first: "Mariana" before "Maria"

        foreach (var part in parts)
            text = NamePattern(part).Replace(text, placeholder);

        return text;
    }

    /// <summary>"Maria da Silva" → ["Maria", "Silva"]. Parts with digits (unnamed contacts are often a phone) are skipped.</summary>
    internal static IEnumerable<string> SplitName(string fullName) =>
        fullName.Split([' ', '.', ',', '-', '_', '(', ')', '/'], StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p.Length >= 3 && p.All(char.IsLetter) && !IgnoredNameParts.Contains(p));

    /// <summary>Whole-word, case- and accent-insensitive pattern: "joao" matches "João", "JOÃO".</summary>
    private static Regex NamePattern(string name)
    {
        var sb = new StringBuilder(@"(?<!\p{L})");
        foreach (var c in RemoveAccents(name).ToLowerInvariant())
            sb.Append(AccentClass(c));
        sb.Append(@"(?!\p{L})");
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static string AccentClass(char c) => c switch
    {
        'a' => "[aáàâãä]",
        'e' => "[eéèêë]",
        'i' => "[iíìîï]",
        'o' => "[oóòôõö]",
        'u' => "[uúùûü]",
        'c' => "[cç]",
        'n' => "[nñ]",
        _ => Regex.Escape(c.ToString()),
    };

    private static string RemoveAccents(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s.Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }
}

/// <summary>
/// Safety net: tells whether a text still looks like it has personal data.
/// Returns only the kinds found (e.g. "[TELEFONE]"), never the matched values.
/// </summary>
public static class PiiDetector
{
    public static IReadOnlyList<string> Detect(string? text) =>
        string.IsNullOrEmpty(text)
            ? []
            : PiiPatterns.All.Where(r => r.Regex.IsMatch(text)).Select(r => r.Placeholder).ToList();

    public static bool ContainsPii(string? text) => Detect(text).Count > 0;
}
