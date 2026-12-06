using Npgsql;
using NpgsqlTypes;
using Weather.Core;

namespace Weather.ReadHarness.Backends;

/// <summary>
/// Today's design (v0.1.0): 16x16-cell float32 tiles in the partitioned <c>tile</c> table, decoded in C#.
/// Written the way an API author would naturally write it: fetch whole tiles, slice in memory.
/// </summary>
public sealed class PostgresTileBackend(NpgsqlDataSource dataSource, Catalogue catalogue) : IReadBackend
{
    private const string Columns = "SELECT block, tile_y, tile_x, lead_minutes, level_count, data FROM tile";

    private TileScheme Scheme => catalogue.Layout.Scheme;

    public string Name => "tiles";

    public async Task<Series> ReadSeriesAsync(SeriesQuery query, CancellationToken ct)
    {
        var (ty, tx, y, x) = Locate(query.Cell);
        await using var cmd = dataSource.CreateCommand(
            Columns + " WHERE reference_time = $1 AND run_id = $2 AND parameter_id = $3 AND tile_y = $4 AND tile_x = $5 ORDER BY block");
        AddKey(cmd, query.Run, query.Parameter);
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = ty });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = tx });

        var leads = new List<int>();
        var values = new List<float>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var tileLeads = reader.GetFieldValue<int[]>(3);
            var levelCount = reader.GetInt16(4);
            var data = TileData.Values(reader.GetFieldValue<byte[]>(5));
            for (var l = 0; l < tileLeads.Length; l++)
            {
                leads.Add(tileLeads[l]);
                values.Add(data[Scheme.ValueIndex(l, levelCount, query.LevelIndex, y, x)]);
            }
        }

        return new Series([.. leads], [.. values]);
    }

    public async Task<Profile?> ReadProfileAsync(ProfileQuery query, CancellationToken ct)
    {
        var (ty, tx, y, x) = Locate(query.Cell);
        await using var cmd = dataSource.CreateCommand(
            Columns + " WHERE reference_time = $1 AND run_id = $2 AND parameter_id = $3 AND block = $4 AND tile_y = $5 AND tile_x = $6");
        AddKey(cmd, query.Run, query.Parameter);
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)Scheme.BlockOf(query.LeadMinutes) });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = ty });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = tx });

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        var l = Array.IndexOf(reader.GetFieldValue<int[]>(3), query.LeadMinutes);
        if (l < 0)
        {
            return null;
        }

        var levelCount = reader.GetInt16(4);
        var data = TileData.Values(reader.GetFieldValue<byte[]>(5));
        var result = new float[levelCount];
        for (var k = 0; k < levelCount; k++)
        {
            result[k] = data[Scheme.ValueIndex(l, levelCount, k, y, x)];
        }

        return new Profile(result);
    }

    public async Task<Field?> ReadAreaAsync(AreaQuery query, CancellationToken ct)
    {
        var r = query.Range;
        await using var cmd = dataSource.CreateCommand(
            Columns + " WHERE reference_time = $1 AND run_id = $2 AND parameter_id = $3 AND block = $4" +
            " AND tile_y BETWEEN $5 AND $6 AND tile_x BETWEEN $7 AND $8");
        AddKey(cmd, query.Run, query.Parameter);
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)Scheme.BlockOf(query.LeadMinutes) });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)(r.I0 / Scheme.TileHeight) });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)(r.I1 / Scheme.TileHeight) });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)(r.J0 / Scheme.TileWidth) });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)(r.J1 / Scheme.TileWidth) });

        var result = new float[r.Rows * r.Cols];
        var found = false;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var l = Array.IndexOf(reader.GetFieldValue<int[]>(3), query.LeadMinutes);
            if (l < 0)
            {
                continue;
            }

            found = true;
            var i0 = reader.GetInt16(1) * Scheme.TileHeight;
            var j0 = reader.GetInt16(2) * Scheme.TileWidth;
            var levelCount = reader.GetInt16(4);
            var data = TileData.Values(reader.GetFieldValue<byte[]>(5));
            for (var y = Math.Max(0, r.I0 - i0); y < Scheme.TileHeight && i0 + y <= r.I1; y++)
            {
                var src = Scheme.ValueIndex(l, levelCount, query.LevelIndex, y, 0);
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
