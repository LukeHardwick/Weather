using System.Globalization;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;
using Weather.Core;

namespace Weather.Data;

/// <summary>Start at band zero on every call. Each batch is borrowed until the iterator advances or closes.</summary>
public delegate IEnumerable<TileBatch> ReadBatches(CancellationToken ct);

/// <summary>Metadata identifying one NetCDF file being written to <c>tile</c> or <c>static_tile</c>.</summary>
public readonly record struct TileFileWrite(
    int RunId,
    string FileName,
    long SizeBytes,
    short CoverageId,
    short ParameterId,
    DateTime ReferenceTime,
    string SourceSha256,
    DateTime ValidTime = default,
    int? IntervalSeconds = null);

/// <summary>Outcome of an atomic file write (<see cref="Written"/> is false when superseded by another run).</summary>
public readonly record struct TileWriteResult(bool Written, int Tiles, long Bytes, int FallbackTiles, int Retries = 0);

/// <summary>
/// Data-layer operations on the partitioned <c>tile</c> table, <c>static_tile</c>, and ingest bookkeeping
/// that use PostgreSQL features outside EF Core (advisory locks, partition creation, atomic binary COPY
/// transactions, newer-run-wins checks, upsert, VACUUM).
/// </summary>
public sealed partial class TileStore(NpgsqlDataSource dataSource)
{
    private const int CoverageLockNamespace = 1;

    // Leave one connection for the coverage lock. Metadata work runs outside the COPY loop.
    public int WriterLimit
    {
        get
        {
            var pool = new NpgsqlConnectionStringBuilder(dataSource.ConnectionString);
            return !pool.Pooling ? 4 : pool.MaxPoolSize < 2
                ? throw new InvalidOperationException("Ingest requires at least two database connections.")
                : Math.Min(4, pool.MaxPoolSize - 1);
        }
    }

    private const string UpsertFileSql = """
        INSERT INTO ingested_file (run_id, file_name, size_bytes, status, error, processed_at, source_sha256)
        VALUES ($1, $2, $3, $4, $5, now(), $6)
        ON CONFLICT (run_id, file_name) DO UPDATE SET size_bytes = EXCLUDED.size_bytes,
            status = EXCLUDED.status, error = EXCLUDED.error, processed_at = now(),
            source_sha256 = EXCLUDED.source_sha256
        WHERE EXCLUDED.status <> 'failed' OR ingested_file.status = 'failed'
        """;

    private const string InsertParameterSql = """
        INSERT INTO parameter (dataset_id, code, variable_name, standard_name, units, cell_methods, level_type, levels)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
        ON CONFLICT (dataset_id, code) DO NOTHING
        """;

    [GeneratedRegex(@"^tile_\d{8}$")]
    private static partial Regex PartitionNamePattern();

    /// <summary>Formats the daily partition table name (<c>tile_YYYYMMDD</c>) matching <c>ensure_tile_partition()</c>.</summary>
    public static string PartitionNameFor(DateTime timestamp)
    {
        var utc = timestamp.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(timestamp, DateTimeKind.Utc)
            : timestamp.ToUniversalTime();
        return string.Create(CultureInfo.InvariantCulture, $"tile_{utc:yyyyMMdd}");
    }

