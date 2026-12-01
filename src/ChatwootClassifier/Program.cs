using System.CommandLine;
using ChatwootClassifier.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = [],
    ContentRootPath = AppContext.BaseDirectory,
});

// Secrets come from user-secrets (dev) or environment variables, never from versioned appsettings.json.
builder.Configuration.AddUserSecrets<Program>(optional: true);
builder.Configuration.AddEnvironmentVariables(prefix: "CWC_");

builder.Services.AddSerilog((_, lc) => lc.ReadFrom.Configuration(builder.Configuration).WriteTo.Console());
builder.Services.AddDbContext<AppDbContext>(options => AppDbContextOptions.Configure(options, builder.Configuration));

using var host = builder.Build();

var root = new RootCommand("Extrai conversas do Chatwoot, mascara dados pessoais e classifica com IA.");

var fromOption = new Option<DateOnly>("--from") { Description = "Data inicial (yyyy-MM-dd)", Required = true };
var toOption = new Option<DateOnly>("--to") { Description = "Data final (yyyy-MM-dd)", Required = true };

var extract = new Command("extract", "Extrai conversas e mensagens do Chatwoot para o Postgres.") { fromOption, toOption };
extract.SetAction((_, _) => NotImplemented("extract"));

var mask = new Command("mask", "Mascara dados pessoais das mensagens extraídas.");
mask.SetAction((_, _) => NotImplemented("mask"));

var classify = new Command("classify", "Classifica as conversas com a OpenAI.");
classify.SetAction((_, _) => NotImplemented("classify"));

var export = new Command("export", "Exporta o resultado para CSV, sem dados pessoais.");
export.SetAction((_, _) => NotImplemented("export"));

root.Subcommands.Add(extract);
root.Subcommands.Add(mask);
root.Subcommands.Add(classify);
root.Subcommands.Add(export);

return await root.Parse(args).InvokeAsync();

static Task<int> NotImplemented(string name)
{
    Log.Warning("Comando {Command} ainda não implementado.", name);
    return Task.FromResult(1);
}

public partial class Program;
