using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using ChatwootClassifier.Ai;
using ChatwootClassifier.Data;
using ChatwootClassifier.Masking;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace ChatwootClassifier.Tests;

public class TranscriptBuilderTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

    private static Message Msg(long id, MessageType type, string? masked, bool isPrivate = false) =>
        new() { Id = id, MessageType = type, MaskedText = masked, OriginalText = masked, IsPrivate = isPrivate, CreatedAt = T0.AddMinutes(id) };

    [Fact]
    public void Builds_chronological_lines_without_private_notes_or_activity()
    {
        var messages = new[]
        {
            Msg(3, MessageType.Outgoing, "Pode enviar o print?"),
            Msg(1, MessageType.Incoming, "O boleto não abre\nno app"),
            Msg(2, MessageType.Outgoing, "nota interna", isPrivate: true),
            Msg(4, MessageType.Activity, "Conversa atribuída"),
            Msg(5, MessageType.Incoming, null),
        };

        var transcript = TranscriptBuilder.Build(messages, maxCustomerMessages: 30, maxChars: 10_000);

        Assert.Equal("CLIENTE: O boleto não abre no app\nAGENTE: Pode enviar o print?", transcript!.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Returns_null_when_customer_wrote_nothing()
    {
        Assert.Null(TranscriptBuilder.Build([Msg(1, MessageType.Outgoing, "Olá!")], 30, 10_000));
    }

    [Fact]
    public void Truncates_by_customer_message_count_and_by_size()
    {
        var messages = Enumerable.Range(1, 10).Select(i => Msg(i, MessageType.Incoming, $"msg {i}")).ToArray();

        Assert.Equal(3, TranscriptBuilder.Build(messages, maxCustomerMessages: 3, maxChars: 10_000)!.Split('\n').Length);
        Assert.True(TranscriptBuilder.Build(messages, 30, maxChars: 30)!.Length <= 30);
        Assert.Equal(20, TranscriptBuilder.Build([Msg(1, MessageType.Incoming, new string('x', 100))], 30, 20)!.Length);
    }
}

public class OpenAiClassifierTests
{
    private static (OpenAiClassifier Classifier, List<string> Bodies) Create(
        HttpStatusCode status, string response, Action<OpenAiOptions>? configure = null)
    {
        var bodies = new List<string>();
        var handler = new FakeHandler(req =>
        {
            bodies.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            Assert.Equal("Bearer", req.Headers.Authorization?.Scheme);
            return new HttpResponseMessage(status) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
        });
        var options = new OpenAiOptions { ApiKey = "sk-test", Model = "gpt-test", ReasoningEffort = "low" };
        configure?.Invoke(options);
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://openai.test/v1/") };
        return (new OpenAiClassifier(http, Options.Create(options)), bodies);
    }

    private static string Completion(string content, string finish = "stop") =>
        new JsonObject
        {
            ["choices"] = new JsonArray(new JsonObject
            {
                ["finish_reason"] = finish,
                ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = content, ["refusal"] = null },
            }),
        }.ToJsonString();

    [Fact]
    public async Task Sends_strict_schema_with_store_false_and_parses_result()
    {
        var (classifier, bodies) = Create(HttpStatusCode.OK, Completion(
            """{"category":"Bug","confidence":1.3,"subject":"Erro ao emitir boleto","justification":"Relata falha."}"""));

        var result = await classifier.ClassifyAsync("CLIENTE: o boleto dá erro", default);

        Assert.Equal(new AiClassification("Bug", 1m, "Erro ao emitir boleto", "Relata falha."), result);
        var body = JsonNode.Parse(bodies.Single())!;
        Assert.False(body["store"]!.GetValue<bool>());
        Assert.Equal("gpt-test", body["model"]!.GetValue<string>());
        Assert.Equal("low", body["reasoning_effort"]!.GetValue<string>());
        Assert.Null(body["temperature"]);
        Assert.True(body["response_format"]!["json_schema"]!["strict"]!.GetValue<bool>());
        Assert.Equal(Categories.All, body["response_format"]!["json_schema"]!["schema"]!["properties"]!["category"]!["enum"]!
            .AsArray().Select(n => n!.GetValue<string>()));
        Assert.Contains("CLIENTE: o boleto dá erro", body["messages"]![1]!["content"]!.GetValue<string>());

        // The system prompt comes from Prompts/system-prompt.txt, copied next to the executable.
        var systemPrompt = body["messages"]![0]!["content"]!.GetValue<string>();
        Assert.Equal(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Prompts", "system-prompt.txt")).Trim(), systemPrompt);
        Assert.All(Categories.All, c => Assert.Contains(c, systemPrompt));
    }

    [Fact]
    public async Task Missing_prompt_file_is_fatal_without_calling_the_api()
    {
        var (classifier, bodies) = Create(HttpStatusCode.OK, "{}", o => o.SystemPromptFile = "Prompts/nao-existe.txt");

        var ex = await Assert.ThrowsAsync<FatalAiException>(() => classifier.ClassifyAsync("x", default));

        Assert.Contains("nao-existe.txt", ex.Message);
        Assert.Empty(bodies);
    }

    [Fact]
    public async Task Prompt_file_can_be_an_absolute_path()
    {
        var file = Path.Combine(Path.GetTempPath(), $"prompt-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(file, "  Prompt de teste  \n");
        try
        {
            var (classifier, bodies) = Create(HttpStatusCode.OK,
                Completion("""{"category":"Dúvida","confidence":0.5,"subject":"s","justification":"j"}"""),
                o => o.SystemPromptFile = file);

            await classifier.ClassifyAsync("x", default);

            Assert.Equal("Prompt de teste", JsonNode.Parse(bodies.Single())!["messages"]![0]!["content"]!.GetValue<string>());
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task Sends_temperature_only_when_configured()
    {
        var (classifier, bodies) = Create(HttpStatusCode.OK,
            Completion("""{"category":"Elogio","confidence":0.9,"subject":"s","justification":"j"}"""),
            o => { o.Temperature = 0.2; o.ReasoningEffort = null; });

        await classifier.ClassifyAsync("CLIENTE: obrigado", default);

        var body = JsonNode.Parse(bodies.Single())!;
        Assert.Equal(0.2, body["temperature"]!.GetValue<double>());
        Assert.Null(body["reasoning_effort"]);
    }

    [Fact]
    public async Task Bad_key_is_fatal_and_error_has_no_body()
    {
        var (classifier, _) = Create(HttpStatusCode.Unauthorized,
            """{"error":{"message":"Incorrect API key provided: sk-secret","type":"invalid_request_error","code":"invalid_api_key"}}""");

        var ex = await Assert.ThrowsAsync<FatalAiException>(() => classifier.ClassifyAsync("x", default));

        Assert.Contains("401", ex.Message);
        Assert.Contains("invalid_api_key", ex.Message);
        Assert.DoesNotContain("sk-secret", ex.Message);
    }

    [Fact]
    public async Task Missing_key_is_fatal_without_calling_the_api()
    {
        var (classifier, bodies) = Create(HttpStatusCode.OK, "{}", o => o.ApiKey = "");

        await Assert.ThrowsAsync<FatalAiException>(() => classifier.ClassifyAsync("x", default));
        Assert.Empty(bodies);
    }

    [Fact]
    public async Task Server_error_is_not_fatal()
    {
        var (classifier, _) = Create(HttpStatusCode.InternalServerError, """{"error":{"type":"server_error"}}""");

        await Assert.ThrowsAsync<HttpRequestException>(() => classifier.ClassifyAsync("x", default));
    }

    [Fact]
    public async Task Truncated_response_is_an_error()
    {
        var (classifier, _) = Create(HttpStatusCode.OK, Completion("{\"category\":", finish: "length"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => classifier.ClassifyAsync("x", default));
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }
}

/// <summary>ClassifyService against a throwaway database, with a fake AI that records what it receives.</summary>
public class ClassifyServiceTests : IAsyncLifetime
{
    private AppDbContext _db = null!;
    private readonly FakeClassifier _ai = new();
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

    public async Task InitializeAsync()
    {
        var config = new ConfigurationBuilder()
            .AddUserSecrets(typeof(AppDbContext).Assembly, optional: true)
            .AddEnvironmentVariables(prefix: "CWC_")
            .Build();
        var csb = new NpgsqlConnectionStringBuilder(config.GetConnectionString("Default")) { Database = "chatwoot_classifier_test_classify" };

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

    private ClassifyService Service() => new(_db, _ai,
        Options.Create(new ClassificationOptions()),
        Options.Create(new MaskingOptions { CompanyNames = ["Acme"] }),
        NullLogger<ClassifyService>.Instance);

    private async Task AddConversation(long id, params (MessageType Type, string? Original, string? Masked)[] messages)
    {
        var c = new Conversation { Id = id, InboxId = 1, Status = "open", ContactName = "Carlos", CreatedAt = T0, LastActivityAt = T0 };
        var i = 0;
        foreach (var (type, original, masked) in messages)
            c.Messages.Add(new Message { Id = id * 100 + ++i, MessageType = type, OriginalText = original, MaskedText = masked, CreatedAt = T0.AddMinutes(i) });
        _db.Conversations.Add(c);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task Sends_only_masked_text_and_masks_ai_output_again()
    {
        await AddConversation(1,
            (MessageType.Incoming, "Sou o Carlos, tel 11 99999-8888, o app trava", "Sou o [CLIENTE], tel [TELEFONE], o app trava"));
        _ai.Next = new AiClassification("Bug", 0.87m, "Carlos relata travamento no app da Acme", "ok");

        var result = await Service().RunAsync(limit: null, dryRun: false, default);

        Assert.Equal(1, result.Classified);
        var sent = Assert.Single(_ai.Received);
        Assert.DoesNotContain("Carlos", sent);
        Assert.DoesNotContain("9999", sent);

        var saved = await _db.Classifications.SingleAsync();
        Assert.Equal(ClassificationStatus.Ok, saved.Status);
        Assert.Equal("Bug", saved.Category);
        Assert.Equal(0.87m, saved.Confidence);
        Assert.Equal("[CLIENTE] relata travamento no app da [NOME_EMPRESA]", saved.Subject);
    }

    [Fact]
    public async Task Blocks_pii_skips_no_customer_and_waits_for_mask_without_calling_ai()
    {
        await AddConversation(1, (MessageType.Incoming, "x", "meu email é a@b.com")); // masking missed it
        await AddConversation(2, (MessageType.Outgoing, "Olá", "Olá"));               // no customer message
        await AddConversation(3, (MessageType.Incoming, "oi", null));                 // not masked yet

        var result = await Service().RunAsync(null, false, default);

        Assert.Empty(_ai.Received);
        Assert.Equal((1, 1, 1), (result.PiiBlocked, result.Skipped, result.PendingMask));
        var statuses = await _db.Classifications.OrderBy(c => c.ConversationId).Select(c => c.Status).ToListAsync();
        Assert.Equal([ClassificationStatus.PiiCheckFailed, ClassificationStatus.Skipped], statuses);
        var error = (await _db.Classifications.FirstAsync()).ErrorMessage!;
        Assert.StartsWith("Suspeita de: ", error);
        Assert.Contains("[EMAIL]", error);
        Assert.DoesNotContain("a@b.com", error); // kinds only, never the value
    }

    [Fact]
    public async Task Dry_run_writes_nothing_and_limit_caps_ai_calls()
    {
        for (var id = 1; id <= 3; id++) await AddConversation(id, (MessageType.Incoming, "o app trava", "o app trava"));

        var dry = await Service().RunAsync(null, dryRun: true, default);
        Assert.Equal(3, dry.AiCalls);
        Assert.Empty(_ai.Received);
        Assert.Equal(0, await _db.Classifications.CountAsync());

        var limited = await Service().RunAsync(limit: 2, dryRun: false, default);
        Assert.Equal(2, limited.Classified);
        Assert.Equal(2, await _db.Classifications.CountAsync());
    }

    [Fact]
    public async Task Reclassifies_only_new_activity_and_errors()
    {
        await AddConversation(1, (MessageType.Incoming, "o app trava", "o app trava"));
        await AddConversation(2, (MessageType.Incoming, "o app trava", "o app trava"));
        await Service().RunAsync(null, false, default);
        _ai.Received.Clear();

        // nothing changed: nothing to do
        Assert.Equal(0, (await Service().RunAsync(null, false, default)).AiCalls);

        // new activity on 1, error on 2
        await _db.Conversations.Where(c => c.Id == 1).ExecuteUpdateAsync(s => s.SetProperty(c => c.LastActivityAt, DateTimeOffset.UtcNow.AddHours(1)));
        await _db.Classifications.Where(c => c.ConversationId == 2).ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, ClassificationStatus.Error));

        Assert.Equal(2, (await Service().RunAsync(null, false, default)).AiCalls);

        // force: everything again, even unchanged ok conversations
        Assert.Equal(2, (await Service().RunAsync(null, false, default, force: true)).AiCalls);
    }

    [Fact]
    public async Task Transient_ai_error_is_saved_and_fatal_error_stops_the_run()
    {
        await AddConversation(1, (MessageType.Incoming, "a", "a"));
        await AddConversation(2, (MessageType.Incoming, "b", "b"));

        _ai.Throw = new HttpRequestException("OpenAI respondeu 500.");
        var result = await Service().RunAsync(null, false, default);
        Assert.Equal(2, result.Errors);
        Assert.All(await _db.Classifications.ToListAsync(), c => Assert.Equal(ClassificationStatus.Error, c.Status));

        _ai.Throw = new FatalAiException("OpenAI respondeu 401 (invalid_api_key).");
        await Assert.ThrowsAsync<FatalAiException>(() => Service().RunAsync(null, false, default));
    }

    private sealed class FakeClassifier : IConversationClassifier
    {
        public List<string> Received { get; } = [];
        public AiClassification Next { get; set; } = new("Dúvida", 0.5m, "Assunto", "Justificativa");
        public Exception? Throw { get; set; }

        public Task<AiClassification> ClassifyAsync(string transcript, CancellationToken ct)
        {
            if (Throw is not null) throw Throw;
            Received.Add(transcript);
            return Task.FromResult(Next);
        }
    }
}
