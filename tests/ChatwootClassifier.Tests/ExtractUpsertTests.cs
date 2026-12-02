using ChatwootClassifier.Chatwoot;
using ChatwootClassifier.Data;
using ChatwootClassifier.Extraction;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace ChatwootClassifier.Tests;

/// <summary>
/// Runs against a throwaway database (chatwoot_classifier_test) on the local Postgres,
/// using the app's connection string from user-secrets. No real data is involved.
/// </summary>
public class ExtractUpsertTests : IAsyncLifetime
{
    private AppDbContext _db = null!;

    public async Task InitializeAsync()
    {
        var config = new ConfigurationBuilder()
            .AddUserSecrets(typeof(AppDbContext).Assembly, optional: true)
            .AddEnvironmentVariables(prefix: "CWC_")
            .Build();

        var csb = new NpgsqlConnectionStringBuilder(config.GetConnectionString("Default")
            ?? throw new InvalidOperationException("ConnectionStrings:Default não configurada."))
        {
            Database = "chatwoot_classifier_test",
        };

        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(csb.ConnectionString).UseSnakeCaseNamingConvention().Options);
        await _db.Database.EnsureDeletedAsync();
        await _db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.Database.EnsureDeletedAsync();
        await _db.DisposeAsync();
    }

    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

    private static ChatwootConversation Conversation(string status = "open") =>
        new(10, 3, status, T0, T0.AddMinutes(5), new ChatwootConversationMeta(new ChatwootSender(99, "Fulano")));

    private static ChatwootMessage Msg(long id, string? content) =>
        new(id, content, 0, false, T0.AddMinutes(id), "Contact", new ChatwootSender(99, "Fulano"));

    [Fact]
    public async Task Upserting_twice_does_not_duplicate_and_updates_fields()
    {
        var service = new ExtractService(null!, _db, NullLogger<ExtractService>.Instance);

        await service.UpsertAsync(Conversation(), [Msg(1, "oi"), Msg(2, "tudo bem?")], default);
        await service.UpsertAsync(Conversation("resolved"), [Msg(1, "oi"), Msg(2, "tudo bem?"), Msg(3, "obrigado")], default);

        Assert.Equal(1, await _db.Conversations.CountAsync());
        Assert.Equal(3, await _db.Messages.CountAsync());
        Assert.Equal("resolved", (await _db.Conversations.SingleAsync()).Status);
    }

    [Fact]
    public async Task Edited_message_clears_masked_text_but_unchanged_keeps_it()
    {
        var service = new ExtractService(null!, _db, NullLogger<ExtractService>.Instance);
        await service.UpsertAsync(Conversation(), [Msg(1, "oi"), Msg(2, "meu tel 11 99999-0000")], default);
        await _db.Messages.ExecuteUpdateAsync(s => s.SetProperty(m => m.MaskedText, "masked"));

        await service.UpsertAsync(Conversation(), [Msg(1, "oi"), Msg(2, "meu tel 11 98888-0000")], default);

        var messages = await _db.Messages.AsNoTracking().OrderBy(m => m.Id).ToListAsync();
        Assert.Equal("masked", messages[0].MaskedText);
        Assert.Null(messages[1].MaskedText);
    }
}
