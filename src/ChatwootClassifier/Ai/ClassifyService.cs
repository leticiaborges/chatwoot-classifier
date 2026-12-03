using ChatwootClassifier.Data;
using ChatwootClassifier.Masking;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ChatwootClassifier.Ai;

public class ClassifyResult
{
    public int Classified { get; set; }
    public int Skipped { get; set; }
    public int PiiBlocked { get; set; }
    public int PendingMask { get; set; }
    public int Errors { get; set; }

    /// <summary>Conversations that would be sent to the AI (dry-run) or were sent.</summary>
    public int AiCalls { get; set; }

    public Dictionary<string, int> ByCategory { get; } = [];
}

/// <summary>
/// Classifies conversations with the AI. Only masked text is ever sent, and only after the PII gate.
/// Logs ids, statuses and counts, never text.
/// </summary>
public class ClassifyService(
    AppDbContext db,
    IConversationClassifier classifier,
    IOptions<ClassificationOptions> classificationOptions,
    IOptions<MaskingOptions> maskingOptions,
    ILogger<ClassifyService> logger)
{
    private const int BatchSize = 50;
    private readonly ClassificationOptions _options = classificationOptions.Value;
    private readonly string[] _companyNames = maskingOptions.Value.CompanyNames;

    /// <param name="force">Reclassify every conversation, e.g. after changing the prompt.</param>
    public async Task<ClassifyResult> RunAsync(int? limit, bool dryRun, CancellationToken ct, bool force = false)
    {
        var ids = await db.Conversations
            .Where(c => force
                || c.Classification == null
                || c.Classification.Status == ClassificationStatus.Error
                || c.Classification.Status == ClassificationStatus.PiiCheckFailed
                || c.LastActivityAt > c.Classification.ClassifiedAt)
            .OrderBy(c => c.Id)
            .Select(c => c.Id)
            .ToListAsync(ct);

        logger.LogInformation("Classificação{DryRun}: {Count} conversas a avaliar{Limit}.",
            dryRun ? " (dry-run, nada será enviado)" : "", ids.Count, limit is null ? "" : $", limite de {limit} chamadas à IA");

        var agentNames = await MaskService.LoadAgentNamesAsync(db, ct);
        var result = new ClassifyResult();

        foreach (var batch in ids.Chunk(BatchSize))
        {
            var conversations = await db.Conversations
                .Where(c => batch.Contains(c.Id))
                .Include(c => c.Messages)
                .Include(c => c.Classification)
                .OrderBy(c => c.Id)
                .ToListAsync(ct);

            foreach (var conversation in conversations)
            {
                if (limit is not null && result.AiCalls >= limit) break;
                await ProcessAsync(conversation, agentNames, dryRun, result, ct);
            }

            if (!dryRun) await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            if (limit is not null && result.AiCalls >= limit) break;
        }

        logger.LogInformation(
            "Classificação concluída{DryRun}: {Classified} classificadas, {Skipped} sem mensagem do cliente, " +
            "{Pii} bloqueadas por suspeita de dado pessoal, {PendingMask} aguardando mask, {Errors} com erro, {Calls} chamadas à IA.",
            dryRun ? " (dry-run)" : "", result.Classified, result.Skipped, result.PiiBlocked, result.PendingMask, result.Errors, result.AiCalls);
        foreach (var (category, count) in result.ByCategory.OrderByDescending(kv => kv.Value))
            logger.LogInformation("  {Category}: {Count}", category, count);

        return result;
    }

    internal async Task ProcessAsync(Conversation conversation, IReadOnlyCollection<string> agentNames, bool dryRun, ClassifyResult result, CancellationToken ct)
    {
        // Every message with text must be masked first: never fall back to original text.
        if (conversation.Messages.Any(m => m.OriginalText != null && m.MaskedText == null))
        {
            result.PendingMask++;
            return;
        }

        var transcript = TranscriptBuilder.Build(conversation.Messages, _options.MaxCustomerMessages, _options.MaxTranscriptChars);
        if (transcript is null)
        {
            result.Skipped++;
            Save(conversation, ClassificationStatus.Skipped, dryRun);
            return;
        }

        var found = PiiDetector.Detect(transcript);
        if (found.Count > 0)
        {
            result.PiiBlocked++;
            logger.LogWarning("Conversa {Id} bloqueada: suspeita de {Kinds}.", conversation.Id, string.Join(", ", found));
            Save(conversation, ClassificationStatus.PiiCheckFailed, dryRun, error: "Suspeita de: " + string.Join(", ", found));
            return;
        }

        result.AiCalls++;
        if (dryRun) return;

        try
        {
            var ai = await classifier.ClassifyAsync(transcript, ct);

            // The AI writes free text: mask it again before storing.
            var names = MaskService.NamesFor(conversation, agentNames, _companyNames);
            var classification = Save(conversation, ClassificationStatus.Ok, dryRun);
            classification.Category = ai.Category;
            classification.Confidence = ai.Confidence;
            classification.Subject = Truncate(PiiMasker.Mask(ai.Subject.Trim(), names), Classification.SubjectMaxLength);
            classification.Justification = PiiMasker.Mask(ai.Justification.Trim(), names);

            result.Classified++;
            result.ByCategory[ai.Category] = result.ByCategory.GetValueOrDefault(ai.Category) + 1;
        }
        catch (FatalAiException)
        {
            throw; // bad key, quota, model: stop instead of failing every conversation
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result.Errors++;
            logger.LogWarning("Conversa {Id}: erro na classificação: {Error}", conversation.Id, ex.Message);
            Save(conversation, ClassificationStatus.Error, dryRun, error: Truncate(ex.Message, 500));
        }
    }

    private static Classification Save(Conversation conversation, string status, bool dryRun, string? error = null)
    {
        var c = conversation.Classification ??= new Classification { ConversationId = conversation.Id };
        if (dryRun) return c;

        c.Status = status;
        c.ErrorMessage = error;
        c.ClassifiedAt = DateTimeOffset.UtcNow;
        c.Category = null;
        c.Confidence = null;
        c.Subject = null;
        c.Justification = null;
        return c;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
