using Npgsql;

namespace Weather.Data;

/// <summary>
/// Data-layer operations on the partitioned <c>tile</c> table and ingest bookkeeping that use PostgreSQL
/// features outside EF Core (advisory locks, partition creation, binary COPY transactions, upsert, VACUUM).
/// </summary>
public sealed class TileStore(NpgsqlDataSource dataSource)
{
    private const string UpsertFileSql = """
        INSERT INTO ingested_file (run_id, file_name, size_bytes, status, error, processed_at)
        VALUES ($1, $2, $3, $4, $5, now())
        ON CONFLICT (run_id, file_name) DO UPDATE SET size_bytes = EXCLUDED.size_bytes,
            status = EXCLUDED.status, error = EXCLUDED.error, processed_at = now()
        """;

    public ValueTask<NpgsqlConnection> OpenConnectionAsync(CancellationToken ct = default) =>
        dataSource.OpenConnectionAsync(ct);

    /// <summary>
    /// Acquires a session-scoped PostgreSQL advisory lock. Dispose the returned connection to release it.
    /// </summary>
    public async Task<NpgsqlConnection> AcquireRunLockAsync(string lockKey, CancellationToken ct = default)
    {
        var conn = await dataSource.OpenConnectionAsync(ct);
        try
        {
            await using var cmd = new NpgsqlCommand("SELECT pg_advisory_lock(hashtext($1))", conn);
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

    public async Task EnsureTilePartitionAsync(DateTime referenceTime, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand("SELECT ensure_tile_partition($1)");
        cmd.Parameters.AddWithValue(referenceTime);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task InsertParameterIfMissingAsync(
        short datasetId,
        string code,
        string variableName,
        string? standardName,
        string units,
        string? cellMethods,
        string levelType,
        float[] levels,
        CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand("""
            INSERT INTO parameter (dataset_id, code, variable_name, standard_name, units, cell_methods, level_type, levels)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
            ON CONFLICT (dataset_id, code) DO NOTHING
            """);
        cmd.Parameters.AddWithValue(datasetId);
        cmd.Parameters.AddWithValue(code);
        cmd.Parameters.AddWithValue(variableName);
        cmd.Parameters.AddWithValue((object?)standardName ?? DBNull.Value);
        cmd.Parameters.AddWithValue(units);
        cmd.Parameters.AddWithValue((object?)cellMethods ?? DBNull.Value);
        cmd.Parameters.AddWithValue(levelType);
        cmd.Parameters.AddWithValue(levels);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public static async Task DeleteTilesAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        DateTime referenceTime,
        int runId,
        short parameterId,
        short leadMinutes,
        CancellationToken ct = default)
    {
        await using var del = new NpgsqlCommand(
            "DELETE FROM tile WHERE reference_time = $1 AND run_id = $2 AND parameter_id = $3 AND lead_minutes = $4",
            conn, tx);
        del.Parameters.AddWithValue(referenceTime);
        del.Parameters.AddWithValue(runId);
        del.Parameters.AddWithValue(parameterId);
        del.Parameters.AddWithValue(leadMinutes);
        await del.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Marks a file "ok" in <c>ingested_file</c> and commits the file's tile transaction.
    /// Batches <c>SET LOCAL synchronous_commit = off</c> to avoid per-file WAL fsync stalls; a file lost in a crash
    /// is not marked "ok" and is safely reloaded on the next run.
    /// </summary>
    public static async Task CompleteFileTxAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        int runId,
        string fileName,
        long sizeBytes,
        CancellationToken ct = default)
    {
        await using (var batch = new NpgsqlBatch(conn, tx))
        {
            batch.BatchCommands.Add(new NpgsqlBatchCommand("SET LOCAL synchronous_commit = off"));
            var upsert = new NpgsqlBatchCommand(UpsertFileSql);
            upsert.Parameters.AddWithValue(runId);
            upsert.Parameters.AddWithValue(fileName);
            upsert.Parameters.AddWithValue(sizeBytes);
            upsert.Parameters.AddWithValue("ok");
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
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand($"VACUUM (FREEZE, ANALYZE) {partition}", conn)
        {
            CommandTimeout = 0, // large partitions (e.g. World) can exceed the 300 s default timeout
        };
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
