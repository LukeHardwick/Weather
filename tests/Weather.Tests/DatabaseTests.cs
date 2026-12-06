using Microsoft.Extensions.Configuration;
using Npgsql;
using Weather.Core;
using Weather.Data;

namespace Weather.Tests;

/// <summary>
/// Runs against the PostgreSQL in ConnectionStrings:Weather (user secrets or environment variable), migrated to
/// the latest version; skipped when it isn't configured. Uses a day in 2099, so loaded data isn't touched.
/// </summary>
public sealed class PartitionTests : IAsyncLifetime
{
    private const string Partition = "tile_20990101";
    private NpgsqlDataSource? _dataSource;

    public async ValueTask InitializeAsync()
    {
        var connectionString = WeatherConfiguration.ForTools().GetConnectionString(WeatherConfiguration.ConnectionStringName);
        Assert.SkipWhen(string.IsNullOrEmpty(connectionString), "ConnectionStrings:Weather is not configured.");
        _dataSource = NpgsqlDataSource.Create(connectionString);
        await DropPartitionAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is not null)
        {
            await DropPartitionAsync();
            await _dataSource.DisposeAsync();
        }
    }

    [Fact]
    public async Task TwoSessionsCreatingTheSameDaysPartition_BothSucceed()
    {
        // B2: session A has created the partition but not committed. Before the fix, B didn't see it, ran its own
        // CREATE TABLE, and failed with 42P07 once A committed.
        var ct = TestContext.Current.CancellationToken;
        await using var a = await _dataSource!.OpenConnectionAsync(ct);
        await using var tx = await a.BeginTransactionAsync(ct);
        await EnsurePartitionAsync(a, new DateTime(2099, 1, 1, 6, 0, 0, DateTimeKind.Utc), ct);

        var b = Task.Run(async () =>
        {
            await using var conn = await _dataSource.OpenConnectionAsync(ct);
            await EnsurePartitionAsync(conn, new DateTime(2099, 1, 1, 12, 0, 0, DateTimeKind.Utc), ct);
        }, ct);
        await Task.Delay(500, ct);
        Assert.False(b.IsCompleted, "The second session should wait for the first.");

        await tx.CommitAsync(ct);
        await b;

        await using var check = _dataSource.CreateCommand($"SELECT to_regclass('{Partition}') IS NOT NULL");
        Assert.True((bool)(await check.ExecuteScalarAsync(ct))!);
    }

    [Fact]
    public async Task TileCopyWriter_BatchOverload_RoundTripsPooledMultiSlabTiles()
    {
        var ct = TestContext.Current.CancellationToken;
        var scheme = new TileScheme(2, 2, 6);
        var range = new CellRange(0, 1, 0, 5); // 2 rows x 6 cols -> 3 tiles (16 bytes each)
        float[] fieldA = [1.25f, float.NaN, float.PositiveInfinity, float.NegativeInfinity, -0f, 42.5f, 7f, 8f, 9f, 10f, 11f, 12f];
        float[] fieldB = [-10f, -20f, -30f, -40f, -50f, -60f, -70f, -80f, -90f, -100f, -110f, -120f];

        // maxSlabBytes = 32 forces 3 tiles of 16 bytes across 2 slabs (2 + 1), exercising non-zero slices and multiple slabs.
        using var slabA = TestSlabs.Make(range, fieldA);
        using var slabB = TestSlabs.Make(range, fieldB);
        using var batchA = TileBuilder.Build(scheme, range, [0], [slabA], maxSlabBytes: 32);
        using var batchB = TileBuilder.Build(scheme, range, [0], [slabB], maxSlabBytes: 32);
        Assert.Equal(2, batchA.SlabCount);

        var refTime = new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await using var conn = await _dataSource!.OpenConnectionAsync(ct);
        await using (var create = new NpgsqlCommand("CREATE TEMP TABLE tile_copy_test (LIKE tile)", conn))
        {
            await create.ExecuteNonQueryAsync(ct);
        }

        var writtenA = await TileCopyWriter.CopyAsync(conn, "tile_copy_test", refTime, runId: 7, parameterId: 10, block: 2, batchA, ct);
        var writtenB = await TileCopyWriter.CopyAsync(conn, "tile_copy_test", refTime, runId: 7, parameterId: 11, block: 2, batchB, ct);
        Assert.Equal(6UL, writtenA + writtenB);

        await using var cmd = new NpgsqlCommand(
            "SELECT reference_time, run_id, block, parameter_id, tile_y, tile_x, lead_minutes, level_count, data FROM tile_copy_test ORDER BY parameter_id, tile_y, tile_x", conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var expected = new[] { ((short)10, batchA), ((short)11, batchB) }
            .SelectMany(p => p.Item2.Tiles.Select(t => (ParamId: p.Item1, Tile: t)))
            .ToList();
        var seen = 0;
        while (await reader.ReadAsync(ct))
        {
            var (paramId, tile) = expected[seen++];
            Assert.Equal(refTime, reader.GetDateTime(0).ToUniversalTime());
            Assert.Equal(7, reader.GetInt32(1));
            Assert.Equal((short)2, reader.GetInt16(2));
            Assert.Equal(paramId, reader.GetInt16(3));
            Assert.Equal(tile.TileY, reader.GetInt16(4));
            Assert.Equal(tile.TileX, reader.GetInt16(5));
            Assert.Equal(tile.LeadMinutes, reader.GetFieldValue<int[]>(6));
            Assert.Equal(tile.LevelCount, reader.GetInt16(7));
            Assert.Equal(tile.Data.ToArray(), reader.GetFieldValue<byte[]>(8));
        }

        Assert.Equal(expected.Count, seen);
    }

    [Fact]
    public async Task TilePrimaryKey_StartsWithRunIdAndEndsWithReferenceTime()
    {
        // D10: inside a daily partition run_id determines reference_time; PK starts with run_id.
        var ct = TestContext.Current.CancellationToken;
        await using var cmd = _dataSource!.CreateCommand("""
            SELECT array_agg(a.attname ORDER BY k.ord)
            FROM pg_index i
            CROSS JOIN LATERAL unnest(i.indkey) WITH ORDINALITY AS k(attnum, ord)
            JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum
            WHERE i.indrelid = 'tile'::regclass AND i.indisprimary
            """);
        var columns = (string[])(await cmd.ExecuteScalarAsync(ct))!;
        Assert.Equal(["run_id", "parameter_id", "block", "tile_y", "tile_x", "reference_time"], columns);
    }

    [Fact]
    public async Task VacuumFreezeAnalyze_OnDailyPartition_Succeeds()
    {
        // D7: verify VACUUM (FREEZE, ANALYZE) runs cleanly on a newly created daily partition and records analyse stats.
        var ct = TestContext.Current.CancellationToken;
        await using var conn = await _dataSource!.OpenConnectionAsync(ct);
        var refTime = new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var partition = Weather.Ingest.Ingester.PartitionNameFor(refTime);
        Assert.Equal(Partition, partition);
        await EnsurePartitionAsync(conn, refTime, ct);

        await using (var vacuum = new NpgsqlCommand($"VACUUM (FREEZE, ANALYZE) {partition}", conn))
        {
            await vacuum.ExecuteNonQueryAsync(ct);
        }

        // Wait briefly for the cumulative stats collector to publish last_analyze.
        object? lastAnalyze = null;
        for (var attempt = 0; attempt < 20 && lastAnalyze is null or DBNull; attempt++)
        {
            await using var check = new NpgsqlCommand("SELECT last_analyze FROM pg_stat_user_tables WHERE relname = $1", conn);
            check.Parameters.AddWithValue(partition);
            lastAnalyze = await check.ExecuteScalarAsync(ct);
            if (lastAnalyze is null or DBNull)
            {
                await Task.Delay(50, ct);
            }
        }

        Assert.NotNull(lastAnalyze);
        Assert.IsNotType<DBNull>(lastAnalyze);
    }

    private static async Task EnsurePartitionAsync(NpgsqlConnection conn, DateTime referenceTime, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT ensure_tile_partition($1)", conn);
        cmd.Parameters.AddWithValue(referenceTime);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task DropPartitionAsync()
    {
        await using var drop = _dataSource!.CreateCommand($"DROP TABLE IF EXISTS {Partition}");
        await drop.ExecuteNonQueryAsync();
    }
}
