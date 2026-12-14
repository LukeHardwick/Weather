using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;
using Weather.Core;

namespace Weather.Data;

/// <summary>
/// Data-layer operations on the partitioned <c>tile</c> table, <c>static_tile</c>, and ingest bookkeeping
/// that use PostgreSQL features outside EF Core (advisory locks, partition creation, binary COPY transactions,
/// newer-run-wins checks, upsert, VACUUM).
/// </summary>
public sealed partial class TileStore(NpgsqlDataSource dataSource)
{
    private const int RunLockNamespace = 1;

    private const string UpsertFileSql = """
        INSERT INTO ingested_file (run_id, file_name, size_bytes, status, error, processed_at)
        VALUES ($1, $2, $3, $4, $5, now())
        ON CONFLICT (run_id, file_name) DO UPDATE SET size_bytes = EXCLUDED.size_bytes,
            status = EXCLUDED.status, error = EXCLUDED.error, processed_at = now()
        """;

    private const string InsertParameterSql = """
        INSERT INTO parameter (dataset_id, code, variable_name, standard_name, units, cell_methods, level_type, levels)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
        ON CONFLICT (dataset_id, code) DO NOTHING
        """;

    [GeneratedRegex(@"^tile_\d{8}$")]
    private static partial Regex PartitionNamePattern();

    public ValueTask<NpgsqlConnection> OpenConnectionAsync(CancellationToken ct = default) =>
        dataSource.OpenConnectionAsync(ct);

    /// <summary>
    /// Acquires a session-scoped PostgreSQL advisory lock in the run-ingest lock namespace.
    /// Dispose the returned connection to release it.
    /// </summary>
    public async Task<NpgsqlConnection> AcquireRunLockAsync(string lockKey, CancellationToken ct = default)
    {
        var conn = await dataSource.OpenConnectionAsync(ct);
        try
        {
            await using var cmd = new NpgsqlCommand("SELECT pg_advisory_lock($1, hashtext($2))", conn);
            cmd.Parameters.AddWithValue(RunLockNamespace);
            cmd.Parameters.AddWithValue(lockKey);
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
        IReadOnlyList<(string Code, FieldInfo Info)> parameters,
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
            cmd.Parameters.AddWithValue(info.LevelType.ToDbName());
            cmd.Parameters.AddWithValue(info.Levels);
            batch.BatchCommands.Add(cmd);
        }

        await batch.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Returns the <c>reference_time</c> of any existing tiles for <c>(coverageId, parameterId, validTime)</c>,
    /// or <c>null</c> if none are stored yet. Uses the leading PK prefix for a single index probe.
    /// </summary>
    public static async Task<DateTime?> GetTileReferenceTimeAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        short coverageId,
        short parameterId,
        DateTime validTime,
        CancellationToken ct = default)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT reference_time FROM tile WHERE coverage_id = $1 AND parameter_id = $2 AND valid_time = $3 LIMIT 1",
            conn, tx);
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = coverageId });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = parameterId });
        cmd.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = validTime, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        var result = await cmd.ExecuteScalarAsync(ct);
        return result is DateTime dt ? dt.ToUniversalTime() : null;
    }

    public static async Task DeleteTilesAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        short coverageId,
        short parameterId,
        DateTime validTime,
        CancellationToken ct = default)
    {
        await using var del = new NpgsqlCommand(
            "DELETE FROM tile WHERE coverage_id = $1 AND parameter_id = $2 AND valid_time = $3",
            conn, tx);
        del.Parameters.Add(new NpgsqlParameter<short> { TypedValue = coverageId });
        del.Parameters.Add(new NpgsqlParameter<short> { TypedValue = parameterId });
        del.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = validTime, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        await del.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Returns the <c>reference_time</c> of any existing static tiles for <c>(coverageId, parameterId)</c>,
    /// or <c>null</c> if none are stored yet.
    /// </summary>
    public static async Task<DateTime?> GetStaticTileReferenceTimeAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        short coverageId,
        short parameterId,
        CancellationToken ct = default)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT reference_time FROM static_tile WHERE coverage_id = $1 AND parameter_id = $2 LIMIT 1",
            conn, tx);
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = coverageId });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = parameterId });
        var result = await cmd.ExecuteScalarAsync(ct);
        return result is DateTime dt ? dt.ToUniversalTime() : null;
    }

    public static async Task DeleteStaticTilesAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        short coverageId,
        short parameterId,
        CancellationToken ct = default)
    {
        await using var del = new NpgsqlCommand(
            "DELETE FROM static_tile WHERE coverage_id = $1 AND parameter_id = $2",
            conn, tx);
        del.Parameters.Add(new NpgsqlParameter<short> { TypedValue = coverageId });
        del.Parameters.Add(new NpgsqlParameter<short> { TypedValue = parameterId });
        await del.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Marks a file in <c>ingested_file</c> (default <c>"ok"</c>, or <c>"superseded"</c> when a newer run
    /// already owns the slot) and commits the file's transaction.
    /// Batches <c>SET LOCAL synchronous_commit = off</c> to avoid per-file WAL fsync stalls; a file lost in a crash
    /// is not marked complete and is safely reloaded on the next run.
    /// </summary>
    public static async Task CompleteFileTxAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        int runId,
        string fileName,
        long sizeBytes,
        string status = "ok",
        CancellationToken ct = default)
    {
        await using (var batch = new NpgsqlBatch(conn, tx))
        {
            batch.BatchCommands.Add(new NpgsqlBatchCommand("SET LOCAL synchronous_commit = off"));
            var upsert = new NpgsqlBatchCommand(UpsertFileSql);
            upsert.Parameters.AddWithValue(runId);
            upsert.Parameters.AddWithValue(fileName);
            upsert.Parameters.AddWithValue(sizeBytes);
            upsert.Parameters.AddWithValue(status);
            upsert.Parameters.AddWithValue(DBNull.Value);
            batch.BatchCommands.Add(upsert);
            await batch.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    public async Task RecordFileFailureAsync(int runId, string fileName, long sizeBytes, string error)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(UpsertFileSql, conn);
        cmd.Parameters.AddWithValue(runId);
        cmd.Parameters.AddWithValue(fileName);
        cmd.Parameters.AddWithValue(sizeBytes);
        cmd.Parameters.AddWithValue("failed");
        cmd.Parameters.AddWithValue(error);
        await cmd.ExecuteNonQueryAsync(CancellationToken.None);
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
}
