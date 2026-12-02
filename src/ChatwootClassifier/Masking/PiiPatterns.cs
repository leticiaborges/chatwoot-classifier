using System.Text.RegularExpressions;

namespace ChatwootClassifier.Masking;

/// <summary>
/// Regex rules for Brazilian personal data, in the order they are applied.
/// Order matters: e-mail before URL (an e-mail domain looks like a URL),
/// CNPJ before CPF, card and phone before the generic long-number rule.
/// </summary>
internal static partial class PiiPatterns
{
    public record Rule(string Placeholder, Regex Regex);

    // No digit/letter immediately before or after: safer than \b around "+", "(" and "-".
    private const string NotDigitBefore = @"(?<![\d])";
    private const string NotDigitAfter = @"(?![\d])";

    [GeneratedRegex(@"[\w.+-]+@[\w-]+(?:\.[\w-]+)+", RegexOptions.CultureInvariant)]
    private static partial Regex Email();

    [GeneratedRegex(@"(?:https?://|www\.)\S+|\b[\w-]+(?:\.[\w-]+)*\.(?:com|net|org|io|app|dev|gov|edu)(?:\.br)?(?:/\S*)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Url();

    [GeneratedRegex(NotDigitBefore + @"\d{2}\.?\d{3}\.?\d{3}/?\d{4}-?\d{2}" + NotDigitAfter)]
    private static partial Regex Cnpj();

    [GeneratedRegex(NotDigitBefore + @"\d{3}\.\d{3}\.\d{3}-?\d{2}|\d{3}\d{3}\d{3}-\d{2}" + NotDigitAfter)]
    private static partial Regex Cpf();

    [GeneratedRegex(NotDigitBefore + @"\d{1,2}\.\d{3}\.\d{3}-?[\dxX]" + NotDigitAfter)]
    private static partial Regex Rg();

    [GeneratedRegex(NotDigitBefore + @"\d{4}[ .-]?\d{4}[ .-]?\d{4}[ .-]?\d{1,7}" + NotDigitAfter)]
    private static partial Regex Card();

    // +55 (11) 99999-8888 | 11 99999 8888 | (11)3333-4444 | 99999-8888 | +1 415 555 0100
    [GeneratedRegex(
        @"\+\d{1,3}[\s.-]?\(?\d{1,4}\)?(?:[\s.-]?\d){6,10}" + NotDigitAfter +
        "|" + NotDigitBefore + @"\(?\d{2}\)?[\s.-]?9?\d{4}[\s.-]?\d{4}" + NotDigitAfter +
        "|" + NotDigitBefore + @"9?\d{4}-\d{4}" + NotDigitAfter)]
    private static partial Regex Phone();

    [GeneratedRegex(NotDigitBefore + @"\d{5}-\d{3}" + NotDigitAfter)]
    private static partial Regex Cep();

    // Protocols, account numbers, unformatted CPF/phone/CEP...: any run of 6+ digits.
    [GeneratedRegex(NotDigitBefore + @"\d{6,}" + NotDigitAfter)]
    private static partial Regex LongNumber();

    /// <summary>Rules that must run before known names are replaced (their text may contain a name).</summary>
    public static readonly Rule[] BeforeNames =
    [
        new("[EMAIL]", Email()),
        new("[URL]", Url()),
    ];

    public static readonly Rule[] AfterNames =
    [
        new("[CNPJ]", Cnpj()),
        new("[CPF]", Cpf()),
        new("[RG]", Rg()),
        new("[CARTAO]", Card()),
        new("[TELEFONE]", Phone()),
        new("[CEP]", Cep()),
        new("[NUMERO]", LongNumber()),
    ];

    public static IEnumerable<Rule> All => BeforeNames.Concat(AfterNames);
}
