using System.Buffers;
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
            "SELECT lead_minutes, substring(data FROM $7 FOR 4) FROM tile" +
            " WHERE reference_time = $1 AND run_id = $2 AND parameter_id = $3" +
            " AND lead_minutes = ANY($4) AND tile_y = $5 AND tile_x = $6" +
            " ORDER BY lead_minutes");
        AddKey(cmd, query.Run, query.Parameter);
        cmd.Parameters.Add(new NpgsqlParameter<short[]> { TypedValue = query.Run.LeadMinutes });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = ty });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = tx });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = byteOffset });

        var capacity = query.Run.LeadMinutes.Length;
        var leads = new List<int>(capacity);
        var values = new List<float>(capacity);
        var cellBytes = new byte[sizeof(float)];
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            leads.Add(reader.GetInt16(0));
            if (reader.GetBytes(1, 0, cellBytes, 0, sizeof(float)) != sizeof(float))
            {
                throw new InvalidDataException($"Truncated tile slice for parameter {query.Parameter.Code} lead {leads[^1]}.");
            }

            values.Add(TileData.Values(cellBytes)[0]);
        }

        return new Series([.. leads], [.. values]);
    }

    public async Task<Profile?> ReadProfileAsync(ProfileQuery query, CancellationToken ct)
    {
        if (query.LeadMinutes is < short.MinValue or > short.MaxValue)
        {
            return null;
        }

        var (ty, tx, y, x) = Locate(query.Cell);
        await using var cmd = dataSource.CreateCommand(
            "SELECT level_count, data FROM tile" +
            " WHERE reference_time = $1 AND run_id = $2 AND parameter_id = $3 AND lead_minutes = $4 AND tile_y = $5 AND tile_x = $6");
        AddKey(cmd, query.Run, query.Parameter);
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)query.LeadMinutes });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = ty });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = tx });

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        var levelCount = reader.GetInt16(0);
        var byteLength = levelCount * Scheme.TileWidth * Scheme.TileHeight * sizeof(float);
        var buffer = ArrayPool<byte>.Shared.Rent(byteLength);
        try
        {
            var read = (int)reader.GetBytes(1, 0, buffer, 0, byteLength);
            var data = TileData.Values(buffer.AsSpan(0, read));
            var result = new float[levelCount];
            for (var k = 0; k < levelCount; k++)
            {
                result[k] = data[Scheme.ValueIndex(k, y, x)];
            }

            return new Profile(result);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async Task<Field?> ReadAreaAsync(AreaQuery query, CancellationToken ct)
    {
        if (query.LeadMinutes is < short.MinValue or > short.MaxValue)
        {
            return null;
        }

        var r = query.Range;
        var levelBytes = Scheme.TileWidth * Scheme.TileHeight * sizeof(float);
        var byteOffset = query.LevelIndex * levelBytes + 1; // 1-based for SQL substring
        await using var cmd = dataSource.CreateCommand(
            "SELECT tile_y, tile_x, substring(data FROM $9 FOR $10) FROM tile" +
            " WHERE reference_time = $1 AND run_id = $2 AND parameter_id = $3 AND lead_minutes = $4" +
            " AND tile_y BETWEEN $5 AND $6 AND tile_x BETWEEN $7 AND $8");
        AddKey(cmd, query.Run, query.Parameter);
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)query.LeadMinutes });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)(r.I0 / Scheme.TileHeight) });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)(r.I1 / Scheme.TileHeight) });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)(r.J0 / Scheme.TileWidth) });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)(r.J1 / Scheme.TileWidth) });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = byteOffset });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = levelBytes });

        var result = new float[r.Rows * r.Cols];
        var found = false;
        var buffer = new byte[levelBytes];
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            found = true;
            var i0 = reader.GetInt16(0) * Scheme.TileHeight;
            var j0 = reader.GetInt16(1) * Scheme.TileWidth;
            var read = (int)reader.GetBytes(2, 0, buffer, 0, levelBytes);
            var data = TileData.Values(buffer.AsSpan(0, read));
            var xStart = Math.Max(0, r.J0 - j0);
            var xCount = Math.Min(Scheme.TileWidth, r.J1 - j0 + 1) - xStart;
            var dstCol = j0 + xStart - r.J0;
            for (var y = Math.Max(0, r.I0 - i0); y < Scheme.TileHeight && i0 + y <= r.I1; y++)
            {
                data.Slice(y * Scheme.TileWidth + xStart, xCount)
                    .CopyTo(result.AsSpan((i0 + y - r.I0) * r.Cols + dstCol, xCount));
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
