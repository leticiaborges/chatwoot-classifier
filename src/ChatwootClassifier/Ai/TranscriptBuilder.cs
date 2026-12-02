using System.Text;
using ChatwootClassifier.Data;

namespace ChatwootClassifier.Ai;

public static class TranscriptBuilder
{
    /// <summary>
    /// "CLIENTE: ..." / "AGENTE: ..." lines from MASKED text only, in chronological order.
    /// Private notes and activity messages are left out. Returns null when the customer wrote nothing.
    /// </summary>
    public static string? Build(IEnumerable<Message> messages, int maxCustomerMessages, int maxChars)
    {
        var sb = new StringBuilder();
        var customerMessages = 0;

        var visible = messages
            .Where(m => !m.IsPrivate && m.MessageType is MessageType.Incoming or MessageType.Outgoing)
            .Where(m => !string.IsNullOrWhiteSpace(m.MaskedText))
            .OrderBy(m => m.CreatedAt).ThenBy(m => m.Id);

        foreach (var m in visible)
        {
            var isCustomer = m.MessageType == MessageType.Incoming;
            if (isCustomer && ++customerMessages > maxCustomerMessages) break;

            var line = (isCustomer ? "CLIENTE: " : "AGENTE: ") + m.MaskedText!.ReplaceLineEndings(" ").Trim();
            if (sb.Length + line.Length + 1 > maxChars)
            {
                if (sb.Length == 0) sb.AppendLine(line[..maxChars]); // a single huge first message
                break;
            }
            sb.AppendLine(line);
        }

        return customerMessages == 0 ? null : sb.ToString().TrimEnd();
    }
}
