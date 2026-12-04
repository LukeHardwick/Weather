using Npgsql;
using NpgsqlTypes;
using Weather.Core;

namespace Weather.Data;

/// <summary>Bulk-loads tile rows with PostgreSQL binary COPY.</summary>
public static class TileCopyWriter
{
    public static async Task<ulong> CopyAsync(NpgsqlConnection conn, string table, IEnumerable<TileRow> rows, CancellationToken ct = default)
    {
        await using var importer = await conn.BeginBinaryImportAsync(
            $"COPY {table} (reference_time, run_id, parameter_id, block, tile_y, tile_x, lead_minutes, level_count, data) FROM STDIN (FORMAT BINARY)", ct);
        foreach (var t in rows)
        {
            await importer.StartRowAsync(ct);
            await importer.WriteAsync(t.ReferenceTime, NpgsqlDbType.TimestampTz, ct);
            await importer.WriteAsync(t.RunId, NpgsqlDbType.Integer, ct);
            await importer.WriteAsync(t.ParameterId, NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(t.Block, NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(t.TileY, NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(t.TileX, NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(t.LeadMinutes, NpgsqlDbType.Array | NpgsqlDbType.Integer, ct);
            await importer.WriteAsync(t.LevelCount, NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(t.Data, NpgsqlDbType.Bytea, ct);
        }
        return await importer.CompleteAsync(ct);
    }

    /// <summary>Streams pooled <see cref="TileBatch"/> tiles directly into PostgreSQL without allocating per-row entity wrappers.</summary>
    public static async Task<ulong> CopyAsync(
        NpgsqlConnection conn,
        string table,
        DateTime referenceTime,
        int runId,
        short block,
        IReadOnlyList<(short ParameterId, TileBatch Batch)> batches,
        CancellationToken ct = default)
    {
        await using var importer = await conn.BeginBinaryImportAsync(
            $"COPY {table} (reference_time, run_id, parameter_id, block, tile_y, tile_x, lead_minutes, level_count, data) FROM STDIN (FORMAT BINARY)", ct);
        foreach (var (parameterId, batch) in batches)
        {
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
        }
        return await importer.CompleteAsync(ct);
    }

    public static async Task<ulong> CopyValuesAsync(NpgsqlConnection conn, IEnumerable<BenchValue> rows, CancellationToken ct = default)
    {
        await using var importer = await conn.BeginBinaryImportAsync(
            "COPY bench_value (run_id, parameter_id, lead_hour, cell_i, cell_j, value) FROM STDIN (FORMAT BINARY)", ct);
        foreach (var v in rows)
        {
            await importer.StartRowAsync(ct);
            await importer.WriteAsync(v.RunId, NpgsqlDbType.Integer, ct);
            await importer.WriteAsync(v.ParameterId, NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(v.LeadHour, NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(v.CellI, NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(v.CellJ, NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(v.Value, NpgsqlDbType.Real, ct);
        }
        return await importer.CompleteAsync(ct);
    }

    public static async Task<ulong> CopyPointsAsync(NpgsqlConnection conn, IEnumerable<BenchPoint> rows, CancellationToken ct = default)
    {
        await using var importer = await conn.BeginBinaryImportAsync(
            "COPY bench_point (latitude_id, longitude_id, valid_time, wind_speed, wind_direction) FROM STDIN (FORMAT BINARY)", ct);
        foreach (var p in rows)
        {
            await importer.StartRowAsync(ct);
            await importer.WriteAsync(p.LatitudeId, NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(p.LongitudeId, NpgsqlDbType.Smallint, ct);
            await importer.WriteAsync(p.ValidTime, NpgsqlDbType.TimestampTz, ct);
            await importer.WriteAsync(p.WindSpeed, NpgsqlDbType.Real, ct);
            await importer.WriteAsync(p.WindDirection, NpgsqlDbType.Real, ct);
        }
        return await importer.CompleteAsync(ct);
    }
}
