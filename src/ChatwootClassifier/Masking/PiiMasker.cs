using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ChatwootClassifier.Masking;

/// <summary>Known names of a conversation, replaced by a placeholder.</summary>
/// <param name="Company">Company/system names, replaced as whole phrases before any person name.</param>
public record KnownNames(
    IReadOnlyCollection<string> Customers,
    IReadOnlyCollection<string> Agents,
    IReadOnlyCollection<string>? Company = null)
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
    public const string CompanyPlaceholder = "[NOME_EMPRESA]";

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

        // Company names first, as whole phrases, so they are never taken for a person.
        var company = (names.Company ?? []).Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
        foreach (var phrase in company.OrderByDescending(c => c.Length)) // longer first
            text = PhrasePattern(phrase).Replace(text, CompanyPlaceholder);

        // Words of the company names are not person names
        var companyWords = new HashSet<string>(
            company.SelectMany(c => c.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Select(RemoveAccents),
            StringComparer.OrdinalIgnoreCase);

        // Customer names win over agent names when a part appears in both.
        text = ReplaceNames(text, names.Customers, CustomerPlaceholder, companyWords);
        text = ReplaceNames(text, names.Agents, AgentPlaceholder, companyWords);

        foreach (var rule in PiiPatterns.AfterNames)
            text = rule.Regex.Replace(text, rule.Placeholder);

        // WhatsApp group messages start with "**<phone> - <participant name>:**". The participant is not the
        // conversation contact, so the name may be unknown: replace the whole name segment.
        text = MaskedGroupHeader.Replace(text, "**[TELEFONE] - " + CustomerPlaceholder + ":**");

        return text;
    }

    // "**+55 47 99999-9999 - Fulano de Tal:**" at the start of a line (original text).
    private static readonly Regex GroupHeader = new(
        @"^\*\*\s*\+?[\d\s().-]{8,}?\s+-\s+(?<name>[^*\n]+?)\s*:\*\*",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    // Same header after the phone rule ran.
    private static readonly Regex MaskedGroupHeader = new(
        @"^\*\*\s*\[TELEFONE\]\s*-\s*[^*\n]+?:\*\*",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    /// <summary>Participant names from WhatsApp group headers, so their mentions elsewhere are masked too.</summary>
    public static IEnumerable<string> GroupSenderNames(string? originalText) =>
        string.IsNullOrEmpty(originalText)
            ? []
            : GroupHeader.Matches(originalText).Select(m => m.Groups["name"].Value.Trim()).Where(n => n.Length > 0);

    private static string ReplaceNames(string text, IEnumerable<string> fullNames, string placeholder, HashSet<string> excluded)
    {
        var parts = fullNames
            .SelectMany(SplitName)
            .Where(p => !excluded.Contains(RemoveAccents(p)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(p => p.Length); // longer first: "Mariana" before "Maria"

        foreach (var part in parts)
            text = PhrasePattern(part).Replace(text, placeholder);

        return text;
    }

    /// <summary>"Maria da Silva" → ["Maria", "Silva"]. Parts with digits (unnamed contacts are often a phone) are skipped.</summary>
    internal static IEnumerable<string> SplitName(string fullName) =>
        fullName.Split([' ', '.', ',', '-', '_', '(', ')', '/'], StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p.Length >= 3 && p.All(char.IsLetter) && !IgnoredNameParts.Contains(p));

    /// <summary>
    /// Whole-word, case- and accent-insensitive pattern: "joao" matches "João", "JOÃO".
    /// Words of a phrase may be separated by spaces, dots, dashes or underscores, or joined:
    /// "Acme Sistemas" matches "acme-sistemas" and "AcmeSistemas".
    /// </summary>
    private static Regex PhrasePattern(string phrase)
    {
        var words = RemoveAccents(phrase).ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var sb = new StringBuilder(@"(?<![\p{L}\d])");
        for (var i = 0; i < words.Length; i++)
        {
            if (i > 0) sb.Append(@"[\s._-]*");
            foreach (var c in words[i]) sb.Append(AccentClass(c));
        }
        sb.Append(@"(?![\p{L}\d])");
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
    // A group header whose participant name was not replaced by [CLIENTE].
    private static readonly Regex GroupHeaderWithName = new(
        @"^\*\*\s*\[TELEFONE\]\s*-(?>\s*)(?!\[CLIENTE\]:\*\*)[^*\n]+?:\*\*", // atomic: no backtracking into the spaces
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    public static IReadOnlyList<string> Detect(string? text)
    {
        if (string.IsNullOrEmpty(text)) return [];

        var found = PiiPatterns.All.Where(r => r.Regex.IsMatch(text)).Select(r => r.Placeholder).ToList();
        if (GroupHeaderWithName.IsMatch(text)) found.Add("[NOME_PARTICIPANTE]");
        return found;
    }

    public static bool ContainsPii(string? text) => Detect(text).Count > 0;
}
