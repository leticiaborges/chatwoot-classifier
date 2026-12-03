using ChatwootClassifier.Data;
using ChatwootClassifier.Masking;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ChatwootClassifier.Export;

public class ExportOptions
{
    public const string Section = "Export";

    /// <summary>Output folder, absolute or relative to the current directory. Git-ignored by default (exports/).</summary>
    public string OutputDirectory { get; set; } = "exports";
}

/// <summary>
/// Writes the classification result to an Excel file. No message text, contact ids or justification.
/// contact and agents are names (personal data): the file must be handled as sensitive.
/// </summary>
public class ExportService(AppDbContext db, IOptions<ExportOptions> options, ILogger<ExportService> logger)
{
    public const string SheetName = "Classificação";
    public static readonly string[] Header =
        ["conversation_id", "created_at", "inbox_id", "category", "confidence", "subject", "contact", "agents"];

    private const int SubjectColumn = 6;

    public async Task<string> RunAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var query = db.Classifications
            .Where(c => c.Status == ClassificationStatus.Ok)
            .Select(c => new
            {
                c.ConversationId,
                c.Conversation.CreatedAt,
                c.Conversation.InboxId,
                c.Category,
                c.Confidence,
                c.Subject,
            });

        // Same convention as extract: local time zone, --to inclusive.
        if (from is { } f) { var start = ToUtcStart(f); query = query.Where(r => r.CreatedAt >= start); }
        if (to is { } t) { var end = ToUtcStart(t.AddDays(1)); query = query.Where(r => r.CreatedAt < end); }

        var rows = await query.OrderBy(r => r.CreatedAt).ThenBy(r => r.ConversationId).ToListAsync(ct);
        var notExported = await db.Classifications.CountAsync(c => c.Status != ClassificationStatus.Ok, ct);
        var resanitized = 0;
        var participants = await LoadParticipantsAsync(rows.Select(r => r.ConversationId).ToList(), ct);

        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add(SheetName);

        for (var col = 0; col < Header.Length; col++)
            sheet.Cell(1, col + 1).Value = Header[col];

        var row = 2;
        foreach (var r in rows)
        {
            ct.ThrowIfCancellationRequested();

            // Last line of defense: the subject came from the AI and was already masked on save.
            var subject = r.Subject;
            if (PiiDetector.ContainsPii(subject))
            {
                subject = PiiMasker.Mask(subject!, KnownNames.None);
                resanitized++;
            }

            sheet.Cell(row, 1).Value = r.ConversationId;
            sheet.Cell(row, 2).Value = r.CreatedAt.ToLocalTime().DateTime;
            sheet.Cell(row, 3).Value = r.InboxId;
            sheet.Cell(row, 4).Value = r.Category;
            sheet.Cell(row, 5).Value = r.Confidence;
            // Assigned as a plain string value: stored as text, never as a formula (AI-written content).
            sheet.Cell(row, SubjectColumn).Value = subject;

            var (contact, agents) = participants.GetValueOrDefault(r.ConversationId);
            sheet.Cell(row, 7).Value = contact;
            sheet.Cell(row, 8).Value = agents;
            row++;
        }

        FormatSheet(sheet, rows.Count);

        var directory = Path.GetFullPath(options.Value.OutputDirectory);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"classification_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx");
        workbook.SaveAs(path);

        logger.LogInformation("Export concluído: {Rows} conversas em {Path}.", rows.Count, path);
        if (notExported > 0)
            logger.LogInformation("{Count} conversas sem status ok não foram exportadas (skipped, pii_check_failed ou error).", notExported);
        if (resanitized > 0)
            logger.LogWarning("{Count} assuntos tinham suspeita de dado pessoal e foram mascarados no export.", resanitized);

        return path;
    }

    private static void FormatSheet(IXLWorksheet sheet, int rowCount)
    {
        var header = sheet.Row(1);
        header.Style.Font.Bold = true;
        header.Style.Fill.BackgroundColor = XLColor.FromHtml("#DDEBF7");

        sheet.Column(2).Style.NumberFormat.Format = "yyyy-mm-dd hh:mm";
        sheet.Column(5).Style.NumberFormat.Format = "0.00";

        sheet.SheetView.FreezeRows(1);
        sheet.Range(1, 1, rowCount + 1, Header.Length).SetAutoFilter();
        sheet.Columns(1, Header.Length).AdjustToContents();
        sheet.Column(SubjectColumn).Width = 60;
    }

    /// <summary>
    /// Same rules as vw_classification: contact = first sender of type contact;
    /// agents = every sender of type user, comma-separated, in order of first message.
    /// </summary>
    private async Task<Dictionary<long, (string? Contact, string? Agents)>> LoadParticipantsAsync(
        List<long> conversationIds, CancellationToken ct)
    {
        var senders = await db.Messages
            .Where(m => conversationIds.Contains(m.ConversationId) && m.SenderName != null
                && (m.SenderType!.ToLower() == "contact" || m.SenderType!.ToLower() == "user"))
            .Select(m => new { m.ConversationId, m.SenderType, m.SenderName, m.CreatedAt, m.Id })
            .ToListAsync(ct);

        return senders
            .GroupBy(m => m.ConversationId)
            .ToDictionary(g => g.Key, g =>
            {
                var ordered = g.OrderBy(m => m.CreatedAt).ThenBy(m => m.Id).ToList();
                var contact = ordered.FirstOrDefault(m => m.SenderType!.Equals("contact", StringComparison.OrdinalIgnoreCase))?.SenderName;
                var agents = ordered
                    .Where(m => m.SenderType!.Equals("user", StringComparison.OrdinalIgnoreCase))
                    .Select(m => m.SenderName!)
                    .Distinct()
                    .ToList();
                return (contact, agents.Count == 0 ? null : string.Join(", ", agents));
            });
    }

    private static DateTimeOffset ToUtcStart(DateOnly date)
    {
        var local = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local)).ToUniversalTime();
    }
}
