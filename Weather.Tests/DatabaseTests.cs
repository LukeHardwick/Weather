using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Weather.Api;
using Weather.Core;
using Weather.Data;
using Weather.Data.Migrations;

namespace Weather.Tests;

/// <summary>
/// Runs against the PostgreSQL in ConnectionStrings:Weather (user secrets or environment variable), migrated to
/// the latest version; skipped when it isn't configured. Uses a day in 2099, so loaded data isn't touched.
/// </summary>
[NonParallelizable]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class PartitionTests
{
    private static readonly string TestDigest = new('A', 64);
    private const string Partition = "tile_20990101";
    private const string TestStaticParamCode = "__test_static_orography__";
    private NpgsqlDataSource? _dataSource;

    [SetUp]
    public async Task SetUp()
    {
        var connectionString = WeatherConfiguration.ForTools().GetConnectionString(WeatherConfiguration.ConnectionStringName);
        if (string.IsNullOrEmpty(connectionString))
        {
            Assert.Ignore("ConnectionStrings:Weather is not configured.");
        }
        _dataSource = NpgsqlDataSource.Create(connectionString);
        await CleanupTestArtifactsAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        if (_dataSource is not null)
        {
            try
            {
                await CleanupTestArtifactsAsync();
            }
            finally
            {
                await _dataSource.DisposeAsync();
            }
        }
    }

    [Test]
    public async Task LayoutRejectsStoredGeometryDrift()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var options = new DbContextOptionsBuilder<WeatherDbContext>();
        WeatherDbContext.Configure(options, _dataSource!);
        await using var db = new WeatherDbContext(options.Options);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TEMP TABLE grid ON COMMIT DROP AS SELECT * FROM grid;
            UPDATE grid SET origin_latitude = 1
            """, ct);
        await Assert.ThrowsAsync<InvalidDataException>(() => CoverageLayout.LoadAsync(db, "MissionLand", ct));
    }

    [Test]
    public async Task PartitionMigrationHandlesFreshAndPreviouslyCombinedSchemas()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var options = new DbContextOptionsBuilder<WeatherDbContext>();
        WeatherDbContext.Configure(options, _dataSource!);
        await using var db = new WeatherDbContext(options.Options);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Roll back the entire test schema with this transaction, including EF history.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE SCHEMA weather_migration_test;
            SET LOCAL search_path TO weather_migration_test;
            """, ct);
        var migrator = db.GetService<IMigrator>();
        await using var script = db.Database.GetDbConnection().CreateCommand();
        script.Transaction = tx.GetDbTransaction();
        script.CommandText = migrator.GenerateScript(null, nameof(InitialProduction), MigrationsSqlGenerationOptions.NoTransactions);
        await script.ExecuteNonQueryAsync(ct);
        Assert.That(await db.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('static_tile') IS NOT NULL AND to_regclass('tile') IS NULL
               AND to_regprocedure('ensure_tile_partition(timestamptz)') IS NULL AS "Value"
            """).SingleAsync(ct), Is.True);
        script.CommandText = migrator.GenerateScript(nameof(InitialProduction), nameof(AddTilePartitioning),
            MigrationsSqlGenerationOptions.NoTransactions);
        await script.ExecuteNonQueryAsync(ct);

        // Old installations have both tile tables but only InitialProduction in their history.
        await db.Database.ExecuteSqlRawAsync("""
            SELECT ensure_tile_partition('2099-01-01T00:00:00Z');
            INSERT INTO tile VALUES ('2099-01-01T00:00:00Z','2099-01-01T00:00:00Z',1,1,0,0,1,repeat('x',2056)::bytea);
            DELETE FROM "__EFMigrationsHistory" WHERE migration_id = '20261223093936_AddTilePartitioning';
            """, ct);
        await script.ExecuteNonQueryAsync(ct);
        Assert.That(await db.Tiles.CountAsync(ct), Is.EqualTo(1));
    }

    [Test]
    public async Task SchemaGuardRequiresExactlyTheDeployedMigrations()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var options = new DbContextOptionsBuilder<WeatherDbContext>();
        WeatherDbContext.Configure(options, _dataSource!);
        await using var db = new WeatherDbContext(options.Options);
        Assert.That(await db.HasCurrentSchemaAsync(ct), Is.True);

        // Shadow history for this connection only, leaving the real schema untouched.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TEMP TABLE "__EFMigrationsHistory" ON COMMIT DROP AS
            SELECT * FROM "__EFMigrationsHistory" WITH NO DATA
            """, ct);
        Assert.That(await db.HasCurrentSchemaAsync(ct), Is.False);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO "__EFMigrationsHistory" VALUES ('20990101000000_Unknown', '10.0.0')
            """, ct);
        Assert.That(await db.HasCurrentSchemaAsync(ct), Is.False);
    }

    [Test]
    public async Task RunCannotUseAnotherDatasetsCoverage()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var conn = await _dataSource!.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            WITH other AS (
                INSERT INTO dataset (code, name, provider, licence, source_uri, grid_id)
                VALUES ('__test_other__','other','test','test','test',1) RETURNING id
            )
            INSERT INTO model_run (dataset_id, reference_time, status, coverage_id, max_lead_hours, started_at)
            SELECT id, now(), 'loading', 1, 6, now() FROM other
            """, conn, tx);
        var error = (await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync(ct)))!;
        Assert.That(error.SqlState, Is.EqualTo(PostgresErrorCodes.ForeignKeyViolation));
    }

    [Test]
    public async Task ProductionSchemaHasNoFloatOnlyReaders()
    {
        await using var cmd = _dataSource!.CreateCommand("""
            SELECT to_regprocedure('tile_value(bytea,integer)') IS NULL
               AND to_regprocedure('tile_values(bytea)') IS NULL
               AND to_regclass('tile') IS NOT NULL
            """);
        Assert.That((bool)(await cmd.ExecuteScalarAsync(TestContext.CurrentContext.CancellationToken))!, Is.True);
    }

    [Test]
    public async Task ProductionSeedsAndCompressionMatchTheCodec()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await new TileStore(_dataSource!).EnsureTilePartitionAsync(new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc), ct);
        await using var cmd = _dataSource!.CreateCommand("""
            SELECT (SELECT count(*) = 2 FROM coverage c JOIN dataset d ON c.dataset_id = d.id
                    JOIN grid g ON d.grid_id = g.id JOIN tile_scheme s ON s.grid_id = g.id
                    WHERE d.code = 'global-deterministic-10km' AND d.id = 1 AND g.id = 1 AND s.id = 1
                      AND (c.id, c.name) IN ((1,'MissionLand'),(2,'World'))
                      AND g.longitude_count = 2560 AND g.latitude_count = 1920
                      AND s.tile_width = 32 AND s.tile_height = 32)
               AND (SELECT count(*) = 3 FROM pg_attribute WHERE attname = 'data' AND attcompression = 'l'
                    AND attrelid IN ('tile'::regclass, 'tile_20990101'::regclass, 'static_tile'::regclass))
            """);
        Assert.That((bool)(await cmd.ExecuteScalarAsync(ct))!, Is.True);
    }

    [Test]
    public async Task BothTileTablesRejectMalformedShapes()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var parameter = await InsertTestParameterAsync(TestStaticParamCode, ct);
        var time = new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await new TileStore(_dataSource!).EnsureTilePartitionAsync(time, ct);
        foreach (var sql in new[]
        {
            "INSERT INTO tile (coverage_id, parameter_id, reference_time, valid_time, tile_y, tile_x, level_count, data) VALUES (1,$1,$2,$2,0,0,$3,$4)",
            "INSERT INTO static_tile (coverage_id, parameter_id, reference_time, tile_y, tile_x, level_count, data) VALUES (1,$1,$2,0,0,$3,$4)"
        })
        {
            foreach (var (levels, bytes) in new[] { (0, 0), (1, 2055), (2, 4096), (2, 8193) })
            {
                await using var cmd = _dataSource!.CreateCommand(sql);
                cmd.Parameters.AddWithValue(parameter);
                cmd.Parameters.AddWithValue(time);
                cmd.Parameters.AddWithValue(levels);
                cmd.Parameters.AddWithValue(new byte[bytes]);
                var error = (await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync(ct)))!;
                Assert.That(error.SqlState, Is.EqualTo(PostgresErrorCodes.CheckViolation));
            }
        }
    }

    [Test]
    public async Task TwoSessionsCreatingTheSameDaysPartition_BothSucceed()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var firstConnection = await _dataSource!.OpenConnectionAsync(ct);
        await using var firstTransaction = await firstConnection.BeginTransactionAsync(ct);
        await EnsurePartitionAsync(firstConnection, new DateTime(2099, 1, 1, 6, 0, 0, DateTimeKind.Utc), ct);

        var secondSession = Task.Run(async () =>
        {
            await using var secondConnection = await _dataSource.OpenConnectionAsync(ct);
            await EnsurePartitionAsync(secondConnection, new DateTime(2099, 1, 1, 12, 0, 0, DateTimeKind.Utc), ct);
        }, ct);
        await Task.Delay(500, ct);
        Assert.That(secondSession.IsCompleted, Is.False, "The second session should wait for the first.");

        await firstTransaction.CommitAsync(ct);
        await secondSession;

        await using var check = _dataSource.CreateCommand($"SELECT to_regclass('{Partition}') IS NOT NULL");
        Assert.That((bool)(await check.ExecuteScalarAsync(ct))!, Is.True);
    }

    [Test]
    public async Task TileCopyWriter_BatchOverload_RoundTripsPooledMultiSlabTiles()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var range = new CellRange(0, 31, 0, 95);
        var fieldA = new float[3072];
        fieldA[0] = float.NaN;
        var fieldB = Enumerable.Range(0, 3072).Select(i => (float)i).ToArray();

        using var slabA = TestSlabs.Make(range, fieldA);
        using var slabB = TestSlabs.Make(range, fieldB);
        using var batchA = TileBuilder.Build(slabA);
        using var batchB = TileBuilder.Build(slabB);

        var refTime = new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var validTime = new DateTime(2099, 1, 1, 2, 0, 0, DateTimeKind.Utc);
        await using var conn = await _dataSource!.OpenConnectionAsync(ct);
        await using (var create = new NpgsqlCommand("CREATE TEMP TABLE tile_copy_test (LIKE tile)", conn))
        {
            await create.ExecuteNonQueryAsync(ct);
        }

        async Task<ulong> CopyAsync(short parameter, TileBatch batch)
        {
            var target = new TileFileWrite(1, "fixture", 16, 1, parameter, refTime, TestDigest, validTime);
            await using var importer = await conn.BeginBinaryImportAsync(
                "COPY tile_copy_test (valid_time, reference_time, coverage_id, parameter_id, tile_y, tile_x, level_count, data) FROM STDIN (FORMAT BINARY)", ct);
            await TileCopyWriter.WriteBatchAsync(importer, target, false, batch, ct);
            return await importer.CompleteAsync(ct);
        }

        var writtenA = await CopyAsync(10, batchA);
        var writtenB = await CopyAsync(11, batchB);
        Assert.That(writtenA + writtenB, Is.EqualTo(6UL));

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
            Assert.That(reader.GetDateTime(0).ToUniversalTime(), Is.EqualTo(validTime));
            Assert.That(reader.GetDateTime(1).ToUniversalTime(), Is.EqualTo(refTime));
            Assert.That(reader.GetInt16(2), Is.EqualTo((short)1));
            Assert.That(reader.GetInt16(3), Is.EqualTo(paramId));
            Assert.That(reader.GetInt16(4), Is.EqualTo(tile.TileY));
            Assert.That(reader.GetInt16(5), Is.EqualTo(tile.TileX));
            Assert.That(reader.GetInt16(6), Is.EqualTo(tile.LevelCount));
            Assert.That(reader.GetFieldValue<byte[]>(7), Is.EqualTo(tile.Data.ToArray()));
        }

        Assert.That(seen, Is.EqualTo(expected.Count));
    }

    [Test]
    public async Task TilePrimaryKey_StartsWithCoverageParameterValidTime()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var cmd = _dataSource!.CreateCommand("""
            SELECT array_agg(a.attname ORDER BY k.ord)
            FROM pg_index i
            CROSS JOIN LATERAL unnest(i.indkey) WITH ORDINALITY AS k(attnum, ord)
            JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum
            WHERE i.indrelid = 'tile'::regclass AND i.indisprimary
            """);
        var columns = (string[])(await cmd.ExecuteScalarAsync(ct))!;
        Assert.That(columns, Is.EqualTo<string[]>(["coverage_id", "parameter_id", "valid_time", "tile_y", "tile_x"]));
    }

    [Test]
    public async Task FlightStoreRejectsStaleDigestAndTileWithDifferentOwner()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var owner = new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var valid = owner.AddHours(6);
        var writer = new TileStore(_dataSource!);
        await writer.EnsureTilePartitionAsync(valid, ct);
        var id = await InsertTestParameterAsync(TestStaticParamCode, ct);
        var run = await InsertModelRunAsync(owner, ct);
        using var slab = TestSlabs.Make(new CellRange(0, 31, 0, 31), new float[TileScheme.Cells]);
        using var batch = TileBuilder.Build(slab);
        await writer.WriteDynamicFileAsync(new TileFileWrite(run, "sample.nc", 16, 1, id, owner, TestDigest, valid), batch, ct);

        var options = new DbContextOptionsBuilder<WeatherDbContext>();
        WeatherDbContext.Configure(options, _dataSource!);
        var factory = new PooledDbContextFactory<WeatherDbContext>(options.Options);
        var reader = new FlightStore(factory);
        var field = new Field(id, TestStaticParamCode, "m", owner, TestDigest, 1, 0, 0);
        Task<FlightTile> ReadAsync(Field expected) =>
            reader.LoadAsync(new PublishedHour(1, valid, [expected]), 0, 0, ct).AsTask();

        await ReadAsync(field);
        await Assert.ThrowsAsync<PublicationChangedException>(() => ReadAsync(field with { Digest = new string('B', 64) }));

        // The tile and request now agree, but the publication still belongs to the earlier run.
        await using var db = await factory.CreateDbContextAsync(ct);
        var changed = await db.Tiles.Where(t => t.CoverageId == 1 && t.ParameterId == id && t.ValidTime == valid)
            .ExecuteUpdateAsync(update => update.SetProperty(t => t.ReferenceTime, valid), ct);
        Assert.That(changed, Is.EqualTo(1));
        await Assert.ThrowsAsync<PublicationChangedException>(() => ReadAsync(field with { ReferenceTime = valid }));
    }

    [Test]
    public async Task TileStore_WriteDynamicFile_EnforcesNewerReferenceTimeWins()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var store = new TileStore(_dataSource!);
        var validTime = new DateTime(2099, 1, 1, 6, 0, 0, DateTimeKind.Utc);
        var olderRef = new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var newerRef = new DateTime(2099, 1, 1, 6, 0, 0, DateTimeKind.Utc);
        await store.EnsureTilePartitionAsync(validTime, ct);

        var paramId = await InsertTestParameterAsync(TestStaticParamCode, ct);
        var olderRunId = await InsertModelRunAsync(olderRef, ct);
        var newerRunId = await InsertModelRunAsync(newerRef, ct);

        var range = new CellRange(0, 31, 0, 63);
        using var slab1 = TestSlabs.Make(range, new float[2048]);
        using var batch1 = TileBuilder.Build(slab1);
        using var slab2 = TestSlabs.Make(range, MixedField());
        using var batch2 = TileBuilder.Build(slab2);

        var first = await store.WriteDynamicFileAsync(
            new TileFileWrite(olderRunId, "older.nc", 16, CoverageId: 1, ParameterId: paramId, olderRef, TestDigest, validTime), batch1, ct);
        Assert.That(first.Written, Is.True);
        Assert.That(first.Tiles, Is.EqualTo(2));

        var overwritten = await store.WriteDynamicFileAsync(
            new TileFileWrite(newerRunId, "newer.nc", 16, CoverageId: 1, ParameterId: paramId, newerRef, TestDigest, validTime), batch2, ct);
        Assert.That(overwritten.Written, Is.True);
        Assert.That(overwritten.Tiles, Is.EqualTo(2));
        Assert.That(overwritten.Bytes, Is.EqualTo(6152));

        // A commit completed between preflight and the field lock. Do not rewrite the winning bytes.
        var durable = new TileFileWrite(newerRunId, "newer.nc", 16, 1, paramId, newerRef, TestDigest, validTime);
        var replay = await store.WriteDynamicFileAsync(durable, batch1, ct);
        Assert.That(replay.Skipped, Is.True);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.WriteDynamicFileAsync(durable with { SourceSha256 = new string('B', 64) }, batch1, ct));

        // A metadata constraint failure after COPY rolls the whole replacement back.
        var invalid = new TileFileWrite(newerRunId, "newer.nc", 23, 1, paramId, newerRef, "bad", validTime, Correct: true);
        var rejected = (await Assert.ThrowsAsync<PostgresException>(() => store.WriteDynamicFileAsync(invalid, batch1, ct)))!;
        Assert.That(rejected.SqlState, Is.EqualTo(PostgresErrorCodes.CheckViolation));

        // A failed correction must preserve the previously committed digest and outcome.
        await store.RecordFileFailureAsync(newerRunId, "newer.nc", 23, "correction failed", ct);
        await using var outcome = _dataSource!.CreateCommand(
            "SELECT source_sha256 FROM ingested_file WHERE run_id = $1 AND file_name = 'newer.nc' AND status = 'ok' AND size_bytes = 16");
        outcome.Parameters.AddWithValue(newerRunId);
        Assert.That((string?)await outcome.ExecuteScalarAsync(ct), Is.EqualTo(TestDigest));

        // Older run arriving after a newer run must be marked superseded without overwriting stored tiles.
        var superseded = await store.WriteDynamicFileAsync(
            new TileFileWrite(olderRunId, "older-late.nc", 16, CoverageId: 1, ParameterId: paramId, olderRef, TestDigest, validTime), batch1, ct);
        Assert.That(superseded.Written, Is.False);
        Assert.That(superseded.Tiles, Is.EqualTo(0));

        await CheckMixedTilesAsync($"SELECT data FROM tile WHERE parameter_id = {paramId} AND valid_time = $1 ORDER BY tile_x", validTime, ct);
        await using var published = _dataSource!.CreateCommand("""
            SELECT reference_time FROM field_availability
            WHERE coverage_id = 1 AND parameter_id = $1 AND valid_time = $2 AND source_sha256 = $3
              AND tile_count = 2 AND level_count = 1 AND interval_start IS NULL AND interval_end IS NULL
            """);
        published.Parameters.AddWithValue(paramId);
        published.Parameters.AddWithValue(validTime);
        published.Parameters.AddWithValue(TestDigest);
        Assert.That(await published.ExecuteScalarAsync(ct), Is.EqualTo(newerRef));

        await using var checkTile = _dataSource!.CreateCommand(
            $"SELECT reference_time FROM tile WHERE coverage_id = 1 AND parameter_id = {paramId} AND valid_time = $1 LIMIT 1");
        checkTile.Parameters.AddWithValue(validTime);
        Assert.That(((DateTime)(await checkTile.ExecuteScalarAsync(ct))!).ToUniversalTime(), Is.EqualTo(newerRef));

        await using var checkFile = _dataSource.CreateCommand(
            "SELECT status FROM ingested_file WHERE run_id = $1 AND file_name = 'older-late.nc'");
        checkFile.Parameters.AddWithValue(olderRunId);
        Assert.That((string?)await checkFile.ExecuteScalarAsync(ct), Is.EqualTo("superseded"));
    }

    [Test]
    public async Task TileStore_WriteStaticFile_WritesOnceAndSkipsDecodingOnSubsequentRuns()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var store = new TileStore(_dataSource!);
        var run1Ref = new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var run2Ref = new DateTime(2099, 1, 1, 6, 0, 0, DateTimeKind.Utc);
        var run1Id = await InsertModelRunAsync(run1Ref, ct);
        var run2Id = await InsertModelRunAsync(run2Ref, ct);
        var paramId = await InsertTestParameterAsync(TestStaticParamCode, ct);

        var range = new CellRange(0, 31, 0, 63);
        using var slab = TestSlabs.Make(range, MixedField());
        using var batch = TileBuilder.Build(slab);

        var first = await store.WriteStaticFileAsync(
            new TileFileWrite(run1Id, "orog-00z.nc", 16, CoverageId: 1, paramId, run1Ref, TestDigest),
            _ => [batch],
            ct);
        Assert.That(first.Written, Is.True);
        Assert.That(first.Tiles, Is.EqualTo(2));

        var secondDecoded = false;
        var second = await store.WriteStaticFileAsync(
            new TileFileWrite(run2Id, "orog-06z.nc", 16, CoverageId: 1, paramId, run2Ref, TestDigest),
            _ =>
            {
                secondDecoded = true;
                return [];
            },
            ct);
        Assert.That(second.Written, Is.False);
        Assert.That(secondDecoded, Is.False);
        await using var published = _dataSource!.CreateCommand("""
            SELECT reference_time FROM static_availability
            WHERE coverage_id = 1 AND parameter_id = $1 AND source_sha256 = $2 AND tile_count = 2 AND level_count = 1
            """);
        published.Parameters.AddWithValue(paramId);
        published.Parameters.AddWithValue(TestDigest);
        Assert.That(await published.ExecuteScalarAsync(ct), Is.EqualTo(run1Ref));
        Assert.That(first.Bytes, Is.EqualTo(6152));
        await CheckMixedTilesAsync("SELECT data FROM static_tile WHERE parameter_id = $1 ORDER BY tile_x", paramId, ct);

        await using var checkFile = _dataSource!.CreateCommand(
            "SELECT status FROM ingested_file WHERE run_id = $1 AND file_name = 'orog-06z.nc'");
        checkFile.Parameters.AddWithValue(run2Id);
        Assert.That((string?)await checkFile.ExecuteScalarAsync(ct), Is.EqualTo("superseded"));
    }

    [Test]
    public async Task StaticTileTable_HasExpectedPrimaryKeyAndLz4Compression()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var pkCmd = _dataSource!.CreateCommand("""
            SELECT array_agg(a.attname ORDER BY k.ord)
            FROM pg_index i
            CROSS JOIN LATERAL unnest(i.indkey) WITH ORDINALITY AS k(attnum, ord)
            JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum
            WHERE i.indrelid = 'static_tile'::regclass AND i.indisprimary
            """);
        var columns = (string[])(await pkCmd.ExecuteScalarAsync(ct))!;
        Assert.That(columns, Is.EqualTo<string[]>(["coverage_id", "parameter_id", "tile_y", "tile_x"]));

        await using var compCmd = _dataSource.CreateCommand("""
            SELECT attcompression::text
            FROM pg_attribute
            WHERE attrelid = 'static_tile'::regclass AND attname = 'data'
            """);
        Assert.That((string?)await compCmd.ExecuteScalarAsync(ct), Is.EqualTo("l"));
    }

    [Test]
    public async Task VacuumFreezeAnalyze_OnDailyPartition_Succeeds()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        await using var conn = await _dataSource!.OpenConnectionAsync(ct);
        var validTime = new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var partition = TileStore.PartitionNameFor(validTime);
        Assert.That(partition, Is.EqualTo(Partition));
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

        Assert.That(lastAnalyze, Is.Not.Null);
        Assert.That(lastAnalyze, Is.Not.TypeOf<DBNull>());
    }

    private static float[] MixedField()
    {
        var field = new float[2048];
        field[0] = 42.5f;
        field[32] = BitConverter.Int32BitsToSingle(0x7fc00012);
        return field;
    }

    private async Task CheckMixedTilesAsync<T>(string sql, T key, CancellationToken ct) where T : struct
    {
        await using var cmd = _dataSource!.CreateCommand(sql);
        cmd.Parameters.AddWithValue(key);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        foreach (var (bytes, index) in new[] { (2056, 0), (4096, 32) })
        {
            Assert.That(await reader.ReadAsync(ct), Is.True);
            var payload = reader.GetFieldValue<byte[]>(0);
            Assert.That(payload.Length, Is.EqualTo(bytes));
            var value = new TileCodec(1, payload).ReadCell(0, 0);
            Assert.That(BitConverter.SingleToInt32Bits(value), Is.EqualTo(BitConverter.SingleToInt32Bits(MixedField()[index])));
        }

        Assert.That(await reader.ReadAsync(ct), Is.False);
    }

    private async Task<int> InsertModelRunAsync(DateTime referenceTime, CancellationToken ct)
    {
        await using var cmd = _dataSource!.CreateCommand("""
            INSERT INTO model_run (dataset_id, reference_time, status, coverage_id, max_lead_hours, started_at)
            VALUES (1, $1, 'loading', 1, 6, now())
            RETURNING id
            """);
        cmd.Parameters.AddWithValue(referenceTime);
        return (int)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private async Task<short> InsertTestParameterAsync(string code, CancellationToken ct)
    {
        await using var cmd = _dataSource!.CreateCommand("""
            INSERT INTO parameter (dataset_id, code, variable_name, units, level_type, levels)
            VALUES (1, $1, 'surface_altitude', 'm', 'single', ARRAY[]::real[])
            RETURNING id
            """);
        cmd.Parameters.AddWithValue(code);
        return (short)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private static async Task EnsurePartitionAsync(NpgsqlConnection conn, DateTime validTime, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT ensure_tile_partition($1)", conn);
        cmd.Parameters.AddWithValue(validTime);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task CleanupTestArtifactsAsync()
    {
        await using var cmd = _dataSource!.CreateCommand($"""
            DELETE FROM field_availability WHERE parameter_id IN (SELECT id FROM parameter WHERE code = '{TestStaticParamCode}');
            DELETE FROM static_availability WHERE parameter_id IN (SELECT id FROM parameter WHERE code = '{TestStaticParamCode}');
            DELETE FROM static_tile WHERE parameter_id IN (SELECT id FROM parameter WHERE code = '{TestStaticParamCode}');
            DELETE FROM parameter WHERE code = '{TestStaticParamCode}';
            DELETE FROM model_run WHERE dataset_id = 1 AND coverage_id = 1 AND reference_time IN
                (TIMESTAMPTZ '2099-01-01 00:00Z', TIMESTAMPTZ '2099-01-01 06:00Z');
            DROP TABLE IF EXISTS {Partition};
            """);
        await cmd.ExecuteNonQueryAsync();
    }
}
