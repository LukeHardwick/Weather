using System.Data.Common;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Weather.Data;

public static class WeatherDataServiceCollectionExtensions
{
    /// <summary>
    /// Registers one <see cref="NpgsqlDataSource"/> (connection pool, used for binary COPY) and an EF Core
    /// <see cref="IDbContextFactory{TContext}"/> on top of it, both using ConnectionStrings:Weather.
    /// </summary>
    public static IServiceCollection AddWeatherData(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = WeatherConfiguration.WithDefaultCommandTimeout(
            WeatherConfiguration.GetConnectionString(configuration));
        services.AddNpgsqlDataSource(connectionString);
        services.AddPooledDbContextFactory<WeatherDbContext>((sp, options) =>
            WeatherDbContext.Configure(options, sp.GetRequiredService<NpgsqlDataSource>()));
        return services;
    }
}

public static class WeatherConfiguration
{
    /// <summary>Key under ConnectionStrings; set via appsettings, ConnectionStrings__Weather or user secrets.</summary>
    public const string ConnectionStringName = "Weather";

    /// <summary>Default Npgsql command timeout (seconds) when not set in the connection string (review item B8).</summary>
    public const int DefaultCommandTimeoutSeconds = 300;

    public static string GetConnectionString(IConfiguration configuration) =>
        configuration.GetConnectionString(ConnectionStringName) is { Length: > 0 } cs
            ? cs
            : throw new InvalidOperationException(
                $"Connection string '{ConnectionStringName}' is not configured. Set the environment variable " +
                $"ConnectionStrings__{ConnectionStringName}, or run: dotnet user-secrets set ConnectionStrings:{ConnectionStringName} \"<connection string>\" --project src/Weather.Data");

    /// <summary>
    /// Sets <see cref="NpgsqlConnectionStringBuilder.CommandTimeout"/> to <paramref name="seconds"/> unless the
    /// connection string already specifies one (so overrides such as Command Timeout=0 are kept).
    /// </summary>
    public static string WithDefaultCommandTimeout(string connectionString, int seconds = DefaultCommandTimeoutSeconds)
    {
        var raw = new DbConnectionStringBuilder { ConnectionString = connectionString };
        if (raw.ContainsKey("Command Timeout") || raw.ContainsKey("CommandTimeout"))
        {
            return connectionString;
        }

        var builder = new NpgsqlConnectionStringBuilder(connectionString) { CommandTimeout = seconds };
        return builder.ConnectionString;
    }

    /// <summary>
    /// Configuration for tools that run without the generic host (EF Core design time, benchmarks):
    /// user secrets first, then environment variables, which take precedence.
    /// </summary>
    public static IConfiguration ForTools(Assembly? appSettingsAssembly = null)
    {
        var builder = new ConfigurationBuilder();
        if (appSettingsAssembly is not null)
        {
            builder.SetBasePath(Path.GetDirectoryName(appSettingsAssembly.Location)!).AddJsonFile("appsettings.json", optional: true);
        }

        return builder
            .AddUserSecrets(typeof(WeatherConfiguration).Assembly, optional: true)
            .AddEnvironmentVariables()
            .Build();
    }
}
