namespace ChatwootClassifier.Ai;

public class OpenAiOptions
{
    public const string Section = "OpenAI";

    public string BaseUrl { get; set; } = "https://api.openai.com/v1/";

    /// <summary>Secret: user-secrets or CWC_OpenAI__ApiKey. Use a key from a dedicated project with a spend limit.</summary>
    public string ApiKey { get; set; } = "";

    public string Model { get; set; } = "gpt-5-mini";

    /// <summary>Sent only when set. Reasoning models (gpt-5 family) accept only the default and reject other values.</summary>
    public double? Temperature { get; set; }

    /// <summary>Sent only when set: "minimal", "low", "medium" or "high" (reasoning models only).</summary>
    public string? ReasoningEffort { get; set; }

    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>System prompt file: absolute, or relative to the executable's folder. Read at runtime.</summary>
    public string SystemPromptFile { get; set; } = "Prompts/system-prompt.txt";
}

public class ClassificationOptions
{
    public const string Section = "Classification";

    /// <summary>Transcript is cut after this many customer messages.</summary>
    public int MaxCustomerMessages { get; set; } = 30;

    /// <summary>Hard cap on transcript size sent to the AI (cost control).</summary>
    public int MaxTranscriptChars { get; set; } = 12000;
}
