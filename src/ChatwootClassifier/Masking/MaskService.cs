using ChatwootClassifier.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ChatwootClassifier.Masking;

/// <summary>
/// Fills Message.MaskedText from OriginalText. Processes messages not yet masked (or all, with force).
/// Logs only counts and ids, never text or names.
/// </summary>
public class MaskService(AppDbContext db, IOptions<MaskingOptions> options, ILogger<MaskService> logger)
{
    private readonly string[] _companyNames = options.Value.CompanyNames;

    private const int BatchSize = 100;

    public async Task<MaskResult> RunAsync(bool force, CancellationToken ct)
    {
        var agentNames = await LoadAgentNamesAsync(db, ct);

        var pending = db.Messages.Where(m => m.OriginalText != null && (force || m.MaskedText == null));
        var conversationIds = await pending.Select(m => m.ConversationId).Distinct().OrderBy(id => id).ToListAsync(ct);

        logger.LogInformation(
            "Mascaramento: {Conversations} conversas pendentes, {Agents} nomes de agentes conhecidos, {Company} nomes de empresa configurados.",
            conversationIds.Count, agentNames.Count, _companyNames.Length);

        var result = new MaskResult();
        foreach (var batch in conversationIds.Chunk(BatchSize))
        {
            var conversations = await db.Conversations
                .Where(c => batch.Contains(c.Id))
                .Include(c => c.Messages)
                .ToListAsync(ct);

            foreach (var conversation in conversations)
                MaskConversation(conversation, agentNames, _companyNames, force, result);

            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            logger.LogInformation("{Messages} mensagens mascaradas até agora.", result.Messages);
        }

        logger.LogInformation(
            "Mascaramento concluído: {Messages} mensagens em {Conversations} conversas; {Flagged} ainda com suspeita de dado pessoal.",
            result.Messages, result.Conversations, result.FlaggedMessages);
        return result;
    }

    /// <summary>
    /// Agents' names are masked in every conversation (they mention each other).
    /// message_type is used instead of sender_type, which Chatwoot does not always fill.
    /// </summary>
    public static Task<List<string>> LoadAgentNamesAsync(AppDbContext db, CancellationToken ct) =>
        db.Messages
            .Where(m => m.MessageType == MessageType.Outgoing && m.SenderName != null)
            .Select(m => m.SenderName!)
            .Distinct()
            .ToListAsync(ct);

    /// <summary>Names to mask in one conversation. The conversation's messages must be loaded.</summary>
    public static KnownNames NamesFor(
        Conversation conversation, IReadOnlyCollection<string> agentNames, IReadOnlyCollection<string> companyNames)
    {
        var customerNames = conversation.Messages
            .Where(m => m.MessageType == MessageType.Incoming && m.SenderName != null)
            .Select(m => m.SenderName!)
            .Append(conversation.ContactName)
            .Concat(conversation.Messages.SelectMany(m => PiiMasker.GroupSenderNames(m.OriginalText)))
            .OfType<string>()
            .Distinct()
            .ToList();

        return new KnownNames(customerNames, agentNames, companyNames);
    }

    internal static void MaskConversation(
        Conversation conversation,
        IReadOnlyCollection<string> agentNames,
        IReadOnlyCollection<string> companyNames,
        bool force,
        MaskResult result)
    {
        var names = NamesFor(conversation, agentNames, companyNames);
        var touched = false;

        foreach (var message in conversation.Messages)
        {
            if (message.OriginalText is null || (!force && message.MaskedText is not null)) continue;

            message.MaskedText = PiiMasker.Mask(message.OriginalText, names);
            result.Messages++;
            touched = true;
            if (PiiDetector.ContainsPii(message.MaskedText)) result.FlaggedMessages++;
        }

        if (touched) result.Conversations++;
    }
}

public class MaskResult
{
    public int Conversations { get; set; }
    public int Messages { get; set; }

    /// <summary>Masked messages the detector still flags. The classify step blocks these conversations.</summary>
    public int FlaggedMessages { get; set; }
}
