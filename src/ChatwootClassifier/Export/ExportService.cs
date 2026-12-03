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
    [
        "conversation_id", "created_at", "inbox_id", "status", "category", "confidence",
        "subject", "error_message", "contact", "agents",
    ];

    /// <summary>Value of the status column for conversations the classify step has not seen yet.</summary>
    public const string NotClassified = "not_classified";

    private const int CreatedAtColumn = 2;
    private const int ConfidenceColumn = 6;
    private const int SubjectColumn = 7;

    /// <summary>Exports every conversation in the period, whatever its classification status (or none).</summary>
    public async Task<string> RunAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var query = db.Conversations
            .Select(c => new
            {
                ConversationId = c.Id,
                c.CreatedAt,
                c.InboxId,
                Status = c.Classification == null ? null : c.Classification.Status,
                Category = c.Classification == null ? null : c.Classification.Category,
                Confidence = c.Classification == null ? null : c.Classification.Confidence,
                Subject = c.Classification == null ? null : c.Classification.Subject,
                // Status codes and PII kinds only, never message content (see ClassifyService).
                ErrorMessage = c.Classification == null ? null : c.Classification.ErrorMessage,
            });

        // Same convention as extract: local time zone, --to inclusive.
        if (from is { } f) { var start = ToUtcStart(f); query = query.Where(r => r.CreatedAt >= start); }
        if (to is { } t) { var end = ToUtcStart(t.AddDays(1)); query = query.Where(r => r.CreatedAt < end); }

        var rows = await query.OrderBy(r => r.CreatedAt).ThenBy(r => r.ConversationId).ToListAsync(ct);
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
            sheet.Cell(row, CreatedAtColumn).Value = r.CreatedAt.ToLocalTime().DateTime;
            sheet.Cell(row, 3).Value = r.InboxId;
            sheet.Cell(row, 4).Value = r.Status ?? NotClassified;
            sheet.Cell(row, 5).Value = r.Category;
            sheet.Cell(row, ConfidenceColumn).Value = r.Confidence;
            // Assigned as a plain string value: stored as text, never as a formula (AI-written content).
            sheet.Cell(row, SubjectColumn).Value = subject;
            sheet.Cell(row, 8).Value = r.ErrorMessage;

            var (contact, agents) = participants.GetValueOrDefault(r.ConversationId);
            sheet.Cell(row, 9).Value = contact;
            sheet.Cell(row, 10).Value = agents;
            row++;
        }

        FormatSheet(sheet, rows.Count);

        var directory = Path.GetFullPath(options.Value.OutputDirectory);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"classification_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx");
        workbook.SaveAs(path);

        logger.LogInformation("Export concluído: {Rows} conversas em {Path}.", rows.Count, path);
        foreach (var group in rows.GroupBy(r => r.Status ?? NotClassified).OrderByDescending(g => g.Count()))
            logger.LogInformation("  {Status}: {Count}", group.Key, group.Count());
        if (resanitized > 0)
            logger.LogWarning("{Count} assuntos tinham suspeita de dado pessoal e foram mascarados no export.", resanitized);

        return path;
    }

    private static void FormatSheet(IXLWorksheet sheet, int rowCount)
    {
        var header = sheet.Row(1);
        header.Style.Font.Bold = true;
        header.Style.Fill.BackgroundColor = XLColor.FromHtml("#DDEBF7");

        sheet.Column(CreatedAtColumn).Style.NumberFormat.Format = "yyyy-mm-dd hh:mm";
        sheet.Column(ConfidenceColumn).Style.NumberFormat.Format = "0.00";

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
