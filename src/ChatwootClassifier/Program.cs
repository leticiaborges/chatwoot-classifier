using System.CommandLine;
using ChatwootClassifier.Chatwoot;
using ChatwootClassifier.Data;
using ChatwootClassifier.Extraction;
using ChatwootClassifier.Masking;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = [],
    ContentRootPath = AppContext.BaseDirectory,
});

// Local overrides (git-ignored), loaded whatever DOTNET_ENVIRONMENT is.
builder.Configuration.AddJsonFile("appsettings.development.json", optional: true);

// Secrets come from user-secrets (dev) or environment variables, never from versioned appsettings.json.
builder.Configuration.AddUserSecrets<Program>(optional: true);
builder.Configuration.AddEnvironmentVariables(prefix: "CWC_");

builder.Services.AddSerilog((_, lc) => lc.ReadFrom.Configuration(builder.Configuration).WriteTo.Console());
builder.Services.AddDbContext<AppDbContext>(options => AppDbContextOptions.Configure(options, builder.Configuration));

builder.Services.Configure<ChatwootOptions>(builder.Configuration.GetSection(ChatwootOptions.Section));
builder.Services
    .AddHttpClient<ChatwootClient>((sp, http) =>
    {
        var options = sp.GetRequiredService<IOptions<ChatwootOptions>>().Value;
        options.Validate();
        http.BaseAddress = new Uri(options.BaseUrl.TrimEnd('/') + "/");
        http.DefaultRequestHeaders.Add("api_access_token", options.ApiToken);
    })
    .AddStandardResilienceHandler(); // retries 429/5xx with backoff
builder.Services.AddScoped<ExtractService>();
builder.Services.Configure<MaskingOptions>(builder.Configuration.GetSection(MaskingOptions.Section));
builder.Services.AddScoped<MaskService>();

using var host = builder.Build();

var root = new RootCommand("Extrai conversas do Chatwoot, mascara dados pessoais e classifica com IA.");

var fromOption = new Option<DateOnly>("--from") { Description = "Data inicial (yyyy-MM-dd)", Required = true };
var toOption = new Option<DateOnly>("--to") { Description = "Data final (yyyy-MM-dd)", Required = true };

var extract = new Command("extract", "Extrai conversas e mensagens do Chatwoot para o Postgres.") { fromOption, toOption };
extract.SetAction((parse, ct) => RunAsync(host, ct, async (sp, token) =>
{
    await sp.GetRequiredService<ExtractService>()
        .RunAsync(parse.GetValue(fromOption), parse.GetValue(toOption), token);
}));

var forceOption = new Option<bool>("--force") { Description = "Remascara todas as mensagens, não só as pendentes." };
var mask = new Command("mask", "Mascara dados pessoais das mensagens extraídas.") { forceOption };
mask.SetAction((parse, ct) => RunAsync(host, ct, async (sp, token) =>
{
    await sp.GetRequiredService<MaskService>().RunAsync(parse.GetValue(forceOption), token);
}));

var classify = new Command("classify", "Classifica as conversas com a OpenAI.");
classify.SetAction((_, _) => NotImplemented("classify"));

var export = new Command("export", "Exporta o resultado para CSV, sem dados pessoais.");
export.SetAction((_, _) => NotImplemented("export"));

root.Subcommands.Add(extract);
root.Subcommands.Add(mask);
root.Subcommands.Add(classify);
root.Subcommands.Add(export);

return await root.Parse(args).InvokeAsync();

// Runs a command in its own DI scope. Errors are logged by message only: no request bodies or message content.
static async Task<int> RunAsync(IHost host, CancellationToken ct, Func<IServiceProvider, CancellationToken, Task> action)
{
    try
    {
        using var scope = host.Services.CreateScope();
        await action(scope.ServiceProvider, ct);
        return 0;
    }
    catch (OperationCanceledException)
    {
        Log.Warning("Execução cancelada.");
        return 2;
    }
    catch (Exception ex)
    {
        Log.Error("Falha: {Error} ({Type})", ex.Message, ex.GetType().Name);
        return 1;
    }
    finally
    {
        await Log.CloseAndFlushAsync();
    }
}

static Task<int> NotImplemented(string name)
{
    Log.Warning("Comando {Command} ainda não implementado.", name);
    return Task.FromResult(1);
}

public partial class Program;
