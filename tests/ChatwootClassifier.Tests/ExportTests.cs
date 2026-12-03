using ChatwootClassifier.Data;
using ChatwootClassifier.Export;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace ChatwootClassifier.Tests;

/// <summary>ExportService against a throwaway database.</summary>
public class ExportServiceTests : IAsyncLifetime
{
    private AppDbContext _db = null!;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cwc-export-" + Guid.NewGuid().ToString("N"));

    public async Task InitializeAsync()
    {
        var config = new ConfigurationBuilder()
            .AddUserSecrets(typeof(AppDbContext).Assembly, optional: true)
            .AddEnvironmentVariables(prefix: "CWC_")
            .Build();
        var csb = new NpgsqlConnectionStringBuilder(config.GetConnectionString("Default")) { Database = "chatwoot_classifier_test_export" };

        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(csb.ConnectionString).UseSnakeCaseNamingConvention().Options);
        await _db.Database.EnsureDeletedAsync();
        await _db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.Database.EnsureDeletedAsync();
        await _db.DisposeAsync();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private async Task Add(long id, DateTimeOffset createdUtc, string status, string? category, string? subject)
    {
        _db.Conversations.Add(new Conversation
        {
            Id = id, InboxId = 7, Status = "resolved", ContactName = "Fulano de Tal", CreatedAt = createdUtc, LastActivityAt = createdUtc,
            Messages = [new Message { Id = id * 10, OriginalText = "texto original secreto", MaskedText = "texto mascarado", CreatedAt = createdUtc }],
            Classification = new Classification
            {
                Status = status, Category = category, Confidence = category is null ? null : 0.85m,
                Subject = subject, Justification = "justificativa interna", ClassifiedAt = createdUtc,
            },
        });
        await _db.SaveChangesAsync();
    }

    private ExportService Service() => new(_db, Options.Create(new ExportOptions { OutputDirectory = _dir }), NullLogger<ExportService>.Instance);

    [Fact]
    public async Task Exports_only_ok_rows_and_non_personal_columns_with_typed_cells()
    {
        var day = new DateTimeOffset(2026, 11, 10, 15, 0, 0, TimeSpan.Zero);
        await Add(1, day, ClassificationStatus.Ok, "Solicitação", "Pedido de segunda via; urgente");
        await Add(2, day.AddHours(1), ClassificationStatus.Ok, "Bug", "Contato 11 99999-8888 com erro"); // should never happen, still masked
        await Add(3, day, ClassificationStatus.Skipped, null, null);
        await Add(4, day, ClassificationStatus.PiiCheckFailed, null, null);

        var path = await Service().RunAsync(null, null, default);

        Assert.EndsWith(".xlsx", path);
        using var workbook = new XLWorkbook(path);
        var sheet = workbook.Worksheet(ExportService.SheetName);

        Assert.Equal(ExportService.Header, Enumerable.Range(1, 8).Select(c => sheet.Cell(1, c).GetString()));
        Assert.Equal(3, sheet.LastRowUsed()!.RowNumber());

        Assert.Equal(1, sheet.Cell(2, 1).GetValue<long>());
        Assert.Equal(day.ToLocalTime().DateTime, sheet.Cell(2, 2).GetDateTime());
        Assert.Equal(7, sheet.Cell(2, 3).GetValue<int>());
        Assert.Equal("Solicitação", sheet.Cell(2, 4).GetString());
        Assert.Equal(0.85, sheet.Cell(2, 5).GetDouble());
        Assert.Equal("Pedido de segunda via; urgente", sheet.Cell(2, 6).GetString());
        Assert.Equal("Contato [TELEFONE] com erro", sheet.Cell(3, 6).GetString());

        var all = string.Join("\n", sheet.CellsUsed().Select(c => c.GetString()));
        foreach (var leaked in new[] { "Fulano", "texto original", "texto mascarado", "justificativa", "99999" })
            Assert.DoesNotContain(leaked, all);
    }

