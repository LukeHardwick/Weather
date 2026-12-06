using Npgsql;
using NpgsqlTypes;
using Weather.Core;

namespace Weather.Data;

/// <summary>Bulk-loads tile rows with PostgreSQL binary COPY.</summary>
public static class TileCopyWriter
{
    /// <summary>Streams pooled <see cref="TileBatch"/> tiles directly into PostgreSQL without allocating per-row entity wrappers.</summary>
    public static async Task<ulong> CopyAsync(
        NpgsqlConnection conn,
        string table,
        DateTime referenceTime,
        int runId,
        short parameterId,
        short leadMinutes,
        TileBatch batch,
        CancellationToken ct = default)
    {
        await using var importer = await BeginCopyAsync(conn, table, ct);
        await WriteBatchAsync(importer, referenceTime, runId, parameterId, leadMinutes, batch, ct);
        return await importer.CompleteAsync(ct);
    }

    public static Task<NpgsqlBinaryImporter> BeginCopyAsync(NpgsqlConnection conn, string table, CancellationToken ct = default) =>
        conn.BeginBinaryImportAsync(
            $"COPY {table} (reference_time, run_id, parameter_id, lead_minutes, tile_y, tile_x, level_count, data) FROM STDIN (FORMAT BINARY)", ct);

    public static async Task WriteBatchAsync(
        NpgsqlBinaryImporter importer,
        DateTime referenceTime,
        int runId,
        short parameterId,
        short leadMinutes,
        TileBatch batch,
        CancellationToken ct = default)
    {
        var tiles = batch.Tiles;
        for (var i = 0; i < tiles.Count; i++)
        {
            var t = tiles[i];
            await importer.StartRowAsync(ct);
            await importer.WriteAsync(referenceTime, NpgsqlDbType.TimestampTz, ct);
            await importer.WriteAsync(runId, NpgsqlDbType.Integer, ct);
            await importer.WriteAsync(parameterId, NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(leadMinutes, NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(checked((short)t.TileY), NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(checked((short)t.TileX), NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(checked((short)t.LevelCount), NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(t.Data, NpgsqlDbType.Bytea, ct);
        }
    }
}
