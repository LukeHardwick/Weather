using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Weather.Core;
using Weather.Data;
using Microsoft.Extensions.DependencyInjection;
using Weather.Ingest;

namespace Weather.Benchmarks;

/// <summary>
/// The layout from the team's first attempt: latitude/longitude lookup tables and one row per grid point per
/// time with primary key (latitude_id, longitude_id, valid_time), holding 10 m wind speed and direction for
/// the WHOLE WORLD, untransformed. Rows are inserted in the order the files are read (one time step at a time).
/// </summary>
[SimpleJob(RunStrategy.Monitoring, launchCount: 1, warmupCount: 1, iterationCount: 3)]
[MemoryDiagnoser]
public class PointLayoutInsertBenchmarks
{
    private List<BenchPoint> _rows = [];

    [Params(100_000, 1_000_000)]
    public int Rows { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        PointData.EnsureLookupTables();
        _rows = PointData.Read(PointData.WindFiles().Take(1)).Take(Rows).ToList();
    }

    [IterationSetup]
    public void Truncate() => BenchData.Execute("TRUNCATE bench_point");

    [Benchmark(Baseline = true)]
    public async Task EfCore_AddRange_SaveChanges()
    {
        await using var db = BenchServices.CreateDbContext();
        db.BenchPoints.AddRange(_rows.Select(p => new BenchPoint
        {
            LatitudeId = p.LatitudeId,
            LongitudeId = p.LongitudeId,
            ValidTime = p.ValidTime,
            WindSpeed = p.WindSpeed,
            WindDirection = p.WindDirection
        }));
        await db.SaveChangesAsync();
    }

    [Benchmark]
    public async Task Npgsql_BinaryCopy()
    {
        await using var conn = await BenchServices.DataSource.OpenConnectionAsync();
        await TileCopyWriter.CopyPointsAsync(conn, _rows);
    }
}

/// <summary>
/// Same files, full size (~330 MB: 10 m wind speed + direction, T+0..T+24, whole world), loaded end to end:
/// (a) into the point layout with binary COPY, and (b) through the tile ingester. Includes reading the files.
/// One iteration each: these take minutes. EF Core is not run at this size; extrapolate from PointLayoutInsertBenchmarks.
/// </summary>
[SimpleJob(RunStrategy.Monitoring, launchCount: 1, warmupCount: 0, iterationCount: 1)]
public class FullDayWorldWindBenchmarks
{
    [GlobalSetup]
    public void Setup() => PointData.EnsureLookupTables();

    [IterationSetup(Target = nameof(PointLayout_BinaryCopy))]
    public void TruncatePoints() => BenchData.Execute("TRUNCATE bench_point");

    [IterationSetup(Target = nameof(TileIngester_World))]
    public void ResetWorldRun() => BenchData.Execute("""
        DELETE FROM tile WHERE run_id IN (SELECT r.id FROM model_run r JOIN coverage c ON c.id = r.coverage_id WHERE c.name = 'World');
        DELETE FROM ingested_file WHERE run_id IN (SELECT r.id FROM model_run r JOIN coverage c ON c.id = r.coverage_id WHERE c.name = 'World');
        DELETE FROM model_run WHERE coverage_id = (SELECT id FROM coverage WHERE name = 'World');
        """);

    [Benchmark(Baseline = true)]
    public async Task PointLayout_BinaryCopy()
    {
        await using var dataSource = BenchServices.CreateLongRunningDataSource();
        await using var conn = await dataSource.OpenConnectionAsync();
        await TileCopyWriter.CopyPointsAsync(conn, PointData.Read(PointData.WindFiles()));
    }

    [Benchmark]
    public async Task TileIngester_World()
    {
        await using var services = BenchServices.Build(new()
        {
            [nameof(IngestOptions.Coverage)] = "World",
            [nameof(IngestOptions.MaxLeadHours)] = "24",
            [$"{nameof(IngestOptions.Parameters)}:0"] = "eastward_wind_at_10m",
            [$"{nameof(IngestOptions.Parameters)}:1"] = "northward_wind_at_10m",
        });
        var summaries = await services.GetRequiredService<Ingester>().RunAsync(PointData.RawDir);
        if (summaries.Any(s => s.Status != "complete"))
        {
            throw new InvalidOperationException("Ingest failed");
        }
    }
}

internal static class PointData
{
    public static string RawDir => BenchServices.DataDir("RawDir", "raw");

    /// <summary>Speed/direction file pairs for 10 m wind, T+0..T+24, ordered by lead time.</summary>
    public static IEnumerable<(string Speed, string Direction, DateTime Valid)> WindFiles()
    {
        var files = Directory.EnumerateFiles(RawDir, "*.nc", SearchOption.AllDirectories)
            .Select(MetOfficeFileName.TryParse).OfType<MetOfficeFileName>()
            .Where(f => f.LeadHours <= 24 && f.LeadMinutes % 60 == 0)
            .ToList();
        var speed = files.Where(f => f.ParameterCode == "wind_speed_at_10m").ToDictionary(f => f.LeadMinutes);
        var dir = files.Where(f => f.ParameterCode == "wind_direction_at_10m").ToDictionary(f => f.LeadMinutes);
        return speed.Keys.Where(dir.ContainsKey).Order().Select(l => (speed[l].Path, dir[l].Path, speed[l].ValidTime));
    }

    /// <summary>Streams one row per grid point per time step, whole world, without holding it all in memory.</summary>
    public static IEnumerable<BenchPoint> Read(IEnumerable<(string Speed, string Direction, DateTime Valid)> pairs)
    {
        var world = new CellRange(0, 1919, 0, 2559);
        foreach (var (speedPath, dirPath, valid) in pairs)
        {
            using var speedSlab = NetCdfFieldReader.ReadSlab(speedPath, world);
            using var dirSlab = NetCdfFieldReader.ReadSlab(dirPath, world);
            var speed = speedSlab.Level(0);
            var dir = dirSlab.Level(0);
            for (var i = 0; i < 1920; i++)
            {
                for (var j = 0; j < 2560; j++)
                {
                    yield return new BenchPoint
                    {
                        LatitudeId = (short)i,
                        LongitudeId = (short)j,
                        ValidTime = valid,
                        WindSpeed = speed.Span[i * 2560 + j],
                        WindDirection = dir.Span[i * 2560 + j]
                    };
                }
            }
        }
    }

    public static void EnsureLookupTables()
    {
        var grid = GlobalGrid.MetOfficeGlobal10km;
        BenchData.Execute($"""
            INSERT INTO bench_latitude (id, value) SELECT i, {grid.Lat0} + i * {grid.DLat} FROM generate_series(0, {grid.Ny - 1}) i ON CONFLICT DO NOTHING;
            INSERT INTO bench_longitude (id, value) SELECT j, {grid.Lon0} + j * {grid.DLon} FROM generate_series(0, {grid.Nx - 1}) j ON CONFLICT DO NOTHING;
            """);
    }
}
