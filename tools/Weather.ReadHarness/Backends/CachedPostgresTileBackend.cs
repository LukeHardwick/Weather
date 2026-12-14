using Microsoft.Extensions.Caching.Hybrid;
using Npgsql;
using NpgsqlTypes;
using Weather.Core;

namespace Weather.ReadHarness.Backends;

/// <summary>
/// <see cref="HybridCache"/>-backed 32x32 tile reader keyed by <c>(coverage_id, parameter_id, valid_time, tile_y, tile_x)</c>.
/// Checks catalogue valid times before caching so missing timestamps are never negatively cached.
/// </summary>
public sealed class CachedPostgresTileBackend(NpgsqlDataSource dataSource, Catalogue catalogue, HybridCache cache) : IReadBackend
{
    private TileScheme Scheme => catalogue.Layout.Scheme;
    private short CoverageId => catalogue.Layout.Coverage.Id;

    public string Name => "tiles-cached";

    public async Task<Series> ReadSeriesAsync(SeriesQuery query, CancellationToken ct)
    {
        var (ty, tx, y, x) = Scheme.Locate(query.Cell.I, query.Cell.J);
        var valueIndex = Scheme.ValueIndex(query.LevelIndex, y, x);
        var validTimes = catalogue.ValidTimes;
        var times = new List<DateTime>(validTimes.Length);
        var values = new List<float>(validTimes.Length);

        for (var i = 0; i < validTimes.Length; i++)
        {
            var vt = validTimes[i];
            if (vt < query.From || vt > query.To)
            {
                continue;
            }

            var raw = await GetTileAsync(query.Parameter, vt, ty, tx, ct);
            if (raw.Length == 0)
            {
                continue;
            }

            times.Add(vt);
            values.Add(TileData.Values(raw)[valueIndex]);
        }

        return new Series([.. times], [.. values]);
    }

    public async Task<Profile?> ReadProfileAsync(ProfileQuery query, CancellationToken ct)
    {
        if (!catalogue.HasValidTime(query.ValidTime))
        {
            return null;
        }

        var (ty, tx, y, x) = Scheme.Locate(query.Cell.I, query.Cell.J);
        var raw = await GetTileAsync(query.Parameter, query.ValidTime, ty, tx, ct);
        if (raw.Length == 0)
        {
            return null;
        }

        var levelCount = query.Parameter.LevelCount;
        var data = TileData.Values(raw);
        var result = new float[levelCount];
        for (var k = 0; k < levelCount; k++)
        {
            result[k] = data[Scheme.ValueIndex(k, y, x)];
        }

        return new Profile(result);
    }

    public async Task<Field?> ReadAreaAsync(AreaQuery query, CancellationToken ct)
    {
        if (!catalogue.HasValidTime(query.ValidTime))
        {
            return null;
        }

        var r = query.Range;
        var (ty0, ty1, tx0, tx1) = Scheme.TileRange(r);
        var levelCells = Scheme.TileHeight * Scheme.TileWidth;
        var levelOffset = query.LevelIndex * levelCells;

        var result = new float[r.Rows * r.Cols];
        Array.Fill(result, float.NaN);
        var found = false;

        for (var ty = (short)ty0; ty <= ty1; ty++)
        {
            for (var tx = (short)tx0; tx <= tx1; tx++)
            {
                var raw = await GetTileAsync(query.Parameter, query.ValidTime, ty, tx, ct);
                if (raw.Length == 0)
                {
                    continue;
                }

                found = true;
                var levelData = TileData.Values(raw).Slice(levelOffset, levelCells);
                Scheme.CopyLevelIntoArea(ty, tx, levelData, r, result);
            }
        }

        return found ? new Field(r, result) : null;
    }

    private ValueTask<byte[]> GetTileAsync(ParameterInfo param, DateTime validTime, short ty, short tx, CancellationToken ct)
    {
        var key = $"t:{CoverageId}:{param.Id}:{validTime.Ticks}:{ty}:{tx}";
        return cache.GetOrCreateAsync(
            key,
            (DataSource: dataSource, CoverageId, ParameterId: param.Id, ValidTime: validTime, TileY: ty, TileX: tx),
            static async (s, token) =>
            {
                await using var cmd = s.DataSource.CreateCommand(
                    "SELECT data FROM tile" +
                    " WHERE coverage_id = $1 AND parameter_id = $2 AND valid_time = $3 AND tile_y = $4 AND tile_x = $5");
                cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = s.CoverageId });
                cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = s.ParameterId });
                cmd.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = s.ValidTime, NpgsqlDbType = NpgsqlDbType.TimestampTz });
                cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = s.TileY });
                cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = s.TileX });
                return await cmd.ExecuteScalarAsync(token) as byte[] ?? [];
            },
            cancellationToken: ct);
    }
}
