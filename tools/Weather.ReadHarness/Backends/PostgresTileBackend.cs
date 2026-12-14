using System.Buffers;
using Npgsql;
using NpgsqlTypes;
using Weather.Core;

namespace Weather.ReadHarness.Backends;

/// <summary>
/// 32x32-cell float32 tiles keyed by <c>(coverage_id, parameter_id, valid_time, tile_y, tile_x)</c>, decoded in C#.
/// Uses SQL <c>substring()</c> slicing on single-cell and single-level queries so PostgreSQL only transfers
/// the requested bytes instead of all 37 levels.
/// </summary>
public sealed class PostgresTileBackend(NpgsqlDataSource dataSource, Catalogue catalogue) : IReadBackend
{
    private TileScheme Scheme => catalogue.Layout.Scheme;
    private short CoverageId => catalogue.Layout.Coverage.Id;

    public string Name => "tiles";

    public async Task<Series> ReadSeriesAsync(SeriesQuery query, CancellationToken ct)
    {
        var (ty, tx, y, x) = Scheme.Locate(query.Cell.I, query.Cell.J);
        var byteOffset = Scheme.ValueIndex(query.LevelIndex, y, x) * sizeof(float) + 1; // 1-based for SQL substring
        await using var cmd = dataSource.CreateCommand(
            "SELECT valid_time, substring(data FROM $7 FOR 4) FROM tile" +
            " WHERE coverage_id = $1 AND parameter_id = $2" +
            " AND valid_time BETWEEN $3 AND $4 AND tile_y = $5 AND tile_x = $6" +
            " ORDER BY valid_time");
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = CoverageId });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = query.Parameter.Id });
        cmd.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = query.From, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        cmd.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = query.To, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = ty });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = tx });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = byteOffset });

        var capacity = catalogue.ValidTimes.Length;
        var times = new List<DateTime>(capacity);
        var values = new List<float>(capacity);
        var cellBytes = new byte[sizeof(float)];
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            times.Add(reader.GetDateTime(0).ToUniversalTime());
            if (reader.GetBytes(1, 0, cellBytes, 0, sizeof(float)) != sizeof(float))
            {
                throw new InvalidDataException($"Truncated tile slice for parameter {query.Parameter.Code} at {times[^1]:O}.");
            }

            values.Add(TileData.Values(cellBytes)[0]);
        }

        return new Series([.. times], [.. values]);
    }

    public async Task<Profile?> ReadProfileAsync(ProfileQuery query, CancellationToken ct)
    {
        var (ty, tx, y, x) = Scheme.Locate(query.Cell.I, query.Cell.J);
        await using var cmd = dataSource.CreateCommand(
            "SELECT level_count, data FROM tile" +
            " WHERE coverage_id = $1 AND parameter_id = $2 AND valid_time = $3 AND tile_y = $4 AND tile_x = $5");
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = CoverageId });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = query.Parameter.Id });
        cmd.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = query.ValidTime, NpgsqlDbType = NpgsqlDbType.TimestampTz });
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
        var r = query.Range;
        var levelBytes = Scheme.TileWidth * Scheme.TileHeight * sizeof(float);
        var byteOffset = query.LevelIndex * levelBytes + 1; // 1-based for SQL substring
        await using var cmd = dataSource.CreateCommand(
            "SELECT tile_y, tile_x, substring(data FROM $8 FOR $9) FROM tile" +
            " WHERE coverage_id = $1 AND parameter_id = $2 AND valid_time = $3" +
            " AND tile_y BETWEEN $4 AND $5 AND tile_x BETWEEN $6 AND $7");
        var (ty0, ty1, tx0, tx1) = Scheme.TileRange(r);
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = CoverageId });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = query.Parameter.Id });
        cmd.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = query.ValidTime, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)ty0 });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)ty1 });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)tx0 });
        cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)tx1 });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = byteOffset });
        cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = levelBytes });

        var result = new float[r.Rows * r.Cols];
        Array.Fill(result, float.NaN);
        var found = false;
        var buffer = new byte[levelBytes];
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            found = true;
            var tileY = reader.GetInt16(0);
            var tileX = reader.GetInt16(1);
            var read = (int)reader.GetBytes(2, 0, buffer, 0, levelBytes);
            var data = TileData.Values(buffer.AsSpan(0, read));
            Scheme.CopyLevelIntoArea(tileY, tileX, data, r, result);
        }

        return found ? new Field(r, result) : null;
    }
}
