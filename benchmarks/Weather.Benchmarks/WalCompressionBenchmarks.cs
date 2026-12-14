using System.Globalization;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Weather.Ingest;

namespace Weather.Benchmarks;

/// <summary>
/// P15: what does wal_compression (off, pglz, lz4, zstd) change for a day's load? It compresses only full-page images
/// (FPIs): the first change to a page after a checkpoint writes the whole page to WAL. The setting is applied per
/// session through the connection string (Options=-c wal_compression=...), so the server needs no restart; the role
/// must be a superuser. Autovacuum is off for the tile partitions while this runs, so it doesn't add WAL of its own.
/// Each iteration records WAL bytes (LSN difference), FPI count (pg_stat_wal), FPI bytes (pg_walinspect) and the
/// database server's CPU time (cgroup v2 cpu.stat, read with pg_read_file); GlobalCleanup prints the means.
/// Run: dotnet run -c Release --project benchmarks/Weather.Benchmarks -- --filter '*WalCompression*'
/// Empties the tile, model_run and ingested_file tables, like scripts/timed-ingest.sh, and leaves the day loaded.
/// </summary>
internal sealed class WalMeter
{
    private readonly List<string> _lines = [];
    private readonly List<double[]> _measures = [];
    private (string Lsn, long Fpi, long CpuUsec) _start;

    public static readonly string[] Columns = ["WAL MB", "FPIs", "FPI MB", "server CPU s"];

    public static void Prepare(bool autovacuum)
    {
        BenchData.Execute("CREATE EXTENSION IF NOT EXISTS pg_walinspect");
        foreach (var partition in Partitions())
        {
            BenchData.Execute(autovacuum
                ? $"ALTER TABLE {partition} RESET (autovacuum_enabled, toast.autovacuum_enabled)"
                : $"ALTER TABLE {partition} SET (autovacuum_enabled = false, toast.autovacuum_enabled = false)");
        }
    }