    /// <summary>
    /// Acquires a transaction-scoped PostgreSQL advisory lock in the coverage lock namespace.
    /// Dispose the returned connection to release it.
    /// </summary>
    public async Task<NpgsqlConnection> AcquireCoverageLockAsync(CoverageLayout layout, CancellationToken ct = default)
    {
        var conn = await dataSource.OpenConnectionAsync(ct);
        try
        {
            var tx = await conn.BeginTransactionAsync(ct);
            await using var cmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock($1, hashtext($2))", conn, tx);
            cmd.Parameters.AddWithValue(CoverageLockNamespace);
            cmd.Parameters.AddWithValue($"weather_coverage:{layout.Dataset.Id}:{layout.Coverage.Id}");
            await cmd.ExecuteNonQueryAsync(ct);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    public async Task EnsureTilePartitionAsync(DateTime validTime, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand("SELECT ensure_tile_partition($1)");
        cmd.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = validTime, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Batches parameter registrations into a single round-trip with ON CONFLICT DO NOTHING.</summary>
    public async Task InsertParametersIfMissingAsync(
        short datasetId,
        IReadOnlyList<(string Code, FieldDefinition Definition)> parameters,
        CancellationToken ct = default)
    {
        if (parameters.Count == 0)
        {
            return;
        }

        await using var batch = dataSource.CreateBatch();
        foreach (var (code, info) in parameters)
        {
            var cmd = new NpgsqlBatchCommand(InsertParameterSql);
            cmd.Parameters.AddWithValue(datasetId);
            cmd.Parameters.AddWithValue(code);
            cmd.Parameters.AddWithValue(info.VariableName);
            cmd.Parameters.AddWithValue((object?)(info.StandardName ?? info.LongName) ?? DBNull.Value);
            cmd.Parameters.AddWithValue(info.Units);
            cmd.Parameters.AddWithValue((object?)info.CellMethods ?? DBNull.Value);
            cmd.Parameters.AddWithValue(info.LevelType);
            cmd.Parameters.AddWithValue(info.Levels.ToArray());
            batch.BatchCommands.Add(cmd);
        }

        await batch.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Atomically writes one pre-encoded <see cref="TileBatch"/> into <c>tile</c> and records <c>ingested_file</c>.
    /// If a newer run (<c>reference_time &gt; target.ReferenceTime</c>) already owns the slot, marks the file
    /// <c>superseded</c> without overwriting tiles.
    /// </summary>
    public Task<TileWriteResult> WriteDynamicFileAsync(
        TileFileWrite target,
        TileBatch batch,
        CancellationToken ct = default) =>
        WriteFileCoreAsync(target, isStatic: false, _ => [batch], ct);

    /// <summary>
    /// Atomically streams one or more <see cref="TileBatch"/> bands into <c>tile</c> and records <c>ingested_file</c>.
    /// Checks for a newer owning run before invoking <paramref name="readBatches"/> so superseded files skip decoding.
    /// </summary>
    public Task<TileWriteResult> WriteDynamicFileAsync(
        TileFileWrite target,
        ReadBatches readBatches,
        CancellationToken ct = default) =>
        WriteFileCoreAsync(target, isStatic: false, readBatches, ct);

    /// <summary>
    /// Atomically populates <c>static_tile</c> for a time-invariant parameter (such as <c>height_of_orography</c>).
    /// If another run has already populated the coverage, records <c>superseded</c> without invoking
    /// <paramref name="readBatches"/>.
    /// </summary>
    public Task<TileWriteResult> WriteStaticFileAsync(
        TileFileWrite target,
        ReadBatches readBatches,
        CancellationToken ct = default) =>
        WriteFileCoreAsync(target, isStatic: true, readBatches, ct);

    public async Task RecordFileFailureAsync(int runId, string fileName, long sizeBytes, string error, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await RecordOutcomeAsync(conn, null, runId, fileName, sizeBytes, FileOutcome.Failed, error, null, ct);
    }

    public async Task FreezePartitionAsync(string partition, CancellationToken ct = default)
    {
        if (!PartitionNamePattern().IsMatch(partition))
        {
            throw new ArgumentException($"Invalid tile partition name '{partition}'.", nameof(partition));
        }

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand($"VACUUM (FREEZE, ANALYZE) {partition}", conn)
        {
            CommandTimeout = 0, // large partitions (e.g. World) can exceed the 300 s default timeout
        };
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<TileWriteResult> WriteFileCoreAsync(
        TileFileWrite target,
        bool isStatic,
        ReadBatches readBatches,
        CancellationToken ct)
    {
        // A transient disconnect during COMMIT can mean either success or rollback.
        // Serialize with any still-finishing attempt before inspecting its durable outcome.
        TileWriteResult? committing = null;
        const int maxAttempts = 3;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var conn = await dataSource.OpenConnectionAsync(ct);
                await using var tx = await conn.BeginTransactionAsync(ct);
                await using var gate = new NpgsqlCommand(
                    "SET LOCAL synchronous_commit = on; SELECT pg_advisory_xact_lock(3, hashtext(@slot))", conn, tx);
                gate.Parameters.AddWithValue("slot", FormattableString.Invariant(
                    $"{target.CoverageId}:{target.ParameterId}:{(isStatic ? 0 : target.ValidTime.Ticks)}"));
                await gate.ExecuteNonQueryAsync(ct);

                if (committing is { } previous && await WasCommittedAsync(conn, tx, target, isStatic, previous, ct))
                {
                    return previous with { Retries = attempt };
                }

                if (attempt == maxAttempts)
                {
                    throw new NpgsqlException("Could not confirm the final field commit. Replay the source.");
                }

                committing = null;
                var result = await StageFieldAsync(conn, tx, target, isStatic, readBatches, ct);
                await RecordOutcomeAsync(conn, tx, target.RunId, target.FileName, target.SizeBytes,
                    result.Written ? FileOutcome.Ok : FileOutcome.Superseded, null, target.SourceSha256, ct);
                committing = result;
                await tx.CommitAsync(ct);
                return result with { Retries = attempt };
            }
            catch (NpgsqlException ex) when (ex.IsTransient && !ct.IsCancellationRequested &&
                (attempt + 1 < maxAttempts || (attempt + 1 == maxAttempts && committing.HasValue)))
            {
                await Task.Delay(100 << attempt, ct);
            }
        }
    }

    private static async Task<bool> WasCommittedAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        TileFileWrite file, bool isStatic, TileWriteResult previous, CancellationToken ct)
    {
        await using var check = new NpgsqlCommand("""
            SELECT status FROM ingested_file WHERE run_id = $1 AND file_name = $2 AND source_sha256 = $3
            """, conn, tx);
        check.Parameters.AddWithValue(file.RunId);
        check.Parameters.AddWithValue(file.FileName);
        check.Parameters.AddWithValue(file.SourceSha256);
        if (await check.ExecuteScalarAsync(ct) is not string status)
        {
            return false;
        }

        var owner = await GetOwnerAsync(conn, tx, file, isStatic, ct);
        return previous.Written
            ? status == FileOutcome.Ok && owner == file.ReferenceTime
            : status == FileOutcome.Superseded && IsSuperseded(isStatic, owner, file.ReferenceTime);
    }

    private static async Task<DateTime?> GetOwnerAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        TileFileWrite file, bool isStatic, CancellationToken ct)
    {
        await using var cmd = SlotCommand(conn, tx, file, isStatic,
            "SELECT reference_time FROM static_availability WHERE coverage_id = $1 AND parameter_id = $2",
            "SELECT reference_time FROM field_availability WHERE coverage_id = $1 AND parameter_id = $2 AND valid_time = $3");
        return await cmd.ExecuteScalarAsync(ct) is DateTime owner ? owner.ToUniversalTime() : null;
    }

    private static NpgsqlCommand SlotCommand(NpgsqlConnection conn, NpgsqlTransaction tx, TileFileWrite file,
        bool isStatic, string terrain, string forecast)
    {
        var cmd = new NpgsqlCommand(isStatic ? terrain : forecast, conn, tx);
        cmd.Parameters.AddWithValue(file.CoverageId);
        cmd.Parameters.AddWithValue(file.ParameterId);
        if (!isStatic)
        {
            cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, file.ValidTime);
        }

        return cmd;
    }

