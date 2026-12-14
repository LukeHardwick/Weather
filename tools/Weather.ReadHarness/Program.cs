using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Memory;
using Weather.Data;
using Weather.ReadHarness;
using Weather.ReadHarness.Backends;

// Read harness: a measuring tool, not the product API. Serves the same read patterns from each storage option so they
// can be load-tested side by side (tools/Weather.ReadHarness.Load). Settings: appsettings.json, user secrets
// (Development), environment variables, command line. Needs ConnectionStrings:Weather, like the ingester.

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddWeatherData(builder.Configuration);

// Exact values include NaN and ±Infinity, which plain JSON numbers cannot carry.
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals);

// Catalogue: loaded once at start-up; shared by every backend.
builder.Services.AddSingleton(sp =>
{
    using var db = sp.GetRequiredService<IDbContextFactory<WeatherDbContext>>().CreateDbContext();
    var coverage = builder.Configuration["Harness:Coverage"] ?? "MissionLand";
    return Catalogue.LoadAsync(db, coverage, CancellationToken.None).GetAwaiter().GetResult();
});

// L1 in-process tile cache for the tiles-cached backend (HybridCache provides built-in single-flight coalescing).
builder.Services.Configure<MemoryCacheOptions>(o =>
    o.SizeLimit = builder.Configuration.GetValue<long?>("Harness:CacheSizeBytes") ?? 256L * 1024 * 1024);
builder.Services.AddHybridCache(o =>
{
    o.MaximumPayloadBytes = 2 * 1024 * 1024;
    o.DefaultEntryOptions = new HybridCacheEntryOptions
    {
        LocalCacheExpiration = TimeSpan.FromHours(1),
    };
});

// One registration per storage option. Add new backends here.
builder.Services.AddSingleton<IReadBackend, PostgresTileBackend>();
builder.Services.AddSingleton<IReadBackend, CachedPostgresTileBackend>();
builder.Services.AddSingleton<BackendRegistry>();

var app = builder.Build();

// Fail at start-up, not on the first request, if the database or coverage is missing.
var catalogue = app.Services.GetRequiredService<Catalogue>();
var backendNames = string.Join(", ", app.Services.GetRequiredService<BackendRegistry>().Names);
StartupLog.Ready(app.Logger, catalogue.Layout.Coverage.Name, catalogue.Layout.Range.Rows, catalogue.Layout.Range.Cols,
    catalogue.Parameters.Count, catalogue.ValidTimes.Length, backendNames);

Endpoints.Map(app);
await app.RunAsync();

internal static partial class StartupLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Coverage {Coverage}: {Rows}x{Cols} cells, {Parameters} parameters, {ValidTimes} valid time(s). Backends: {Backends}")]
    public static partial void Ready(ILogger logger, string coverage, int rows, int cols, int parameters, int validTimes, string backends);
}
