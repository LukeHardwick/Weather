using System.Globalization;
using Npgsql;
using NpgsqlTypes;
using Weather.Core;

namespace Weather.Data;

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
    int? IntervalSeconds = null,
    bool Correct = false);

public sealed class UncertainCommitException(Exception cause)
    : Exception("Field commit acknowledgement was lost. Replay the immutable selection.", cause);

/// <summary>A committed field, superseded field or matching revision that finished after planning.</summary>
public readonly record struct TileWriteResult(bool Written, int Tiles, long Bytes, int FallbackTiles, bool Skipped = false);

/// <summary>
/// Data-layer operations on the partitioned <c>tile</c> table, <c>static_tile</c>, and ingest bookkeeping
/// that use PostgreSQL features outside EF Core (advisory locks, partition creation, atomic binary COPY
/// transactions, newer-run-wins checks, upsert, VACUUM).
/// </summary>
public sealed class TileStore(NpgsqlDataSource dataSource)
{
    // PostgreSQL advisory lock keys use 1 for coverage, 2 for partition creation and 3 for field publication.
    private const int CoverageLockNamespace = 1;
    private const int MaxConcurrentWriters = 4;

    // Leave one connection for the coverage lock. Metadata work runs outside the COPY loop.
    public int WriterLimit { get; } = GetWriterLimit(dataSource);

    private static int GetWriterLimit(NpgsqlDataSource source)
    {
        var pool = new NpgsqlConnectionStringBuilder(source.ConnectionString);
        if (!pool.Pooling)
        {
            return MaxConcurrentWriters;
        }

        if (pool.MaxPoolSize < 2)
        {
            throw new InvalidOperationException("Ingest requires at least two database connections.");
        }

        return Math.Min(MaxConcurrentWriters, pool.MaxPoolSize - 1);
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

    /// <summary>Formats the daily partition table name (<c>tile_YYYYMMDD</c>) matching <c>ensure_tile_partition()</c>.</summary>
    public static string PartitionNameFor(DateTime timestamp)
    {
        var utc = timestamp.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(timestamp, DateTimeKind.Utc)
            : timestamp.ToUniversalTime();
        return PartitionNameFor(DateOnly.FromDateTime(utc));
    }

    public static string PartitionNameFor(DateOnly day) => string.Create(CultureInfo.InvariantCulture, $"tile_{day:yyyyMMdd}");

    /// <summary>
    /// Acquires a transaction-scoped PostgreSQL advisory lock in the coverage lock namespace.
    /// Dispose the returned connection to release it.
    /// </summary>
    public async Task<NpgsqlConnection> AcquireCoverageLockAsync(CoverageLayout layout, CancellationToken ct = default)
    {
        var connection = await dataSource.OpenConnectionAsync(ct);
        try
        {
            var transaction = await connection.BeginTransactionAsync(ct);
            await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock($1, hashtext($2))", connection, transaction);
            command.Parameters.AddWithValue(CoverageLockNamespace);
            command.Parameters.AddWithValue($"weather_coverage:{layout.Dataset.Id}:{layout.Coverage.Id}");
            await command.ExecuteNonQueryAsync(ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public async Task EnsureTilePartitionAsync(DateTime validTime, CancellationToken ct = default)
    {
        await using var command = dataSource.CreateCommand("SELECT ensure_tile_partition($1)");
        command.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = validTime, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Batches parameter registrations into a single round-trip with ON CONFLICT DO NOTHING.</summary>
    public async Task InsertParametersIfMissingAsync(
        short datasetId,
        IReadOnlyList<(string Code, FieldInfo Definition)> parameters,
        CancellationToken ct = default)
    {
        if (parameters.Count == 0)
        {
            return;
        }

        await using var batch = dataSource.CreateBatch();
        foreach (var (code, info) in parameters)
        {
            var command = new NpgsqlBatchCommand(InsertParameterSql);
            command.Parameters.AddWithValue(datasetId);
            command.Parameters.AddWithValue(code);
            command.Parameters.AddWithValue(info.VariableName);
            command.Parameters.AddWithValue((object?)(info.StandardName ?? info.LongName) ?? DBNull.Value);
            command.Parameters.AddWithValue(info.Units);
            command.Parameters.AddWithValue((object?)info.CellMethods ?? DBNull.Value);
            command.Parameters.AddWithValue(info.LevelType.ToDbName());
            command.Parameters.AddWithValue(info.Levels);
            batch.BatchCommands.Add(command);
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
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await RecordOutcomeAsync(connection, null, runId, fileName, sizeBytes, FileOutcome.Failed, error, null, ct);
    }

    public async Task FreezePartitionAsync(DateOnly day, CancellationToken ct = default)
    {
        var partition = PartitionNameFor(day);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand($"VACUUM (FREEZE, ANALYZE) {partition}", connection)
        {
            CommandTimeout = 0, // large partitions (e.g. World) can exceed the 300 s default timeout
        };
        await command.ExecuteNonQueryAsync(ct);
    }

    private async Task<TileWriteResult> WriteFileCoreAsync(
        TileFileWrite target,
        bool isStatic,
        ReadBatches readBatches,
        CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var gate = new NpgsqlCommand(
            "SET LOCAL synchronous_commit = on; SELECT pg_advisory_xact_lock(3, hashtext(@slot))", connection, transaction);
        gate.Parameters.AddWithValue("slot", FormattableString.Invariant(
            $"{target.CoverageId}:{target.ParameterId}:{(isStatic ? 0 : target.ValidTime.Ticks)}"));
        await gate.ExecuteNonQueryAsync(ct);

        // A previous writer may have lost its connection while COMMIT was still finishing.
        // Read in a new statement after acquiring the lock for a fresh READ COMMITTED snapshot.
        await using var check = new NpgsqlCommand("""
            SELECT source_sha256 FROM ingested_file
            WHERE run_id = $1 AND file_name = $2 AND status IN ('ok', 'superseded')
            """, connection, transaction);
        check.Parameters.AddWithValue(target.RunId);
        check.Parameters.AddWithValue(target.FileName);
        if (await check.ExecuteScalarAsync(ct) is string previous)
        {
            if (previous == target.SourceSha256)
            {
                return new(false, 0, 0, 0, Skipped: true);
            }

            if (!target.Correct)
            {
                throw new InvalidDataException("A different revision finished after planning. Review before using --correct.");
            }
        }

        var result = await StageFieldAsync(connection, transaction, target, isStatic, readBatches, ct);
        await RecordOutcomeAsync(connection, transaction, target.RunId, target.FileName, target.SizeBytes, result.Written ? FileOutcome.Ok : FileOutcome.Superseded, null, target.SourceSha256, ct);
        try
        {
            await transaction.CommitAsync(ct);
        }
        catch (Exception ex) when (ex is not PostgresException)
        {
            throw new UncertainCommitException(ex);
        }

        return result;
    }

    private static async Task<DateTime?> GetOwnerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        TileFileWrite file, bool isStatic, CancellationToken ct)
    {
        await using var command = SlotCommand(connection, transaction, file, isStatic,
            "SELECT reference_time FROM static_availability WHERE coverage_id = $1 AND parameter_id = $2",
            "SELECT reference_time FROM field_availability WHERE coverage_id = $1 AND parameter_id = $2 AND valid_time = $3");
        return await command.ExecuteScalarAsync(ct) is DateTime owner ? owner.ToUniversalTime() : null;
    }

    private static NpgsqlCommand SlotCommand(NpgsqlConnection connection, NpgsqlTransaction transaction, TileFileWrite file,
        bool isStatic, string terrain, string forecast)
    {
        var command = new NpgsqlCommand(isStatic ? terrain : forecast, connection, transaction);
        command.Parameters.AddWithValue(file.CoverageId);
        command.Parameters.AddWithValue(file.ParameterId);
        if (!isStatic)
        {
            command.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, file.ValidTime);
        }

        return command;
    }

    // Terrain keeps its first owner. Forecasts keep the latest. Either owner can correct its own field.
    public static bool IsSuperseded(bool isStatic, DateTime? owner, DateTime incoming) =>
        owner.HasValue && (isStatic ? owner != incoming : owner > incoming);

    private static async Task<TileWriteResult> StageFieldAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        TileFileWrite target, bool isStatic,
        ReadBatches readBatches, CancellationToken ct)
    {
        var existingRef = await GetOwnerAsync(connection, transaction, target, isStatic, ct);
        if (IsSuperseded(isStatic, existingRef, target.ReferenceTime))
        {
            return default;
        }

        if (existingRef is not null)
        {
            await using var delete = SlotCommand(connection, transaction, target, isStatic,
                "DELETE FROM static_tile WHERE coverage_id = $1 AND parameter_id = $2",
                "DELETE FROM tile WHERE coverage_id = $1 AND parameter_id = $2 AND valid_time = $3");
            await delete.ExecuteNonQueryAsync(ct);
        }

        var tiles = 0;
        var fallback = 0;
        var levels = 0;
        long bytes = 0;
        await using (var importer = await TileCopyWriter.BeginCopyAsync(connection, isStatic, ct))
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
                }

                fallback += batch.FallbackCount;
                tiles += batch.Count;
                bytes += batch.TotalDataBytes;
                await TileCopyWriter.WriteBatchAsync(importer, target, isStatic, batch, ct);
            }

            await importer.CompleteAsync(ct);
        }

        await PublishAsync(connection, transaction, target, isStatic, levels, tiles, ct);
        return new TileWriteResult(Written: true, tiles, bytes, fallback);
    }

