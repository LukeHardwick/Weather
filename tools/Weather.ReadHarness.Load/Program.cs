using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

// Closed-loop load test for Weather.ReadHarness: for each backend x pattern x concurrency level, N workers send requests
// back to back for a fixed time (after a warm-up) at random positions inside the coverage. Reports requests per second
// and latency percentiles. Settings: appsettings.json "Load" section, overridable on the command line, e.g.
//   dotnet run -c Release --project tools/Weather.ReadHarness.Load -- --Load:Backends:0=tiles --Load:Concurrency:0=8 --Load:Format=bin

var config = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: false)
    .AddCommandLine(args)
    .Build();
var o = config.GetSection("Load").Get<LoadOptions>() ?? new LoadOptions();

using var http = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = 1024, PooledConnectionLifetime = TimeSpan.FromMinutes(10) })
{
    BaseAddress = new Uri(o.BaseUrl),
    Timeout = TimeSpan.FromSeconds(60),
};

var coverage = await http.GetFromJsonAsync<CoverageInfo>("/coverage", JsonDefaults.Web)
    ?? throw new InvalidOperationException("The harness returned no coverage.");
var times = await http.GetFromJsonAsync<DateTime[]>("/times", JsonDefaults.Web) ?? [];
if (times.Length == 0)
{
    throw new InvalidOperationException("The harness has no loaded valid times.");
}

var validTime = o.ValidTime?.ToUniversalTime() ?? times[Math.Min(6, times.Length - 1)].ToUniversalTime();
Console.WriteLine($"Harness at {o.BaseUrl}: coverage {coverage.Name}, {coverage.Rows}x{coverage.Cols} cells, {times.Length} valid times (sample {validTime:O}). Format={o.Format}.");
Console.WriteLine();
Console.WriteLine($"{"backend",-12} {"pattern",-9} {"conc",5} {"req/s",9} {"p50 ms",8} {"p95 ms",8} {"p99 ms",8} {"max ms",8} {"errors",7} {"MB/s",7}");

var results = new List<LoadResult>();
foreach (var backend in o.Backends)
{
    foreach (var pattern in o.Patterns)
    {
        foreach (var concurrency in o.Concurrency)
        {
            var r = await RunAsync(http, o, coverage, validTime, backend, pattern, concurrency);
            results.Add(r);
            Console.WriteLine(
                $"{r.Backend,-12} {r.Pattern,-9} {r.Concurrency,5} {r.RequestsPerSecond,9:F1} {r.P50Ms,8:F2} {r.P95Ms,8:F2} {r.P99Ms,8:F2} {r.MaxMs,8:F2} {r.Errors,7} {r.MegabytesPerSecond,7:F1}");
        }
    }
}

var outFile = o.OutputFile ?? $"readharness-load-{DateTime.UtcNow:yyyyMMdd-HHmmss}.json";
await File.WriteAllTextAsync(outFile, JsonSerializer.Serialize(new { Options = o, ValidTime = validTime, Results = results }, JsonDefaults.Indented));
Console.WriteLine();
Console.WriteLine($"Results written to {Path.GetFullPath(outFile)}");
return results.Any(r => r.Errors > 0) ? 2 : 0;

