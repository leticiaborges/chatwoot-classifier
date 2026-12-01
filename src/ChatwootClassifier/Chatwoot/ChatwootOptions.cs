namespace ChatwootClassifier.Chatwoot;

public class ChatwootOptions
{
    public const string Section = "Chatwoot";

    /// <summary>Chatwoot base URL, e.g. https://app.chatwoot.com</summary>
    public string BaseUrl { get; set; } = "";

    public int AccountId { get; set; }

    /// <summary>WhatsApp inbox ids. Required: the extract never reads inboxes outside this list.</summary>
    public int[] InboxIds { get; set; } = [];

    /// <summary>Access token of the dedicated Chatwoot user. Secret: user-secrets or CWC_Chatwoot__ApiToken.</summary>
    public string ApiToken { get; set; } = "";

    public void Validate()
    {
        var missing = new List<string>();
        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            missing.Add("Chatwoot:BaseUrl (URL https)");
        if (AccountId <= 0) missing.Add("Chatwoot:AccountId");
        if (InboxIds.Length == 0) missing.Add("Chatwoot:InboxIds");
        if (string.IsNullOrWhiteSpace(ApiToken)) missing.Add("Chatwoot:ApiToken");

        if (missing.Count > 0)
            throw new InvalidOperationException("Configuração do Chatwoot incompleta: " + string.Join(", ", missing));
    }
}
