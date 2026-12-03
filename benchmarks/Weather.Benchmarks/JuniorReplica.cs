using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Weather.Core;
using Weather.Data;

namespace Weather.Benchmarks;

/// <summary>
/// Replays the team's first import end to end and records peak memory, which BenchmarkDotNet does not measure.
/// Data: MissionLand, 10 m wind speed and direction, T+0..T+24, into the point layout (bench_point: latitude and
/// longitude lookup tables, primary key latitude+longitude+time, two foreign keys). Like the original, every file
/// is read as a whole-world variable and cropped in memory.
///   ef      - one DbContext, AddRange every row, one SaveChanges.
///   staging - binary COPY into one staging table per parameter, then INSERT ... SELECT (a join) into bench_point.
/// Run it once per process so peak memory belongs to one mode:
///   dotnet run -c Release --project benchmarks/Weather.Benchmarks -- junior-replica ef
/// </summary>
internal static class JuniorReplica
{
    public static async Task<int> RunAsync(string mode)
    {
        var grid = GlobalGrid.MetOfficeGlobal10km;
        var missionLand = TileScheme.Default.AlignToTiles(grid.RangeFor(BoundingBox.MissionLand), grid);
        var pairs = PointData.WindFiles().ToList();
        PointData.EnsureLookupTables();
        BenchData.Execute("TRUNCATE bench_point");

        using var sampler = new PeakMemorySampler();
        var gcBefore = (Gen0: GC.CollectionCount(0), Gen1: GC.CollectionCount(1), Gen2: GC.CollectionCount(2));
        var allocatedBefore = GC.GetTotalAllocatedBytes();
        var wall = Stopwatch.StartNew();
        var rows = mode switch
        {
            "ef" => await EfCoreAsync(pairs, missionLand),
            "staging" => await StagingAsync(pairs, missionLand),
            _ => throw new ArgumentException($"Unknown mode '{mode}': use ef or staging.", nameof(mode)),
        };
        wall.Stop();

        Console.WriteLine($"""
            mode={mode} rows={rows:N0} files={pairs.Count * 2} wall={wall.Elapsed.TotalSeconds:F1}s
            peak working set={sampler.PeakBytes / 1e9:F2} GB  allocated={(GC.GetTotalAllocatedBytes() - allocatedBefore) / 1e9:F2} GB
            gc gen0={GC.CollectionCount(0) - gcBefore.Gen0} gen1={GC.CollectionCount(1) - gcBefore.Gen1} gen2={GC.CollectionCount(2) - gcBefore.Gen2}
            """);
        return 0;
    }

    /// <summary>Reads both whole-world fields of each time step, then keeps only the cells inside the range.</summary>
    private static IEnumerable<BenchPoint> ReadCropped(List<(string Speed, string Direction, DateTime Valid)> pairs, CellRange range)
    {
        var grid = GlobalGrid.MetOfficeGlobal10km;
        var world = new CellRange(0, grid.Ny - 1, 0, grid.Nx - 1);
        foreach (var (speedPath, dirPath, valid) in pairs)
        {
            var speed = NetCdfFieldReader.ReadSlab(speedPath, world).Values[0];
            var dir = NetCdfFieldReader.ReadSlab(dirPath, world).Values[0];
            for (var i = range.I0; i <= range.I1; i++)
            {
                for (var j = range.J0; j <= range.J1; j++)
                {
                    yield return new BenchPoint
                    {
                        LatitudeId = (short)i,
                        LongitudeId = (short)j,
                        ValidTime = valid,
                        WindSpeed = speed[i * grid.Nx + j],
                        WindDirection = dir[i * grid.Nx + j]
                    };
                }
            }
        }
    }

    private static async Task<long> EfCoreAsync(List<(string, string, DateTime)> pairs, CellRange range)
    {
        await using var db = BenchServices.CreateDbContext();
        db.Database.SetCommandTimeout(TimeSpan.FromHours(1));
        db.BenchPoints.AddRange(ReadCropped(pairs, range));
        return await db.SaveChangesAsync();
    }

    private static async Task<long> StagingAsync(List<(string, string, DateTime)> pairs, CellRange range)
    {
        await using var dataSource = BenchServices.CreateLongRunningDataSource();
        await using var conn = await dataSource.OpenConnectionAsync();
        await Exec(conn, """
            DROP TABLE IF EXISTS bench_stage_wind_speed, bench_stage_wind_direction;
            CREATE TABLE bench_stage_wind_speed (latitude_id smallint, longitude_id smallint, valid_time timestamptz, value real);
            CREATE TABLE bench_stage_wind_direction (latitude_id smallint, longitude_id smallint, valid_time timestamptz, value real);
            """);

        // One COPY stream per staging table, fed from the same read.
        await using var conn2 = await dataSource.OpenConnectionAsync();
        await using (var speed = await conn.BeginBinaryImportAsync("COPY bench_stage_wind_speed FROM STDIN (FORMAT BINARY)"))
        await using (var direction = await conn2.BeginBinaryImportAsync("COPY bench_stage_wind_direction FROM STDIN (FORMAT BINARY)"))
        {
            foreach (var p in ReadCropped(pairs, range))
            {
                await WriteStage(speed, p, p.WindSpeed);
                await WriteStage(direction, p, p.WindDirection);
            }

            await speed.CompleteAsync();
            await direction.CompleteAsync();
        }

        await using var insert = new NpgsqlCommand("""
            INSERT INTO bench_point (latitude_id, longitude_id, valid_time, wind_speed, wind_direction)
            SELECT s.latitude_id, s.longitude_id, s.valid_time, s.value, d.value
            FROM bench_stage_wind_speed s
            JOIN bench_stage_wind_direction d USING (latitude_id, longitude_id, valid_time)
            """, conn);
        var rows = await insert.ExecuteNonQueryAsync();
        await Exec(conn, "DROP TABLE bench_stage_wind_speed, bench_stage_wind_direction");
        return rows;
    }

    private static async Task WriteStage(NpgsqlBinaryImporter importer, BenchPoint p, float value)
    {
        await importer.StartRowAsync();
        await importer.WriteAsync(p.LatitudeId, NpgsqlDbType.Smallint);
        await importer.WriteAsync(p.LongitudeId, NpgsqlDbType.Smallint);
        await importer.WriteAsync(p.ValidTime, NpgsqlDbType.TimestampTz);
        await importer.WriteAsync(value, NpgsqlDbType.Real);
    }

    private static async Task Exec(NpgsqlConnection conn, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Samples this process's working set every 50 ms and keeps the highest value.</summary>
    private sealed class PeakMemorySampler : IDisposable
    {
        private readonly Timer _timer;
        private long _peak;

        public PeakMemorySampler() => _timer = new Timer(_ => Sample(), null, 0, 50);

        public long PeakBytes
        {
            get
            {
                Sample();
                return Interlocked.Read(ref _peak);
            }
        }

        public void Dispose() => _timer.Dispose();

        private void Sample()
        {
            var now = Environment.WorkingSet;
            long seen;
            while (now > (seen = Interlocked.Read(ref _peak)) && Interlocked.CompareExchange(ref _peak, now, seen) != seen)
            {
            }
        }
    }
}