    // Terrain keeps its first owner. Forecasts keep the latest. Either owner can correct its own field.
    public static bool IsSuperseded(bool isStatic, DateTime? owner, DateTime incoming) =>
        owner.HasValue && (isStatic ? owner != incoming : owner > incoming);

    private static async Task<TileWriteResult> StageFieldAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        TileFileWrite target, bool isStatic,
        ReadBatches readBatches, CancellationToken ct)
    {
        var existingRef = await GetOwnerAsync(conn, tx, target, isStatic, ct);
        if (IsSuperseded(isStatic, existingRef, target.ReferenceTime))
        {
            return default;
        }

        if (existingRef is not null)
        {
            await using var delete = SlotCommand(conn, tx, target, isStatic,
                "DELETE FROM static_tile WHERE coverage_id = $1 AND parameter_id = $2",
                "DELETE FROM tile WHERE coverage_id = $1 AND parameter_id = $2 AND valid_time = $3");
            await delete.ExecuteNonQueryAsync(ct);
        }

        var tiles = 0;
        var fallback = 0;
        var levels = 0;
        long bytes = 0;
        await using (var importer = await TileCopyWriter.BeginCopyAsync(conn, isStatic, ct))
        {
            foreach (var batch in readBatches(ct))
            {
                foreach (var tile in batch.Tiles)
                {
                    if (levels != 0 && levels != tile.LevelCount)
                    {
                        throw new InvalidDataException("Inconsistent level counts within a field.");
                    }

                    levels = tile.LevelCount;
                    if (tile.Data.Length != levels * TileCodec.BlockBytes)
                    {
                        fallback++;
                    }
                }

                tiles += batch.Count;
                bytes += batch.TotalDataBytes;
                await TileCopyWriter.WriteBatchAsync(importer, target, isStatic, batch, ct);
            }

            await importer.CompleteAsync(ct);
        }

        await PublishAsync(conn, tx, target, isStatic, levels, tiles, ct);
        return new TileWriteResult(Written: true, tiles, bytes, fallback);
    }

    // The caller holds the coverage lock from winner selection through commit.
    private static async Task PublishAsync(NpgsqlConnection conn, NpgsqlTransaction tx, TileFileWrite file,
        bool isStatic, int levels, int tiles, CancellationToken ct)
    {
        const string terrain = """
            INSERT INTO static_availability
                (dataset_id, coverage_id, reference_time, parameter_id, source_sha256, level_count, tile_count)
            SELECT dataset_id, coverage_id, reference_time, $4, $5, $6, $7
            FROM model_run WHERE id = $1 AND coverage_id = $2 AND reference_time = $3
            ON CONFLICT (coverage_id, parameter_id) DO UPDATE SET
                source_sha256 = excluded.source_sha256, level_count = excluded.level_count, tile_count = excluded.tile_count
            WHERE static_availability.reference_time = excluded.reference_time
            """;
        const string forecast = """
            INSERT INTO field_availability
                (dataset_id, coverage_id, reference_time, parameter_id, source_sha256, level_count, tile_count,
                 valid_time, interval_start, interval_end)
            SELECT dataset_id, coverage_id, reference_time, $4, $5, $6, $7, $8, $9, $10
            FROM model_run WHERE id = $1 AND coverage_id = $2 AND reference_time = $3
            ON CONFLICT (coverage_id, parameter_id, valid_time) DO UPDATE SET
                reference_time = excluded.reference_time, source_sha256 = excluded.source_sha256,
                level_count = excluded.level_count, tile_count = excluded.tile_count,
                interval_start = excluded.interval_start, interval_end = excluded.interval_end
            WHERE field_availability.reference_time <= excluded.reference_time
            """;
        await using var cmd = new NpgsqlCommand(isStatic ? terrain : forecast, conn, tx);
        cmd.Parameters.AddWithValue(file.RunId);
        cmd.Parameters.AddWithValue(file.CoverageId);
        cmd.Parameters.AddWithValue(file.ReferenceTime);
        cmd.Parameters.AddWithValue(file.ParameterId);
        cmd.Parameters.AddWithValue(file.SourceSha256);
        cmd.Parameters.AddWithValue(checked((short)levels));
        cmd.Parameters.AddWithValue(tiles);
        if (!isStatic)
        {
            cmd.Parameters.AddWithValue(file.ValidTime);
            cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz,
                file.IntervalSeconds is int seconds ? file.ValidTime.AddSeconds(-seconds) : DBNull.Value);
            cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz,
                file.IntervalSeconds.HasValue ? file.ValidTime : DBNull.Value);
        }

        if (await cmd.ExecuteNonQueryAsync(ct) != 1)
        {
            throw new InvalidDataException("Field does not match its publishing run or lost ownership.");
        }
    }

    private static async Task RecordOutcomeAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, int runId,
        string fileName, long size, string status, string? error, string? digest, CancellationToken ct)
    {
        await using var upsert = new NpgsqlCommand(UpsertFileSql, conn, tx);
        upsert.Parameters.AddWithValue(runId);
        upsert.Parameters.AddWithValue(fileName);
        upsert.Parameters.AddWithValue(size);
        upsert.Parameters.AddWithValue(status);
        upsert.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)error ?? DBNull.Value);
        upsert.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)digest ?? DBNull.Value);
        await upsert.ExecuteNonQueryAsync(ct);
    }
}
