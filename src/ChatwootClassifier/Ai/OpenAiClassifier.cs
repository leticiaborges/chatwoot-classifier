using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using ChatwootClassifier.Data;
using Microsoft.Extensions.Options;

namespace ChatwootClassifier.Ai;

public record AiClassification(string Category, decimal Confidence, string Subject, string Justification);

public interface IConversationClassifier
{
    /// <param name="transcript">Masked transcript only. Never pass original text here.</param>
    Task<AiClassification> ClassifyAsync(string transcript, CancellationToken ct);
}

/// <summary>Thrown when retrying other conversations is pointless (bad key, no credit, wrong model).</summary>
public class FatalAiException(string message) : Exception(message);

/// <summary>
/// OpenAI Chat Completions with Structured Outputs (strict JSON schema) and store=false.
/// Error messages carry status and error code only: never the request or response body.
/// </summary>
public class OpenAiClassifier(HttpClient http, IOptions<OpenAiOptions> options) : IConversationClassifier
{
    private readonly OpenAiOptions _options = options.Value;
    private string? _systemPrompt;

    /// <summary>
    /// Reads the system prompt from <see cref="OpenAiOptions.SystemPromptFile"/> once per run,
    /// so it can be changed without recompiling.
    /// </summary>
    internal string LoadSystemPrompt()
    {
        if (_systemPrompt is not null) return _systemPrompt;

        var path = Path.IsPathRooted(_options.SystemPromptFile)
            ? _options.SystemPromptFile
            : Path.Combine(AppContext.BaseDirectory, _options.SystemPromptFile);

        if (!File.Exists(path))
            throw new FatalAiException($"Arquivo de prompt não encontrado: {path}");

        var text = File.ReadAllText(path).Trim();
        if (text.Length == 0)
            throw new FatalAiException($"Arquivo de prompt vazio: {path}");

        return _systemPrompt = text;
    }

    internal static JsonObject ResponseFormat() => new()
    {
        ["type"] = "json_schema",
        ["json_schema"] = new JsonObject
        {
            ["name"] = "conversation_classification",
            ["strict"] = true,
            ["schema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["category"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray(Categories.All.Select(c => (JsonNode)c).ToArray()),
                    },
                    ["confidence"] = new JsonObject { ["type"] = "number" },
                    ["subject"] = new JsonObject { ["type"] = "string" },
                    ["justification"] = new JsonObject { ["type"] = "string" },
                },
                ["required"] = new JsonArray("category", "confidence", "subject", "justification"),
                ["additionalProperties"] = false,
            },
        },
    };

    public async Task<AiClassification> ClassifyAsync(string transcript, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
            throw new FatalAiException("OpenAI:ApiKey não configurada. Use dotnet user-secrets.");

        var systemPrompt = LoadSystemPrompt();

        var body = new JsonObject
        {
            ["model"] = _options.Model,
            ["store"] = false,
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = systemPrompt },
                new JsonObject { ["role"] = "user", ["content"] = "Conversa:\n" + transcript }),
            ["response_format"] = ResponseFormat(),
        };
        if (_options.Temperature is { } temperature) body["temperature"] = temperature;
        if (!string.IsNullOrWhiteSpace(_options.ReasoningEffort)) body["reasoning_effort"] = _options.ReasoningEffort;

        using var request = new HttpRequestMessage(HttpMethod.Post, "chat/completions") { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);

        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw await ErrorAsync(response, ct);

        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var choice = doc.RootElement.GetProperty("choices")[0];
        var finishReason = choice.TryGetProperty("finish_reason", out var fr) ? fr.GetString() : null;
        var message = choice.GetProperty("message");

        if (message.TryGetProperty("refusal", out var refusal) && refusal.ValueKind == JsonValueKind.String)
            throw new InvalidOperationException("A IA recusou classificar a conversa.");
        if (finishReason == "length")
            throw new InvalidOperationException("Resposta da IA cortada (finish_reason=length).");

        var content = message.GetProperty("content").GetString()
            ?? throw new InvalidOperationException("Resposta da IA sem conteúdo.");
        var parsed = JsonSerializer.Deserialize<AiClassification>(content, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException("Resposta da IA inválida.");

        if (!Categories.All.Contains(parsed.Category))
            throw new InvalidOperationException("Categoria fora da lista na resposta da IA.");

        return parsed with { Confidence = Math.Round(Math.Clamp(parsed.Confidence, 0m, 1m), 2) };
    }

    /// <summary>Builds an error from the status code and OpenAI's error code/type only.</summary>
    private static async Task<Exception> ErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        string? code = null;
        try
        {
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            if (doc.RootElement.TryGetProperty("error", out var error))
                code = new[] { "code", "type" }
                    .Select(p => error.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null)
                    .FirstOrDefault(v => v is not null);
        }
        catch (JsonException) { }

        var text = $"OpenAI respondeu {(int)response.StatusCode}" + (code is null ? "." : $" ({code}).");
        // 400 is usually a bad parameter (e.g. temperature on a reasoning model): it would fail for every conversation.
        return response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized
                   or HttpStatusCode.Forbidden or HttpStatusCode.NotFound
            || code is "insufficient_quota" or "model_not_found" or "invalid_api_key"
            ? new FatalAiException(text)
            : new HttpRequestException(text, null, response.StatusCode);
    }
}