static async Task<LoadResult> RunAsync(HttpClient http, LoadOptions o, CoverageInfo cov, DateTime validTime, string backend, string pattern, int concurrency)
{
    var stop = new CancellationTokenSource();
    var measuring = false;
    var workers = new Task<WorkerStats>[concurrency];
    for (var w = 0; w < concurrency; w++)
    {
        var rng = new Random(o.Seed + w);
        workers[w] = Task.Run(async () =>
        {
            var stats = new WorkerStats();
            while (!stop.IsCancellationRequested)
            {
                var url = BuildUrl(o, cov, validTime, backend, pattern, rng);
                var start = Stopwatch.GetTimestamp();
                try
                {
                    using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseContentRead, stop.Token);
                    var bytes = (await resp.Content.ReadAsByteArrayAsync(stop.Token)).LongLength;
                    var elapsed = Stopwatch.GetElapsedTime(start);
                    if (Volatile.Read(ref measuring))
                    {
                        if (resp.IsSuccessStatusCode)
                        {
                            stats.LatenciesMs.Add(elapsed.TotalMilliseconds);
                            stats.Bytes += bytes;
                        }
                        else
                        {
                            stats.Errors++;
                        }
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    break;
                }
                catch (HttpRequestException)
                {
                    if (Volatile.Read(ref measuring))
                    {
                        stats.Errors++;
                    }
                }
            }

            return stats;
        });
    }

    await Task.Delay(TimeSpan.FromSeconds(o.WarmupSeconds));
    Volatile.Write(ref measuring, true);
    var measured = Stopwatch.StartNew();
    await Task.Delay(TimeSpan.FromSeconds(o.DurationSeconds));
    Volatile.Write(ref measuring, false);
    measured.Stop();
    await stop.CancelAsync();
    var all = await Task.WhenAll(workers);

    var latencies = all.SelectMany(s => s.LatenciesMs).Order().ToArray();
    var seconds = measured.Elapsed.TotalSeconds;
    return new LoadResult(
        backend, pattern, concurrency, latencies.Length, all.Sum(s => s.Errors),
        latencies.Length / seconds,
        Percentile(latencies, 0.50), Percentile(latencies, 0.95), Percentile(latencies, 0.99),
        latencies.Length > 0 ? latencies[^1] : double.NaN,
        all.Sum(s => s.Bytes) / seconds / 1e6);
}

static string BuildUrl(LoadOptions o, CoverageInfo cov, DateTime validTime, string backend, string pattern, Random rng)
{
    var inv = CultureInfo.InvariantCulture;
    var lat = (cov.MinLat + rng.NextDouble() * (cov.MaxLat - cov.MinLat)).ToString("F4", inv);
    var lon = (cov.MinLon + rng.NextDouble() * (cov.MaxLon - cov.MinLon)).ToString("F4", inv);
    var level = o.PressureLevel.ToString(inv);
    var vt = Uri.EscapeDataString(validTime.ToString("O", inv));
    var prefix = $"/{backend}";
    return pattern switch
    {
        "position" => $"{prefix}/position?parameter={o.PressureParameter}&level={level}&lat={lat}&lon={lon}&format={o.Format}",
        "position-single" => $"{prefix}/position?parameter={o.SingleLevelParameter}&lat={lat}&lon={lon}&format={o.Format}",
        "profile" => $"{prefix}/profile?parameter={o.PressureParameter}&validTime={vt}&lat={lat}&lon={lon}&format={o.Format}",
        "area" => $"{prefix}/area?parameter={o.PressureParameter}&level={level}&validTime={vt}&format={o.Format}",
        "area-single" => $"{prefix}/area?parameter={o.SingleLevelParameter}&validTime={vt}&format={o.Format}",
        _ => throw new ArgumentException($"Unknown pattern '{pattern}'. Use position, position-single, profile, area or area-single."),
    };
}

static double Percentile(double[] sorted, double p) =>
    sorted.Length == 0 ? double.NaN : sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(p * sorted.Length) - 1)];

internal sealed class LoadOptions
{
    public string BaseUrl { get; set; } = "http://localhost:5080";
    // Arrays default to empty: the configuration binder appends to pre-filled arrays instead of replacing them.
    public string[] Backends { get; set; } = [];
    public string[] Patterns { get; set; } = [];
    public int[] Concurrency { get; set; } = [];
    public int WarmupSeconds { get; set; } = 5;
    public int DurationSeconds { get; set; } = 20;
    public string Format { get; set; } = "json";
    public string SingleLevelParameter { get; set; } = "temperature_at_screen_level";
    public string PressureParameter { get; set; } = "temperature_on_pressure_levels";
    public float PressureLevel { get; set; } = 85000;
    public DateTime? ValidTime { get; set; }
    public int Seed { get; set; } = 42;
    public string? OutputFile { get; set; }
}

internal sealed record CoverageInfo(string Name, double MinLat, double MaxLat, double MinLon, double MaxLon, int Rows, int Cols);

internal sealed record LoadResult(
    string Backend, string Pattern, int Concurrency, int Requests, int Errors, double RequestsPerSecond,
    double P50Ms, double P95Ms, double P99Ms, double MaxMs, double MegabytesPerSecond);

internal sealed class WorkerStats
{
    public List<double> LatenciesMs { get; } = [];
    public int Errors { get; set; }
    public long Bytes { get; set; }
}

internal static class JsonDefaults
{
    public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    public static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals, // NaN when a run had no successful requests
    };
}
