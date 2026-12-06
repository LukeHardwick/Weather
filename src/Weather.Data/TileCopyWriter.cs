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
        short block,
        TileBatch batch,
        CancellationToken ct = default)
    {
        await using var importer = await conn.BeginBinaryImportAsync(
            $"COPY {table} (reference_time, run_id, parameter_id, block, tile_y, tile_x, lead_minutes, level_count, data) FROM STDIN (FORMAT BINARY)", ct);
        var tiles = batch.Tiles;
        for (var i = 0; i < tiles.Count; i++)
        {
            var t = tiles[i];
            await importer.StartRowAsync(ct);
            await importer.WriteAsync(referenceTime, NpgsqlDbType.TimestampTz, ct);
            await importer.WriteAsync(runId, NpgsqlDbType.Integer, ct);
            await importer.WriteAsync(parameterId, NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(block, NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(checked((short)t.TileY), NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(checked((short)t.TileX), NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(t.LeadMinutes, NpgsqlDbType.Array | NpgsqlDbType.Integer, ct);
            await importer.WriteAsync(checked((short)t.LevelCount), NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(t.Data, NpgsqlDbType.Bytea, ct);
        }

        return await importer.CompleteAsync(ct);
    }
}
