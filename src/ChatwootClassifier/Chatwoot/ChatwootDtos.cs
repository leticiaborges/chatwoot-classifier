using System.Text.Json;
using System.Text.Json.Serialization;

namespace ChatwootClassifier.Chatwoot;

public record ChatwootConversation(
    long Id,
    int InboxId,
    string Status,
    [property: JsonConverter(typeof(FlexibleTimestampConverter))] DateTimeOffset CreatedAt,
    [property: JsonConverter(typeof(FlexibleTimestampConverter))] DateTimeOffset? LastActivityAt,
    ChatwootConversationMeta? Meta);

public record ChatwootConversationMeta(ChatwootSender? Sender);

/// <summary>Type is "contact" or "user" in the messages endpoint, which may not send sender_type.</summary>
public record ChatwootSender(long? Id, string? Name, string? Type = null);

public record ChatwootMessage(
    long Id,
    string? Content,
    short MessageType,
    bool Private,
    [property: JsonConverter(typeof(FlexibleTimestampConverter))] DateTimeOffset CreatedAt,
    string? SenderType,
    ChatwootSender? Sender);

/// <summary>Chatwoot returns timestamps as unix seconds in some endpoints and ISO strings in others.</summary>
public class FlexibleTimestampConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.Number => DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64()),
            JsonTokenType.String when long.TryParse(reader.GetString(), out var unix) => DateTimeOffset.FromUnixTimeSeconds(unix),
            // Npgsql only writes UTC offsets to timestamptz.
            JsonTokenType.String => DateTimeOffset.Parse(reader.GetString()!, System.Globalization.CultureInfo.InvariantCulture).ToUniversalTime(),
            _ => throw new JsonException($"Timestamp inesperado: {reader.TokenType}"),
        };

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteNumberValue(value.ToUnixTimeSeconds());
}