    [Fact]
    public async Task Exports_first_contact_and_all_agents_in_order_of_first_message()
    {
        var t0 = new DateTimeOffset(2026, 11, 10, 15, 0, 0, TimeSpan.Zero);
        Message Msg(long id, string? type, string? name, int minute) =>
            new() { Id = id, SenderType = type, SenderName = name, OriginalText = "x", MaskedText = "x", CreatedAt = t0.AddMinutes(minute) };

        _db.Conversations.Add(new Conversation
        {
            Id = 1, InboxId = 7, Status = "open", CreatedAt = t0, LastActivityAt = t0,
            Messages =
            [
                Msg(1, "user", "Bruna", 0),        // agent wrote first
                Msg(2, "contact", "Cliente A", 1),
                Msg(3, "User", "Diego", 2),        // case-insensitive type
                Msg(4, "user", "Bruna", 3),        // repeated agent
                Msg(5, "contact", "Cliente B", 4), // only the first contact counts
                Msg(6, null, null, 5),             // activity message
            ],
            Classification = new Classification { Status = ClassificationStatus.Ok, Category = "Dúvida", Confidence = 0.9m, Subject = "s", ClassifiedAt = t0 },
        });
        await AddSecondWithoutParticipants(t0);
        await _db.SaveChangesAsync();

        var path = await Service().RunAsync(null, null, default);

        using var workbook = new XLWorkbook(path);
        var sheet = workbook.Worksheet(ExportService.SheetName);
        Assert.Equal("Cliente A", sheet.Cell(2, 7).GetString());
        Assert.Equal("Bruna, Diego", sheet.Cell(2, 8).GetString());
        Assert.True(sheet.Cell(3, 7).IsEmpty());
        Assert.True(sheet.Cell(3, 8).IsEmpty());
    }

    private Task AddSecondWithoutParticipants(DateTimeOffset t0)
    {
        _db.Conversations.Add(new Conversation
        {
            Id = 2, InboxId = 7, Status = "open", CreatedAt = t0.AddHours(1), LastActivityAt = t0,
            Classification = new Classification { Status = ClassificationStatus.Ok, Category = "Bug", Confidence = 0.5m, Subject = "s", ClassifiedAt = t0 },
        });
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Subject_that_looks_like_a_formula_is_stored_as_text()
    {
        var day = new DateTimeOffset(2026, 11, 10, 15, 0, 0, TimeSpan.Zero);
        await Add(1, day, ClassificationStatus.Ok, "Dúvida", "=HYPERLINK(\"http://x\")");

        var path = await Service().RunAsync(null, null, default);

        using var workbook = new XLWorkbook(path);
        var cell = workbook.Worksheet(ExportService.SheetName).Cell(2, 6);
        Assert.False(cell.HasFormula);
        Assert.Equal(XLDataType.Text, cell.DataType);
    }

    [Fact]
    public async Task Filters_by_period_inclusive()
    {
        var local = TimeZoneInfo.Local;
        DateTimeOffset LocalNoon(int day)
        {
            var dt = new DateTime(2026, 11, day, 12, 0, 0, DateTimeKind.Unspecified);
            return new DateTimeOffset(dt, local.GetUtcOffset(dt)).ToUniversalTime();
        }

        await Add(1, LocalNoon(9), ClassificationStatus.Ok, "Dúvida", "a");
        await Add(2, LocalNoon(10), ClassificationStatus.Ok, "Dúvida", "b");
        await Add(3, LocalNoon(11), ClassificationStatus.Ok, "Dúvida", "c");

        var path = await Service().RunAsync(new DateOnly(2026, 11, 10), new DateOnly(2026, 11, 11), default);

        using var workbook = new XLWorkbook(path);
        var sheet = workbook.Worksheet(ExportService.SheetName);
        var ids = Enumerable.Range(2, sheet.LastRowUsed()!.RowNumber() - 1).Select(r => sheet.Cell(r, 1).GetValue<long>());
        Assert.Equal([2L, 3L], ids);
    }
}
