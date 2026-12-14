using System.CommandLine;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Weather.Data;
using Weather.Ingest;

// Weather.Ingest ingest <input-dir>
// Weather.Ingest verify <input-dir> [--files 40]
// Ingest settings come from appsettings.json, user secrets (Development), and environment variables (Ingest__*, ConnectionStrings__Weather).

var inputDir = new Argument<DirectoryInfo>("input-dir") { Description = "Folder of Met Office .nc files (searched recursively)." };
inputDir.AcceptExistingOnly();

var sampleFiles = new Option<int>("--files") { Description = "Number of files to check.", DefaultValueFactory = _ => 40 };

var ingest = new Command("ingest", "Load local NetCDF files into PostgreSQL.") { inputDir };
ingest.SetAction(async (result, ct) =>
{
    using var host = BuildHost();
    await host.StartAsync(ct); // validates options
    var dir = result.GetValue(inputDir)!.FullName;
    var summaries = await host.Services.GetRequiredService<Ingester>().RunAsync(dir, ct);
    var report = Path.Combine(dir, $"ingest-summary-{DateTime.UtcNow:yyyyMMdd-HHmmss}.json");
    await File.WriteAllTextAsync(report, JsonSerializer.Serialize(summaries, JsonOptions.Indented), ct);
    await host.StopAsync(ct);
    return summaries.All(s => s.Status == "complete") ? 0 : 2;
});

var verify = new Command("verify", "Compare stored tiles with the original files.") { inputDir, sampleFiles };
verify.SetAction(async (result, ct) =>
{
    using var host = BuildHost();
    await host.StartAsync(ct);
    var ok = await host.Services.GetRequiredService<Verifier>().RunAsync(result.GetValue(inputDir)!.FullName, result.GetValue(sampleFiles), ct);
    await host.StopAsync(ct);
    return ok ? 0 : 3;
});

return await new RootCommand("Met Office NetCDF to PostgreSQL ingest spike.") { ingest, verify }.Parse(args).InvokeAsync();

static IHost BuildHost()
{
    // Content root = the app folder, so appsettings.json is found whichever folder the tool is run from.
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory });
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
