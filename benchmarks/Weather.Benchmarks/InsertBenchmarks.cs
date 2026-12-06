using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Microsoft.EntityFrameworkCore;
using Weather.Core;
using Weather.Data;

namespace Weather.Benchmarks;

/// <summary>
/// The question from the team: is EF Core fast enough, or do we need binary COPY?
/// Each benchmark inserts the same real data into an empty table, once with EF Core
/// (AddRange + SaveChanges, as most code would write it) and once with Npgsql binary COPY.
/// One insert per iteration, because each iteration must start from an empty table.
/// </summary>
[SimpleJob(RunStrategy.Monitoring, launchCount: 1, warmupCount: 1, iterationCount: 5)]
[MemoryDiagnoser]
public class InsertTilesBenchmarks
{
    private List<BenchTile> _rows = [];

    /// <summary>pressure = 37-level tiles (~227 KB of float32 each), single = single-level tiles (~6 KB each).</summary>
    [Params("pressure", "single")]
    public string Kind { get; set; } = "pressure";

    [GlobalSetup]
    public void Setup()
    {
        var code = Kind == "pressure" ? "temperature_on_pressure_levels" : "temperature_at_screen_level";
        _rows = BenchData.LoadTiles(code);
    }

    [IterationSetup]
    public void Truncate() => BenchData.Execute("TRUNCATE bench_tile");

    [Benchmark(Baseline = true)]
    public async Task EfCore_AddRange_SaveChanges()
    {
        await using var db = BenchServices.CreateDbContext();
        db.BenchTiles.AddRange(_rows.Select(BenchData.Clone));
        await db.SaveChangesAsync();
    }

    [Benchmark]
    public async Task Npgsql_BinaryCopy()
    {
        await using var conn = await BenchServices.DataSource.OpenConnectionAsync();
        await TileCopyWriter.CopyAsync(conn, "bench_tile", _rows);
    }
}

/// <summary>
/// The naive layout (one row per value) that the EF Core vs COPY debate was originally about.
/// Rows are real screen-level temperatures for MissionLand, decoded from the stored tiles.
/// </summary>
[SimpleJob(RunStrategy.Monitoring, launchCount: 1, warmupCount: 1, iterationCount: 3)]
[MemoryDiagnoser]
public class InsertValuesBenchmarks
{
    private List<BenchValue> _rows = [];

    [Params(100_000, 1_000_000)]
    public int Rows { get; set; }

    [GlobalSetup]
    public void Setup() => _rows = BenchData.LoadValues("temperature_at_screen_level", Rows);

    [IterationSetup]
    public void Truncate() => BenchData.Execute("TRUNCATE bench_value RESTART IDENTITY");

    [Benchmark(Baseline = true)]
    public async Task EfCore_AddRange_SaveChanges()
    {
        await using var db = BenchServices.CreateDbContext();
        db.BenchValues.AddRange(_rows.Select(v => new BenchValue
        {
            RunId = v.RunId,
            ParameterId = v.ParameterId,
            LeadHour = v.LeadHour,
            LatitudeIndex = v.LatitudeIndex,
            LongitudeIndex = v.LongitudeIndex,
            Value = v.Value
        }));
        await db.SaveChangesAsync();
    }

    [Benchmark]
    public async Task Npgsql_BinaryCopy()
    {
        await using var conn = await BenchServices.DataSource.OpenConnectionAsync();
        await TileCopyWriter.CopyValuesAsync(conn, _rows);
    }
}

internal static class BenchData
{
    public static void Execute(string sql)
    {
        using var cmd = BenchServices.DataSource.CreateCommand(sql);
        cmd.ExecuteNonQuery();
    }

    public static string Scalar(string sql)
    {
        using var cmd = BenchServices.DataSource.CreateCommand(sql);
        return Convert.ToString(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "";
    }

    public static BenchTile Clone(BenchTile t) => new()
    {
        ReferenceTime = t.ReferenceTime,
        RunId = t.RunId,
        ParameterId = t.ParameterId,
        Block = t.Block,
        TileY = t.TileY,
        TileX = t.TileX,
        LeadMinutes = t.LeadMinutes,
        LevelCount = t.LevelCount,
        Data = t.Data
    };

    /// <summary>All stored tiles of one parameter in the latest complete MissionLand run.</summary>
    public static List<BenchTile> LoadTiles(string parameterCode)
    {
        using var db = BenchServices.CreateDbContext();
        var run = db.ModelRuns
            .Where(r => r.Status == "complete" && db.Coverages.Any(c => c.Id == r.CoverageId && c.Name == "MissionLand"))
            .OrderByDescending(r => r.ReferenceTime)
            .First();
        var p = db.Parameters.Single(x => x.Code == parameterCode);
        var tiles = db.Tiles.AsNoTracking()
            .Where(t => t.ReferenceTime == run.ReferenceTime && t.RunId == run.Id && t.ParameterId == p.Id)
            .Select(t => new BenchTile
            {
                ReferenceTime = t.ReferenceTime,
                RunId = t.RunId,
                ParameterId = t.ParameterId,
                Block = t.Block,
                TileY = t.TileY,
                TileX = t.TileX,
                LeadMinutes = t.LeadMinutes,
                LevelCount = t.LevelCount,
                Data = t.Data
            })
            .ToList();
        return tiles.Count > 0 ? tiles : throw new InvalidOperationException($"No tiles for {parameterCode}; run Weather.Ingest first.");
    }

    /// <summary>Decodes stored tiles into one row per value (cell x lead), up to <paramref name="count"/> rows.</summary>
    public static List<BenchValue> LoadValues(string parameterCode, int count)
    {
        var scheme = TileScheme.Default;
        var rows = new List<BenchValue>(count);
        foreach (var t in LoadTiles(parameterCode).OrderBy(t => t.Block).ThenBy(t => t.TileY).ThenBy(t => t.TileX))
        {
            var values = TileData.Values(t.Data);
            for (var l = 0; l < t.LeadMinutes.Length; l++)
            {
                for (var y = 0; y < scheme.TileHeight; y++)
                {
                    for (var x = 0; x < scheme.TileWidth; x++)
                    {
                        rows.Add(new BenchValue
                        {
                            RunId = t.RunId,
                            ParameterId = t.ParameterId,
                            LeadHour = (short)(t.LeadMinutes[l] / 60),
                            LatitudeIndex = (short)(t.TileY * scheme.TileHeight + y),
                            LongitudeIndex = (short)(t.TileX * scheme.TileWidth + x),
                            Value = values[(l * scheme.TileHeight + y) * scheme.TileWidth + x]
                        });
                        if (rows.Count == count)
                        {
                            return rows;
                        }
                    }
                }
            }
        }
        throw new InvalidOperationException($"Only {rows.Count} values available for {parameterCode}, need {count}.");
    }
}
