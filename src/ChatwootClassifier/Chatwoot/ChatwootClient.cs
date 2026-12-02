using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace ChatwootClassifier.Chatwoot;

/// <summary>
/// Read-only access to the Chatwoot application API.
/// Never logs request or response bodies: they contain personal data.
/// </summary>
public class ChatwootClient(HttpClient http, IOptions<ChatwootOptions> options)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private readonly ChatwootOptions _options = options.Value;

    private string AccountPath => $"api/v1/accounts/{_options.AccountId}";

    public bool AllInboxes => _options.AllInboxes;

    /// <summary>
    /// Conversations in the configured inboxes created in [from, to) (UTC), using the filter endpoint, page by page.
    /// The date filter sent to Chatwoot is widened by one day on each side and then applied exactly here,
    /// so date/time-zone handling on the server side cannot drop conversations.
    /// </summary>
    public async IAsyncEnumerable<ChatwootConversation> GetConversationsAsync(
        DateTimeOffset from, DateTimeOffset to, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var filters = new List<object>();
        if (!_options.AllInboxes)
            filters.Add(new { attribute_key = "inbox_id", filter_operator = "equal_to", values = _options.InboxIds, query_operator = "and" });
        filters.Add(new { attribute_key = "created_at", filter_operator = "is_greater_than", values = new[] { from.UtcDateTime.AddDays(-1).ToString("yyyy-MM-dd") }, query_operator = "and" });
        filters.Add(new { attribute_key = "created_at", filter_operator = "is_less_than", values = new[] { to.UtcDateTime.AddDays(1).ToString("yyyy-MM-dd") }, query_operator = (string?)null });

        var body = new { payload = filters };

        for (var page = 1; ; page++)
        {
            using var response = await http.PostAsJsonAsync($"{AccountPath}/conversations/filter?page={page}", body, ct);
            await EnsureSuccessAsync(response, "filtrar conversas");

            var items = await ReadPayloadAsync<ChatwootConversation>(response, ct);
            if (items.Count == 0) yield break;

            foreach (var c in items)
            {
                if (c.CreatedAt >= from && c.CreatedAt < to && (_options.AllInboxes || _options.InboxIds.Contains(c.InboxId)))
                    yield return c;
            }
        }
    }

    /// <summary>All messages of a conversation, oldest first. Chatwoot pages backwards with ?before=&lt;message id&gt;.</summary>
    public async Task<List<ChatwootMessage>> GetMessagesAsync(long conversationId, CancellationToken ct = default)
    {
        var all = new Dictionary<long, ChatwootMessage>();
        long? before = null;

        while (true)
        {
            var url = $"{AccountPath}/conversations/{conversationId}/messages" + (before is null ? "" : $"?before={before}");
            using var response = await http.GetAsync(url, ct);
            await EnsureSuccessAsync(response, $"ler mensagens da conversa {conversationId}");

            var items = await ReadPayloadAsync<ChatwootMessage>(response, ct);
            var added = items.Count(m => all.TryAdd(m.Id, m));
            if (items.Count == 0 || added == 0) break;

            before = items.Min(m => m.Id);
        }

        return all.Values.OrderBy(m => m.CreatedAt).ThenBy(m => m.Id).ToList();
    }

    /// <summary>Handles both "{ payload: [...] }" and "{ data: { payload: [...] } }" response shapes.</summary>
    private static async Task<List<T>> ReadPayloadAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var root = doc.RootElement;
        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object) root = data;

        if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Resposta do Chatwoot sem 'payload'.");

        return payload.Deserialize<List<T>>(Json) ?? [];
    }

    /// <summary>Error message carries only the status code, never the body.</summary>
    private static Task EnsureSuccessAsync(HttpResponseMessage response, string action)
    {
        if (response.IsSuccessStatusCode) return Task.CompletedTask;
        throw new HttpRequestException(
            $"Chatwoot respondeu {(int)response.StatusCode} ao {action}.", null, response.StatusCode);
    }
}
