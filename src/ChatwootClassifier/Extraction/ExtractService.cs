using ChatwootClassifier.Chatwoot;
using ChatwootClassifier.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ChatwootClassifier.Extraction;

/// <summary>
/// Copies conversations and messages from Chatwoot into Postgres. Idempotent: rows are upserted by Chatwoot id.
/// Logs only ids and counts, never message content or names.
/// </summary>
public class ExtractService(ChatwootClient chatwoot, AppDbContext db, ILogger<ExtractService> logger)
{
    public async Task<ExtractionRun> RunAsync(DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from) throw new ArgumentException("--to deve ser maior ou igual a --from.");

        // Dates are read in the machine's local time zone; --to is inclusive.
        var fromTs = ToLocalStart(from);
        var toTs = ToLocalStart(to.AddDays(1));

        var run = new ExtractionRun { From = from, To = to, StartedAt = DateTimeOffset.UtcNow };
        db.ExtractionRuns.Add(run);
        await db.SaveChangesAsync(ct);

        logger.LogInformation("Extração {RunId} iniciada: {From} a {To}.", run.Id, from, to);
        if (chatwoot.AllInboxes)
            logger.LogWarning("Chatwoot:InboxIds vazio: extraindo de TODAS as inboxes da conta, não só WhatsApp.");

        await foreach (var conversation in chatwoot.GetConversationsAsync(fromTs, toTs, ct))
        {
            var messages = await chatwoot.GetMessagesAsync(conversation.Id, ct);
            await UpsertAsync(conversation, messages, ct);

            run.ConversationsCount++;
            run.MessagesCount += messages.Count;
            if (run.ConversationsCount % 50 == 0)
                logger.LogInformation("{Count} conversas processadas.", run.ConversationsCount);
        }

        run.FinishedAt = DateTimeOffset.UtcNow;
        db.ExtractionRuns.Update(run); // the tracker is cleared after each conversation
        await db.SaveChangesAsync(ct);

        logger.LogInformation("Extração {RunId} concluída: {Conversations} conversas, {Messages} mensagens.",
            run.Id, run.ConversationsCount, run.MessagesCount);
        return run;
    }

    internal async Task UpsertAsync(ChatwootConversation source, IReadOnlyList<ChatwootMessage> sourceMessages, CancellationToken ct)
    {
        var conversation = await db.Conversations
            .Include(c => c.Messages)
            .SingleOrDefaultAsync(c => c.Id == source.Id, ct);

        if (conversation is null)
        {
            conversation = new Conversation { Id = source.Id };
            db.Conversations.Add(conversation);
        }

        conversation.InboxId = source.InboxId;
        conversation.Status = source.Status;
        conversation.ContactId = source.Meta?.Sender?.Id;
        conversation.ContactName = source.Meta?.Sender?.Name;
        conversation.CreatedAt = source.CreatedAt;
        conversation.LastActivityAt = source.LastActivityAt
            ?? sourceMessages.Select(m => m.CreatedAt).DefaultIfEmpty(source.CreatedAt).Max();

        var existing = conversation.Messages.ToDictionary(m => m.Id);
        foreach (var m in sourceMessages)
        {
            if (!existing.TryGetValue(m.Id, out var message))
            {
                message = new Message { Id = m.Id, ConversationId = conversation.Id };
                conversation.Messages.Add(message);
            }

            // Text changed (edited message): drop the old masked version so the mask step redoes it.
            if (message.OriginalText != m.Content) message.MaskedText = null;

            message.OriginalText = m.Content;
            message.MessageType = (MessageType)m.MessageType;
            message.IsPrivate = m.Private;
            message.SenderType = m.SenderType ?? m.Sender?.Type;
            message.SenderName = m.Sender?.Name;
            message.CreatedAt = m.CreatedAt;
        }

        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
    }

    private static DateTimeOffset ToLocalStart(DateOnly date)
    {
        var local = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }
}
