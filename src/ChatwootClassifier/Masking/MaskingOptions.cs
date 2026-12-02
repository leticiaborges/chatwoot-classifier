namespace ChatwootClassifier.Masking;

public class MaskingOptions
{
    public const string Section = "Masking";

    /// <summary>
    /// Company/system names (e.g. "Acme Sistemas", "Acme"). Each entry is matched as a whole phrase,
    /// case- and accent-insensitive, and replaced by [NOME_EMPRESA] before any customer or agent name.
    /// </summary>
    public string[] CompanyNames { get; set; } = [];
}
