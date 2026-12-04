using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Weather.Data;
using Weather.Ingest;

namespace Weather.Benchmarks;

/// <summary>
/// The same registrations as Weather.Ingest (ConnectionStrings:Weather from user secrets or environment
/// variables), without the generic host: BenchmarkDotNet owns the process and its command line.
/// </summary>
internal static class BenchServices
{
    private static readonly Lazy<IConfiguration> Configuration = new(() => WeatherConfiguration.ForTools());
    private static readonly Lazy<ServiceProvider> Shared = new(() => Build([]));

    public static WeatherDbContext CreateDbContext() =>
        Shared.Value.GetRequiredService<IDbContextFactory<WeatherDbContext>>().CreateDbContext();

    public static NpgsqlDataSource DataSource => Shared.Value.GetRequiredService<NpgsqlDataSource>();

    public static string RawDir => DataDir("RawDir", "raw");

    /// <summary>
    /// A data folder: Benchmarks:{key} from configuration (e.g. the Benchmarks__RawDir environment variable),
    /// else data/{folder} in the nearest parent of the build output.
    /// </summary>
    public static string DataDir(string key, string folder)
    {
        if (Configuration.Value[$"Benchmarks:{key}"] is { Length: > 0 } configured)
        {
            return configured;
        }

        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var candidate = Path.Combine(d.FullName, "data", folder);
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException($"Set Benchmarks:{key} (or Benchmarks__{key}) to the folder of .nc files.");
    }

    /// <summary>A separate pool with no command timeout, for single statements that run for minutes.</summary>
    /// <remarks>Built from configuration: <see cref="NpgsqlDataSource.ConnectionString"/> has the password removed.</remarks>
    public static NpgsqlDataSource CreateLongRunningDataSource() =>
        NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(WeatherConfiguration.GetConnectionString(Configuration.Value)) { CommandTimeout = 0 });

    /// <summary>The configured connection string, changed by <paramref name="change"/>.</summary>
    public static string ConnectionString(Action<NpgsqlConnectionStringBuilder> change)
    {
        var builder = new NpgsqlConnectionStringBuilder(WeatherConfiguration.GetConnectionString(Configuration.Value));
        change(builder);
        return builder.ConnectionString;
    }

    /// <summary>
    /// A provider with its own <see cref="Ingester"/> and the given "Ingest" settings, connecting with
    /// <paramref name="connectionString"/> if given.
    /// </summary>
    public static ServiceProvider Build(Dictionary<string, string?> ingestOverrides, string? connectionString = null)
    {
        var overrides = ingestOverrides.Select(kv => KeyValuePair.Create($"{IngestOptions.Section}:{kv.Key}", kv.Value)).ToList();
        if (connectionString is not null)
        {
            overrides.Add(KeyValuePair.Create($"ConnectionStrings:{WeatherConfiguration.ConnectionStringName}", (string?)connectionString));
        }

        var configuration = new ConfigurationBuilder()
            .AddConfiguration(Configuration.Value)
            .AddInMemoryCollection(overrides)
            .Build();

        var services = new ServiceCollection();
        services.AddLogging(); // no providers: the ingester's progress lines would distort timings
        services.AddWeatherData(configuration);
        services.AddOptions<IngestOptions>().Bind(configuration.GetSection(IngestOptions.Section));
        services.AddTransient<Ingester>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
    }
}

/// <summary>Samples this process's working set and managed heap on a timer and keeps the highest values.</summary>
internal sealed class PeakMemorySampler : IDisposable
{
    private readonly Timer _timer;
    private long _peakWorkingSet;
    private long _peakManaged;

    public PeakMemorySampler(int intervalMs = 20) => _timer = new Timer(_ => Sample(), null, 0, intervalMs);

    public long PeakWorkingSetBytes
    {
        get
        {
            Sample();
            return Interlocked.Read(ref _peakWorkingSet);
        }
    }

    public long PeakManagedBytes
    {
        get
        {
            Sample();
            return Interlocked.Read(ref _peakManaged);
        }
    }

    public void Dispose() => _timer.Dispose();

    private void Sample()
    {
        UpdateMax(ref _peakWorkingSet, Environment.WorkingSet);
        UpdateMax(ref _peakManaged, GC.GetTotalMemory(forceFullCollection: false));
    }

    private static void UpdateMax(ref long target, long value)
    {
        long seen;
        while (value > (seen = Interlocked.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }
}
