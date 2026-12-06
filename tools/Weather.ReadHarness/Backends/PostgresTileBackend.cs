using Npgsql;
using NpgsqlTypes;
using Weather.Core;

namespace Weather.ReadHarness.Backends;

/// <summary>
/// 32x32-cell float32 tiles (one lead time per row) in the partitioned <c>tile</c> table, decoded in C#.
/// Uses SQL <c>substring()</c> slicing on single-cell and single-level queries so PostgreSQL only transfers
/// the requested bytes instead of all 37 levels.
/// </summary>
public sealed class PostgresTileBackend(NpgsqlDataSource dataSource, Catalogue catalogue) : IReadBackend
{
    private TileScheme Scheme => catalogue.Layout.Scheme;

    public string Name => "tiles";

    public async Task<Series> ReadSeriesAsync(SeriesQuery query, CancellationToken ct)
    {
        var (ty, tx, y, x) = Locate(query.Cell);
        var byteOffset = Scheme.ValueIndex(query.LevelIndex, y, x) * sizeof(float) + 1; // 1-based for SQL substring
        await using var cmd = dataSource.CreateCommand(
            "SELECT lead_minutes, substring(data FROM $6 FOR 4) FROM tile" +
            " WHERE reference_time = $1 AND run_id = $2 AND parameter_id = $3 AND tile_y = $4 AND tile_x = $5" +
            " ORDER BY lead_minutes");
        AddKey(cmd, query.Run, query.Parameter);
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = ty });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = tx });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = byteOffset });

        var leads = new List<int>();
        var values = new List<float>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            leads.Add(reader.GetInt16(0));
            values.Add(TileData.Values(reader.GetFieldValue<byte[]>(1))[0]);
        }

        return new Series([.. leads], [.. values]);
    }

    public async Task<Profile?> ReadProfileAsync(ProfileQuery query, CancellationToken ct)
    {
        var (ty, tx, y, x) = Locate(query.Cell);
        await using var cmd = dataSource.CreateCommand(
            "SELECT level_count, data FROM tile" +
            " WHERE reference_time = $1 AND run_id = $2 AND parameter_id = $3 AND lead_minutes = $4 AND tile_y = $5 AND tile_x = $6");
        AddKey(cmd, query.Run, query.Parameter);
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = checked((short)query.LeadMinutes) });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = ty });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = tx });

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        var levelCount = reader.GetInt16(0);
        var data = TileData.Values(reader.GetFieldValue<byte[]>(1));
        var result = new float[levelCount];
        for (var k = 0; k < levelCount; k++)
        {
            result[k] = data[Scheme.ValueIndex(k, y, x)];
        }

        return new Profile(result);
    }

    public async Task<Field?> ReadAreaAsync(AreaQuery query, CancellationToken ct)
    {
        var r = query.Range;
        var levelBytes = Scheme.TileWidth * Scheme.TileHeight * sizeof(float);
        var byteOffset = query.LevelIndex * levelBytes + 1; // 1-based for SQL substring
        await using var cmd = dataSource.CreateCommand(
            "SELECT tile_y, tile_x, substring(data FROM $9 FOR $10) FROM tile" +
            " WHERE reference_time = $1 AND run_id = $2 AND parameter_id = $3 AND lead_minutes = $4" +
            " AND tile_y BETWEEN $5 AND $6 AND tile_x BETWEEN $7 AND $8");
        AddKey(cmd, query.Run, query.Parameter);
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = checked((short)query.LeadMinutes) });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)(r.I0 / Scheme.TileHeight) });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)(r.I1 / Scheme.TileHeight) });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)(r.J0 / Scheme.TileWidth) });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)(r.J1 / Scheme.TileWidth) });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = byteOffset });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = levelBytes });

        var result = new float[r.Rows * r.Cols];
        var found = false;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            found = true;
            var i0 = reader.GetInt16(0) * Scheme.TileHeight;
            var j0 = reader.GetInt16(1) * Scheme.TileWidth;
            var data = TileData.Values(reader.GetFieldValue<byte[]>(2));
            for (var y = Math.Max(0, r.I0 - i0); y < Scheme.TileHeight && i0 + y <= r.I1; y++)
            {
                var src = y * Scheme.TileWidth;
                for (var x = Math.Max(0, r.J0 - j0); x < Scheme.TileWidth && j0 + x <= r.J1; x++)
                {
                    result[(i0 + y - r.I0) * r.Cols + (j0 + x - r.J0)] = data[src + x];
                }
            }
        }

        return found ? new Field(r, result) : null;
    }

    private (short TileY, short TileX, int Y, int X) Locate(Cell c) =>
        ((short)(c.I / Scheme.TileHeight), (short)(c.J / Scheme.TileWidth), c.I % Scheme.TileHeight, c.J % Scheme.TileWidth);

    private static void AddKey(NpgsqlCommand cmd, RunInfo run, ParameterInfo p)
    {
        cmd.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = run.ReferenceTime, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = run.Id });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = p.Id });
    }
}
