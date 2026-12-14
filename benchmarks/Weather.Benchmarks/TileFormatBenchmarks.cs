using System.Runtime.InteropServices;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Npgsql;
using NpgsqlTypes;
using Weather.Core;

namespace Weather.Benchmarks;

/// <summary>
/// Which column type should hold a tile's float32 values: real[] or bytea (the same 4 bytes per value, little-endian)?
/// The same real tiles (one parameter, every block of the latest MissionLand run) are copied into an unpartitioned
/// table with lz4, as in tile. Both representations are prepared in setup, so only the COPY or the read is timed.
/// Result (3 Dec 2026): bytea loads 1.5-1.8x faster and reads 3.6-7.8x faster at the same size, so tile uses bytea.
/// </summary>
internal static class TileFormat
{
    public const string Table = "bench_tile_format";

    public static void CreateTable(string format) => BenchData.Execute($"""
        DROP TABLE IF EXISTS {Table};
        CREATE TABLE {Table} (
            valid_time timestamptz NOT NULL, reference_time timestamptz NOT NULL,
            coverage_id smallint NOT NULL, parameter_id smallint NOT NULL,
            tile_y smallint NOT NULL, tile_x smallint NOT NULL,
            level_count smallint NOT NULL,
            data {(format == "bytea" ? "bytea" : "real[]")} NOT NULL,
            PRIMARY KEY (coverage_id, parameter_id, valid_time, tile_y, tile_x));
        ALTER TABLE {Table} ALTER COLUMN data SET COMPRESSION lz4;
        """);

    public static string Code(string kind) => kind == "pressure" ? "temperature_on_pressure_levels" : "temperature_at_screen_level";

    public static float[] AsFloats(byte[] data) => TileData.Values(data).ToArray();

    public static async Task CopyAsync(NpgsqlConnection conn, string format, List<BenchTile> rows, List<float[]> floats)
    {
        await using var importer = await conn.BeginBinaryImportAsync(
            $"COPY {Table} (valid_time, reference_time, coverage_id, parameter_id, tile_y, tile_x, level_count, data) FROM STDIN (FORMAT BINARY)");
        for (var i = 0; i < rows.Count; i++)
        {
            var t = rows[i];
            await importer.StartRowAsync();
            await importer.WriteAsync(t.ValidTime, NpgsqlDbType.TimestampTz);
            await importer.WriteAsync(t.ReferenceTime, NpgsqlDbType.TimestampTz);
            await importer.WriteAsync(t.CoverageId, NpgsqlDbType.Smallint);
            await importer.WriteAsync(t.ParameterId, NpgsqlDbType.Smallint);
            await importer.WriteAsync(t.TileY, NpgsqlDbType.Smallint);
            await importer.WriteAsync(t.TileX, NpgsqlDbType.Smallint);
            await importer.WriteAsync(t.LevelCount, NpgsqlDbType.Smallint);
            if (format == "bytea")
            {
                await importer.WriteAsync(t.Data, NpgsqlDbType.Bytea);
            }
            else
            {
                await importer.WriteAsync(floats[i], NpgsqlDbType.Array | NpgsqlDbType.Real);
            }
        }

        await importer.CompleteAsync();
    }

    public static string StoredSize() => BenchData.Scalar(
        $"SELECT pg_size_pretty(sum(pg_column_size(data))) || ' of tile data, table total ' || pg_size_pretty(pg_total_relation_size('{Table}')) FROM {Table}");
}

/// <summary>Load cost: COPY every tile of one parameter into an empty table. CHECKPOINT before each iteration.</summary>
[SimpleJob(RunStrategy.Monitoring, launchCount: 1, warmupCount: 2, iterationCount: 10)]
[MemoryDiagnoser]
public class TileFormatInsertBenchmarks
{
    private List<BenchTile> _rows = [];
    private List<float[]> _floats = [];

    [Params("pressure", "single")]
    public string Kind { get; set; } = "pressure";

    [Params("realarray", "bytea")]
    public string Format { get; set; } = "realarray";

    [GlobalSetup]
    public void Setup()
    {
        _rows = BenchData.LoadTiles(TileFormat.Code(Kind));
        _floats = [.. _rows.Select(r => TileFormat.AsFloats(r.Data))];
        TileFormat.CreateTable(Format);
    }

    [IterationSetup]
    public void Reset()
    {
        BenchData.Execute($"TRUNCATE {TileFormat.Table}");
        BenchData.Execute("CHECKPOINT");
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        Console.WriteLine($"// {Kind} {Format}: {_rows.Count} tiles, {TileFormat.StoredSize()}");
        BenchData.Execute($"DROP TABLE IF EXISTS {TileFormat.Table}");
    }

    [Benchmark]
    public async Task Copy()
    {
        await using var conn = await BenchServices.DataSource.OpenConnectionAsync();
        await TileFormat.CopyAsync(conn, Format, _rows, _floats);
    }
}

/// <summary>
/// Read cost, once loaded: every tile of one block into float[] in C#, and one value from each of those tiles in SQL
/// (real[]: data[i]; bytea: the 4 bytes at 4 * i, turned into a float in C#).
/// </summary>
[MemoryDiagnoser]
public class TileFormatReadBenchmarks
{
    private const int ValueIndex = 1000;

    [Params("pressure", "single")]
    public string Kind { get; set; } = "pressure";

    [Params("realarray", "bytea")]
    public string Format { get; set; } = "realarray";

    private DateTime _sampleValidTime;

    [GlobalSetup]
    public async Task Setup()
    {
        var rows = BenchData.LoadTiles(TileFormat.Code(Kind));
        _sampleValidTime = rows.Min(r => r.ValidTime);
        TileFormat.CreateTable(Format);
        await using var conn = await BenchServices.DataSource.OpenConnectionAsync();
        await TileFormat.CopyAsync(conn, Format, rows, [.. rows.Select(r => TileFormat.AsFloats(r.Data))]);
        BenchData.Execute($"VACUUM ANALYZE {TileFormat.Table}");
    }

    [GlobalCleanup]
    public void Cleanup() => BenchData.Execute($"DROP TABLE IF EXISTS {TileFormat.Table}");

    [Benchmark]
    public async Task<long> WholeTiles_OneLead()
    {
        await using var cmd = BenchServices.DataSource.CreateCommand($"SELECT data FROM {TileFormat.Table} WHERE valid_time = $1");
        cmd.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = _sampleValidTime, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        await using var reader = await cmd.ExecuteReaderAsync();
        long n = 0;
        while (await reader.ReadAsync())
        {
            var values = Format == "bytea"
                ? MemoryMarshal.Cast<byte, float>(reader.GetFieldValue<byte[]>(0)).ToArray()
                : reader.GetFieldValue<float[]>(0);
            n += values.Length;
        }

        return n;
    }

    [Benchmark]
    public async Task<double> OneValuePerTile_OneLead()
    {
        var sql = Format == "bytea"
            ? $"SELECT substring(data FROM {4 * ValueIndex + 1} FOR 4) FROM {TileFormat.Table} WHERE valid_time = $1"
            : $"SELECT data[{ValueIndex + 1}] FROM {TileFormat.Table} WHERE valid_time = $1";
        await using var cmd = BenchServices.DataSource.CreateCommand(sql);
        cmd.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = _sampleValidTime, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        await using var reader = await cmd.ExecuteReaderAsync();
        double sum = 0;
        while (await reader.ReadAsync())
        {
            sum += Format == "bytea"
                ? BitConverter.ToSingle(reader.GetFieldValue<byte[]>(0))
                : reader.GetFieldValue<float>(0);
        }

        return sum;
    }
}
