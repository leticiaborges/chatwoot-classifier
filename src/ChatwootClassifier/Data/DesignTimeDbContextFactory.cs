using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Configuration;

namespace ChatwootClassifier.Data;

/// <summary>Used only by dotnet-ef (migrations). Reads the connection string from user-secrets or CWC_ env vars.</summary>
public class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        var config = new ConfigurationBuilder()
            .AddUserSecrets<DesignTimeDbContextFactory>(optional: true)
            .AddEnvironmentVariables(prefix: "CWC_")
            .Build();

        var options = new DbContextOptionsBuilder<AppDbContext>();
        AppDbContextOptions.Configure(options, config);
        return new AppDbContext(options.Options);
    }
}

public static class AppDbContextOptions
{
    public static void Configure(DbContextOptionsBuilder options, IConfiguration config)
    {
        var connectionString = config.GetConnectionString("Default")
            ?? throw new InvalidOperationException(
                "ConnectionStrings:Default não configurada. Use dotnet user-secrets ou a variável CWC_ConnectionStrings__Default.");

        options.UseNpgsql(connectionString).UseSnakeCaseNamingConvention();
    }
}
