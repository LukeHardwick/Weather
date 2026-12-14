using Npgsql;
using NpgsqlTypes;
using Weather.Core;

namespace Weather.Data;

/// <summary>Bulk-loads dynamic and static tile rows with PostgreSQL binary COPY.</summary>
public static class TileCopyWriter
{
    /// <summary>Streams pooled <see cref="TileBatch"/> tiles into the valid-time-keyed <c>tile</c> table.</summary>
    public static async Task<ulong> CopyAsync(
        NpgsqlConnection conn,
        string table,
        DateTime validTime,
        DateTime referenceTime,
        short coverageId,
        short parameterId,
        TileBatch batch,
        CancellationToken ct = default)
    {
        await using var importer = await BeginCopyAsync(conn, table, ct);
        await WriteBatchAsync(importer, validTime, referenceTime, coverageId, parameterId, batch, ct);
        return await importer.CompleteAsync(ct);
    }

    public static Task<NpgsqlBinaryImporter> BeginCopyAsync(NpgsqlConnection conn, string table, CancellationToken ct = default) =>
        conn.BeginBinaryImportAsync(
            $"COPY {table} (valid_time, reference_time, coverage_id, parameter_id, tile_y, tile_x, level_count, data) FROM STDIN (FORMAT BINARY)", ct);

    public static async Task WriteBatchAsync(
        NpgsqlBinaryImporter importer,
        DateTime validTime,
        DateTime referenceTime,
        short coverageId,
        short parameterId,
        TileBatch batch,
        CancellationToken ct = default)
    {
        var tiles = batch.Tiles;
        for (var i = 0; i < tiles.Count; i++)
        {
            var t = tiles[i];
            await importer.StartRowAsync(ct);
            await importer.WriteAsync(validTime, NpgsqlDbType.TimestampTz, ct);
            await importer.WriteAsync(referenceTime, NpgsqlDbType.TimestampTz, ct);
            await importer.WriteAsync(coverageId, NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(parameterId, NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(checked((short)t.TileY), NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(checked((short)t.TileX), NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(checked((short)t.LevelCount), NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(t.Data, NpgsqlDbType.Bytea, ct);
        }
    }

    /// <summary>Streams pooled <see cref="TileBatch"/> tiles into the <c>static_tile</c> table.</summary>
    public static async Task<ulong> CopyStaticAsync(
        NpgsqlConnection conn,
        short coverageId,
        short parameterId,
        DateTime referenceTime,
        TileBatch batch,
        CancellationToken ct = default)
    {
        await using var importer = await BeginStaticCopyAsync(conn, ct);
        await WriteStaticBatchAsync(importer, coverageId, parameterId, referenceTime, batch, ct);
        return await importer.CompleteAsync(ct);
    }

    public static Task<NpgsqlBinaryImporter> BeginStaticCopyAsync(NpgsqlConnection conn, CancellationToken ct = default) =>
        conn.BeginBinaryImportAsync(
            "COPY static_tile (coverage_id, parameter_id, tile_y, tile_x, level_count, reference_time, data) FROM STDIN (FORMAT BINARY)", ct);

    public static async Task WriteStaticBatchAsync(
        NpgsqlBinaryImporter importer,
        short coverageId,
        short parameterId,
        DateTime referenceTime,
        TileBatch batch,
        CancellationToken ct = default)
    {
        var tiles = batch.Tiles;
        for (var i = 0; i < tiles.Count; i++)
        {
            var t = tiles[i];
            await importer.StartRowAsync(ct);
            await importer.WriteAsync(coverageId, NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(parameterId, NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(checked((short)t.TileY), NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(checked((short)t.TileX), NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(checked((short)t.LevelCount), NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(referenceTime, NpgsqlDbType.TimestampTz, ct);
            await importer.WriteAsync(t.Data, NpgsqlDbType.Bytea, ct);
        }
    }
}
