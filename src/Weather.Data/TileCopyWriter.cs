using Npgsql;
using NpgsqlTypes;
using Weather.Core;

namespace Weather.Data;

/// <summary>Bulk-loads dynamic and static tile rows with PostgreSQL binary COPY.</summary>
public static class TileCopyWriter
{
    public static Task<NpgsqlBinaryImporter> BeginCopyAsync(NpgsqlConnection conn, bool isStatic, CancellationToken ct)
        => conn.BeginBinaryImportAsync(isStatic
            ? "COPY static_tile (reference_time, coverage_id, parameter_id, tile_y, tile_x, level_count, data) FROM STDIN (FORMAT BINARY)"
            : "COPY tile (valid_time, reference_time, coverage_id, parameter_id, tile_y, tile_x, level_count, data) FROM STDIN (FORMAT BINARY)", ct);

    public static async Task WriteBatchAsync(NpgsqlBinaryImporter importer,
        TileFileWrite file, bool isStatic, TileBatch batch, CancellationToken ct)
    {
        var tiles = batch.Tiles;
        for (var tileIndex = 0; tileIndex < tiles.Count; tileIndex++)
        {
            var tile = tiles[tileIndex];
            await importer.StartRowAsync(ct);
            if (!isStatic)
            {
                await importer.WriteAsync(file.ValidTime, NpgsqlDbType.TimestampTz, ct);
            }

            await importer.WriteAsync(file.ReferenceTime, NpgsqlDbType.TimestampTz, ct);
            await importer.WriteAsync(file.CoverageId, NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(file.ParameterId, NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(checked((short)tile.TileY), NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(checked((short)tile.TileX), NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(checked((short)tile.LevelCount), NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(tile.Data, NpgsqlDbType.Bytea, ct);
        }
    }
}