    public static List<string> Partitions()
    {
        using var cmd = BenchServices.DataSource.CreateCommand(
            "SELECT inhrelid::regclass::text FROM pg_inherits WHERE inhparent = 'tile'::regclass ORDER BY 1");
        using var reader = cmd.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    public static void ResetTables() => BenchData.Execute("TRUNCATE tile; DELETE FROM ingested_file; DELETE FROM model_run;");

    public void Start() => _start = Snapshot();

    /// <summary>Waits for closed sessions to report their WAL statistics, then records the difference from <see cref="Start"/>.</summary>
    public void Stop(string label)
    {
        Thread.Sleep(1500);
        var end = Snapshot();
        using var cmd = BenchServices.DataSource.CreateCommand("""
            SELECT pg_wal_lsn_diff($2::pg_lsn, $1::pg_lsn)::bigint,
                   (SELECT coalesce(sum(fpi_size), 0)::bigint FROM pg_get_wal_stats($1::pg_lsn, $2::pg_lsn))
            """);
        cmd.Parameters.Add(new NpgsqlParameter { Value = _start.Lsn });
        cmd.Parameters.Add(new NpgsqlParameter { Value = end.Lsn });
        cmd.CommandTimeout = 0;
        using var reader = cmd.ExecuteReader();
        reader.Read();
        double[] m = [reader.GetInt64(0) / 1e6, end.Fpi - _start.Fpi, reader.GetInt64(1) / 1e6, (end.CpuUsec - _start.CpuUsec) / 1e6];
        _measures.Add(m);
        _lines.Add(string.Create(CultureInfo.InvariantCulture,
            $"// {label} iteration {_measures.Count}: WAL {m[0]:F0} MB, {m[1]:F0} FPIs, FPI {m[2]:F1} MB, server CPU {m[3]:F1} s"));
    }

    /// <summary>Every iteration (BenchmarkDotNet's jitting and warmup runs included), then the mean of the last <paramref name="measured"/>.</summary>
    public void Print(string label, int measured)
    {
        foreach (var line in _lines)
        {
            Console.WriteLine(line);
        }

        var last = _measures.TakeLast(measured).ToList();
        var means = Enumerable.Range(0, Columns.Length).Select(i => last.Average(m => m[i])).ToArray();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"// {label} mean of {last.Count}: WAL {means[0]:F0} MB, {means[1]:F0} FPIs, FPI {means[2]:F1} MB, server CPU {means[3]:F1} s"));
    }

    private static (string Lsn, long Fpi, long CpuUsec) Snapshot()
    {
        using var cmd = BenchServices.DataSource.CreateCommand("""
            SELECT pg_current_wal_lsn()::text, wal_fpi,
                   coalesce((regexp_match(pg_read_file('/sys/fs/cgroup/cpu.stat', true), 'usage_usec (\d+)'))[1]::bigint, 0)
            FROM pg_stat_wal
            """);
        using var reader = cmd.ExecuteReader();
        reader.Read();
        return (reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    /// <summary>The configured connection string with wal_compression set for each session; checks that it applies.</summary>
    public static string WithCompression(string setting)
    {
        var connectionString = BenchServices.ConnectionString(b =>
        {
            b.Options = $"-c wal_compression={setting}";
            b.CommandTimeout = 0;
        });
        using var dataSource = NpgsqlDataSource.Create(connectionString);
        using var cmd = dataSource.CreateCommand("SHOW wal_compression");
        var actual = (string?)cmd.ExecuteScalar();
        return actual == setting ? connectionString : throw new InvalidOperationException($"wal_compression is {actual}, expected {setting}");
    }

    public static async Task LoadDayAsync(string connectionString)
    {
        // Keep load and freeze separate in the WAL compression benchmarks, loading the full benchmark day.
        await using var services = BenchServices.Build(
            new()
            {
                [nameof(IngestOptions.FreezeAfterLoad)] = "false",
                [nameof(IngestOptions.MinLeadHours)] = "0",
                [nameof(IngestOptions.MaxLeadHours)] = "24",
            },
            connectionString);
        var summaries = await services.GetRequiredService<Ingester>().RunAsync(BenchServices.RawDir);
        if (summaries.Count == 0 || summaries.Any(s => s.Status != "complete"))
        {
            throw new InvalidOperationException("Ingest failed");
        }
    }
}

/// <summary>
/// The full MissionLand day (every file under Benchmarks:RawDir) loaded from empty tables, CHECKPOINT first, as
/// scripts/timed-ingest.sh does. Includes reading the files.
/// </summary>
[SimpleJob(RunStrategy.Monitoring, launchCount: 1, warmupCount: 1, iterationCount: Iterations)]
public class WalCompressionLoadBenchmarks
{
    private const int Iterations = 5;
    private readonly WalMeter _meter = new();
    private string _connectionString = "";

    [Params("off", "pglz", "lz4", "zstd")]
    public string WalCompression { get; set; } = "off";

    [GlobalSetup]
    public void Setup()
    {
        _connectionString = WalMeter.WithCompression(WalCompression);
        WalMeter.Prepare(autovacuum: false);
    }

    [IterationSetup]
    public void Reset()
    {
        WalMeter.ResetTables();
        BenchData.Execute("CHECKPOINT");
        _meter.Start();
    }

    [IterationCleanup]
    public void Measure() => _meter.Stop($"load wal_compression={WalCompression}");

    [GlobalCleanup]
    public void Cleanup()
    {
        WalMeter.Prepare(autovacuum: true);
        _meter.Print($"load wal_compression={WalCompression}", Iterations);
    }

    [Benchmark]
    public Task LoadDay() => WalMeter.LoadDayAsync(_connectionString);
}

/// <summary>
/// D7's VACUUM (FREEZE, ANALYZE) of the loaded day's partition, after a CHECKPOINT: it changes every page, so every
/// page becomes an FPI. Each iteration first reloads the day (not timed).
/// </summary>
[SimpleJob(RunStrategy.Monitoring, launchCount: 1, warmupCount: 0, iterationCount: Iterations)]
public class WalCompressionFreezeBenchmarks
{
    private const int Iterations = 3;
    private readonly WalMeter _meter = new();
    private string _connectionString = "";
    private NpgsqlDataSource? _dataSource;

    [Params("off", "pglz", "lz4", "zstd")]
    public string WalCompression { get; set; } = "off";

    [GlobalSetup]
    public void Setup()
    {
        _connectionString = WalMeter.WithCompression(WalCompression);
        _dataSource = NpgsqlDataSource.Create(_connectionString);
        WalMeter.Prepare(autovacuum: false);
    }

    [IterationSetup]
    public void Reload()
    {
        WalMeter.ResetTables();
        WalMeter.LoadDayAsync(_connectionString).GetAwaiter().GetResult();
        BenchData.Execute("CHECKPOINT");
        _meter.Start();
    }

    [IterationCleanup]
    public void Measure() => _meter.Stop($"freeze wal_compression={WalCompression}");

    [GlobalCleanup]
    public void Cleanup()
    {
        WalMeter.Prepare(autovacuum: true);
        _dataSource?.Dispose();
        _meter.Print($"freeze wal_compression={WalCompression}", Iterations);
    }

    [Benchmark]
    public async Task FreezeDay()
    {
        await using var cmd = _dataSource!.CreateCommand($"VACUUM (FREEZE, ANALYZE) {string.Join(", ", WalMeter.Partitions())}");
        await cmd.ExecuteNonQueryAsync();
    }
}
