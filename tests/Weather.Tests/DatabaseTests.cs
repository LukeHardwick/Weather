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
        var scheme = new TileScheme(2, 2);
        var range = new CellRange(0, 1, 0, 5); // 2 rows x 6 cols -> 3 tiles (16 bytes each)
        float[] fieldA = [1.25f, float.NaN, float.PositiveInfinity, float.NegativeInfinity, -0f, 42.5f, 7f, 8f, 9f, 10f, 11f, 12f];
        float[] fieldB = [-10f, -20f, -30f, -40f, -50f, -60f, -70f, -80f, -90f, -100f, -110f, -120f];

        using var slabA = TestSlabs.Make(range, fieldA);
        using var slabB = TestSlabs.Make(range, fieldB);
        using var batchA = TileBuilder.Build(scheme, range, slabA);
        using var batchB = TileBuilder.Build(scheme, range, slabB);

        var refTime = new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var validTime = new DateTime(2099, 1, 1, 2, 0, 0, DateTimeKind.Utc);
        await using var conn = await _dataSource!.OpenConnectionAsync(ct);
        await using (var create = new NpgsqlCommand("CREATE TEMP TABLE tile_copy_test (LIKE tile)", conn))
        {
            await create.ExecuteNonQueryAsync(ct);
        }

        var writtenA = await TileCopyWriter.CopyAsync(conn, "tile_copy_test", validTime, refTime, coverageId: 1, parameterId: 10, batchA, ct);
        var writtenB = await TileCopyWriter.CopyAsync(conn, "tile_copy_test", validTime, refTime, coverageId: 1, parameterId: 11, batchB, ct);
        Assert.Equal(6UL, writtenA + writtenB);

        await using var cmd = new NpgsqlCommand(
            "SELECT valid_time, reference_time, coverage_id, parameter_id, tile_y, tile_x, level_count, data FROM tile_copy_test ORDER BY parameter_id, tile_y, tile_x", conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var expected = new[] { ((short)10, batchA), ((short)11, batchB) }
            .SelectMany(p => p.Item2.Tiles.Select(t => (ParamId: p.Item1, Tile: t)))
            .ToList();
        var seen = 0;
        while (await reader.ReadAsync(ct))
        {
            var (paramId, tile) = expected[seen++];
            Assert.Equal(validTime, reader.GetDateTime(0).ToUniversalTime());
            Assert.Equal(refTime, reader.GetDateTime(1).ToUniversalTime());
            Assert.Equal((short)1, reader.GetInt16(2));
            Assert.Equal(paramId, reader.GetInt16(3));
            Assert.Equal(tile.TileY, reader.GetInt16(4));
            Assert.Equal(tile.TileX, reader.GetInt16(5));
            Assert.Equal(tile.LevelCount, reader.GetInt16(6));
            Assert.Equal(tile.Data.ToArray(), reader.GetFieldValue<byte[]>(7));
        }

        Assert.Equal(expected.Count, seen);
    }

    [Fact]
    public async Task TilePrimaryKey_StartsWithCoverageParameterValidTime()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var cmd = _dataSource!.CreateCommand("""
            SELECT array_agg(a.attname ORDER BY k.ord)
            FROM pg_index i
            CROSS JOIN LATERAL unnest(i.indkey) WITH ORDINALITY AS k(attnum, ord)
            JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum
            WHERE i.indrelid = 'tile'::regclass AND i.indisprimary
            """);
        var columns = (string[])(await cmd.ExecuteScalarAsync(ct))!;
        Assert.Equal(["coverage_id", "parameter_id", "valid_time", "tile_y", "tile_x"], columns);
    }

    [Fact]
    public async Task TileStore_GetTileReferenceTime_DetectsNewerAndOlderRuns()
    {
        var ct = TestContext.Current.CancellationToken;
        var validTime = new DateTime(2099, 1, 1, 6, 0, 0, DateTimeKind.Utc);
        var olderRef = new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var newerRef = new DateTime(2099, 1, 1, 6, 0, 0, DateTimeKind.Utc);

        await using var conn = await _dataSource!.OpenConnectionAsync(ct);
        await EnsurePartitionAsync(conn, validTime, ct);

        var scheme = new TileScheme(2, 2);
        var range = new CellRange(0, 1, 0, 1);
        using var slab1 = TestSlabs.Make(range, [1f, 2f, 3f, 4f]);
        using var batch1 = TileBuilder.Build(scheme, range, slab1);
        using var slab2 = TestSlabs.Make(range, [10f, 20f, 30f, 40f]);
        using var batch2 = TileBuilder.Build(scheme, range, slab2);

        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            Assert.Null(await TileStore.GetTileReferenceTimeAsync(conn, tx, coverageId: 1, parameterId: 999, validTime, ct));
            await TileCopyWriter.CopyAsync(conn, "tile", validTime, olderRef, coverageId: 1, parameterId: 999, batch1, ct);
            await tx.CommitAsync(ct);
        }

        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            var existing = await TileStore.GetTileReferenceTimeAsync(conn, tx, coverageId: 1, parameterId: 999, validTime, ct);
            Assert.Equal(olderRef, existing);
            await TileStore.DeleteTilesAsync(conn, tx, coverageId: 1, parameterId: 999, validTime, ct);
            await TileCopyWriter.CopyAsync(conn, "tile", validTime, newerRef, coverageId: 1, parameterId: 999, batch2, ct);
            await tx.CommitAsync(ct);
        }

        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            var existing = await TileStore.GetTileReferenceTimeAsync(conn, tx, coverageId: 1, parameterId: 999, validTime, ct);
            Assert.Equal(newerRef, existing);
            Assert.True(existing > olderRef);
        }
    }

    [Fact]
    public async Task StaticTileTable_HasExpectedPrimaryKeyAndLz4Compression()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var pkCmd = _dataSource!.CreateCommand("""
            SELECT array_agg(a.attname ORDER BY k.ord)
            FROM pg_index i
            CROSS JOIN LATERAL unnest(i.indkey) WITH ORDINALITY AS k(attnum, ord)
            JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum
            WHERE i.indrelid = 'static_tile'::regclass AND i.indisprimary
            """);
        var columns = (string[])(await pkCmd.ExecuteScalarAsync(ct))!;
        Assert.Equal(["coverage_id", "parameter_id", "tile_y", "tile_x"], columns);

        await using var compCmd = _dataSource.CreateCommand("""
            SELECT attcompression::text
            FROM pg_attribute
            WHERE attrelid = 'static_tile'::regclass AND attname = 'data'
            """);
        Assert.Equal("l", (string?)await compCmd.ExecuteScalarAsync(ct));
    }

    [Fact]
    public async Task VacuumFreezeAnalyze_OnDailyPartition_Succeeds()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var conn = await _dataSource!.OpenConnectionAsync(ct);
        var validTime = new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var partition = Weather.Ingest.Ingester.PartitionNameFor(validTime);
        Assert.Equal(Partition, partition);
        await EnsurePartitionAsync(conn, validTime, ct);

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

    private static async Task EnsurePartitionAsync(NpgsqlConnection conn, DateTime validTime, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT ensure_tile_partition($1)", conn);
        cmd.Parameters.AddWithValue(validTime);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task DropPartitionAsync()
    {
        await using var drop = _dataSource!.CreateCommand($"DROP TABLE IF EXISTS {Partition}");
        await drop.ExecuteNonQueryAsync();
    }
}
