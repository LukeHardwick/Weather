using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Weather.Data;
using Weather.Ingest;

// Weather.Ingest ingest <input-dir> [--coverage MissionLand] [--concurrency N] [--db-writers N] [--max-lead H] [--params a b c] [--freeze true|false]
// Weather.Ingest verify <input-dir> [--coverage MissionLand] [--files 40] [--max-lead H] [--params a b c]
// Settings come from appsettings.json, then user secrets (Development), environment variables and the options above.

var inputDir = new Argument<DirectoryInfo>("input-dir") { Description = "Folder of Met Office .nc files (searched recursively)." };
inputDir.AcceptExistingOnly();

var coverage = new Option<string?>("--coverage") { Description = "Coverage name from the coverage table, e.g. MissionLand or World." };
var concurrency = new Option<int?>("--concurrency") { Description = "Files decoded at the same time (default: one per processor)." };
var dbWriters = new Option<int?>("--db-writers") { Description = "Concurrent PostgreSQL writers (default: min(4, concurrency))." };
var maxLead = new Option<int?>("--max-lead") { Description = "Ignore files with a longer lead time, in hours." };
var parameters = new Option<string[]>("--params") { Description = "Parameter codes to load (default: all).", AllowMultipleArgumentsPerToken = true };
var freeze = new Option<bool?>("--freeze") { Description = "Run VACUUM (FREEZE, ANALYZE) on the day's tile partition right after load (default: true)." };
var sampleFiles = new Option<int>("--files") { Description = "Number of files to check.", DefaultValueFactory = _ => 40 };

var ingest = new Command("ingest", "Load local NetCDF files into PostgreSQL.") { inputDir, coverage, concurrency, dbWriters, maxLead, parameters, freeze };
ingest.SetAction(async (result, ct) =>
{
    using var host = BuildHost(BuildOverrides(result, coverage, concurrency, dbWriters, maxLead, parameters, freeze));
    await host.StartAsync(ct); // validates options
    var dir = result.GetValue(inputDir)!.FullName;
    var summaries = await host.Services.GetRequiredService<Ingester>().RunAsync(dir, ct);
    var report = Path.Combine(dir, $"ingest-summary-{DateTime.UtcNow:yyyyMMdd-HHmmss}.json");
    await File.WriteAllTextAsync(report, JsonSerializer.Serialize(summaries, JsonOptions.Indented), ct);
    await host.StopAsync(ct);
    return summaries.All(s => s.Status == "complete") ? 0 : 2;
});

var verify = new Command("verify", "Compare stored tiles with the original files.") { inputDir, coverage, sampleFiles, maxLead, parameters };
verify.SetAction(async (result, ct) =>
{
    using var host = BuildHost(BuildOverrides(result, coverage, null, null, maxLead, parameters, null));
    await host.StartAsync(ct);
    var ok = await host.Services.GetRequiredService<Verifier>().RunAsync(result.GetValue(inputDir)!.FullName, result.GetValue(sampleFiles), ct);
    await host.StopAsync(ct);
    return ok ? 0 : 3;
});

return await new RootCommand("Met Office NetCDF to PostgreSQL ingest spike.") { ingest, verify }.Parse(args).InvokeAsync();

static Dictionary<string, string?> BuildOverrides(
    ParseResult result,
    Option<string?> coverage,
    Option<int?>? concurrency,
    Option<int?>? dbWriters,
    Option<int?> maxLead,
    Option<string[]> parameters,
    Option<bool?>? freeze)
{
    var overrides = new Dictionary<string, string?>
    {
        [$"{IngestOptions.Section}:{nameof(IngestOptions.Coverage)}"] = result.GetValue(coverage),
        [$"{IngestOptions.Section}:{nameof(IngestOptions.Concurrency)}"] = concurrency is null ? null : result.GetValue(concurrency)?.ToString(CultureInfo.InvariantCulture),
        [$"{IngestOptions.Section}:{nameof(IngestOptions.DbWriters)}"] = dbWriters is null ? null : result.GetValue(dbWriters)?.ToString(CultureInfo.InvariantCulture),
        [$"{IngestOptions.Section}:{nameof(IngestOptions.MaxLeadHours)}"] = result.GetValue(maxLead)?.ToString(CultureInfo.InvariantCulture),
        [$"{IngestOptions.Section}:{nameof(IngestOptions.FreezeAfterLoad)}"] = freeze is null ? null : result.GetValue(freeze)?.ToString(),
    };
    var codes = result.GetValue(parameters) ?? [];
    for (var i = 0; i < codes.Length; i++)
    {
        overrides[$"{IngestOptions.Section}:{nameof(IngestOptions.Parameters)}:{i}"] = codes[i];
    }

    return overrides;
}

static IHost BuildHost(Dictionary<string, string?> overrides)
{
    // No args: System.CommandLine owns the command line; its values arrive as in-memory overrides.
    // Content root = the app folder, so appsettings.json is found whichever folder the tool is run from.
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory });
    builder.Configuration.AddInMemoryCollection(overrides.Where(kv => kv.Value is not null));
    builder.Logging.AddSimpleConsole(o =>
    {
        o.SingleLine = true;
        o.TimestampFormat = "HH:mm:ss ";
    });
    builder.Services.AddWeatherData(builder.Configuration);
    builder.Services.AddOptions<IngestOptions>()
        .BindConfiguration(IngestOptions.Section)
        .ValidateDataAnnotations()
        .ValidateOnStart();
    builder.Services.AddTransient<Ingester>();
    builder.Services.AddTransient<Verifier>();
    return builder.Build();
}

internal static class JsonOptions
{
    public static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
}