    // The caller holds the coverage lock from winner selection through commit.
    private static async Task PublishAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, TileFileWrite file,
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
        await using var command = new NpgsqlCommand(isStatic ? terrain : forecast, connection, transaction);
        command.Parameters.AddWithValue(file.RunId);
        command.Parameters.AddWithValue(file.CoverageId);
        command.Parameters.AddWithValue(file.ReferenceTime);
        command.Parameters.AddWithValue(file.ParameterId);
        command.Parameters.AddWithValue(file.SourceSha256);
        command.Parameters.AddWithValue(checked((short)levels));
        command.Parameters.AddWithValue(tiles);
        if (!isStatic)
        {
            command.Parameters.AddWithValue(file.ValidTime);
            command.Parameters.AddWithValue(NpgsqlDbType.TimestampTz,
                file.IntervalSeconds is int seconds ? file.ValidTime.AddSeconds(-seconds) : DBNull.Value);
            command.Parameters.AddWithValue(NpgsqlDbType.TimestampTz,
                file.IntervalSeconds.HasValue ? file.ValidTime : DBNull.Value);
        }

        if (await command.ExecuteNonQueryAsync(ct) != 1)
        {
            throw new InvalidDataException("Field does not match its publishing run or lost ownership.");
        }
    }

    private static async Task RecordOutcomeAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, int runId,
        string fileName, long size, string status, string? error, string? digest, CancellationToken ct)
    {
        await using var upsert = new NpgsqlCommand(UpsertFileSql, connection, transaction);
        upsert.Parameters.AddWithValue(runId);
        upsert.Parameters.AddWithValue(fileName);
        upsert.Parameters.AddWithValue(size);
        upsert.Parameters.AddWithValue(status);
        upsert.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)error ?? DBNull.Value);
        upsert.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)digest ?? DBNull.Value);
        await upsert.ExecuteNonQueryAsync(ct);
    }
}
