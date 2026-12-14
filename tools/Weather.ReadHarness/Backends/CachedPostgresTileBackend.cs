using Microsoft.Extensions.Caching.Hybrid;
using Npgsql;
using NpgsqlTypes;
using Weather.Core;

namespace Weather.ReadHarness.Backends;

/// <summary>
/// <see cref="HybridCache"/>-backed 32x32x1 tile reader (L1 in-process byte[] cache with built-in single-flight
/// stampede protection). Prototype for the shared C# reader library (research-rethink.md idea 10).
/// </summary>
public sealed class CachedPostgresTileBackend(NpgsqlDataSource dataSource, Catalogue catalogue, HybridCache cache) : IReadBackend
{
    private TileScheme Scheme => catalogue.Layout.Scheme;

    public string Name => "tiles-cached";

    public async Task<Series> ReadSeriesAsync(SeriesQuery query, CancellationToken ct)
    {
        var (ty, tx, y, x) = Scheme.Locate(query.Cell.I, query.Cell.J);
        var valueIndex = Scheme.ValueIndex(query.LevelIndex, y, x);
        var leadMinutes = query.Run.LeadMinutes;
        var leads = new List<int>(leadMinutes.Length);
        var values = new List<float>(leadMinutes.Length);

        for (var i = 0; i < leadMinutes.Length; i++)
        {
            var lead = leadMinutes[i];
            var raw = await GetTileAsync(query.Run, query.Parameter, lead, ty, tx, ct);
            if (raw.Length == 0)
            {
                continue;
            }

            leads.Add(lead);
            values.Add(TileData.Values(raw)[valueIndex]);
        }

        return new Series([.. leads], [.. values]);
    }

    public async Task<Profile?> ReadProfileAsync(ProfileQuery query, CancellationToken ct)
    {
        if (query.LeadMinutes is < short.MinValue or > short.MaxValue)
        {
            return null;
        }

        var (ty, tx, y, x) = Scheme.Locate(query.Cell.I, query.Cell.J);
        var raw = await GetTileAsync(query.Run, query.Parameter, (short)query.LeadMinutes, ty, tx, ct);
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
        if (query.LeadMinutes is < short.MinValue or > short.MaxValue)
        {
            return null;
        }

        var r = query.Range;
        var lead = (short)query.LeadMinutes;
        var (ty0, ty1, tx0, tx1) = Scheme.TileRange(r);
        var levelCells = Scheme.TileHeight * Scheme.TileWidth;
        var levelOffset = query.LevelIndex * levelCells;

        var result = new float[r.Rows * r.Cols];
        var found = false;

        for (var ty = (short)ty0; ty <= ty1; ty++)
        {
            for (var tx = (short)tx0; tx <= tx1; tx++)
            {
                var raw = await GetTileAsync(query.Run, query.Parameter, lead, ty, tx, ct);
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

    private ValueTask<byte[]> GetTileAsync(RunInfo run, ParameterInfo param, short leadMinutes, short ty, short tx, CancellationToken ct)
    {
        var key = $"t:{run.Id}:{param.Id}:{leadMinutes}:{ty}:{tx}";
        return cache.GetOrCreateAsync(
            key,
            (DataSource: dataSource, run.ReferenceTime, RunId: run.Id, ParameterId: param.Id, LeadMinutes: leadMinutes, TileY: ty, TileX: tx),
            static async (s, token) =>
            {
                await using var cmd = s.DataSource.CreateCommand(
                    "SELECT data FROM tile" +
                    " WHERE reference_time = $1 AND run_id = $2 AND parameter_id = $3 AND lead_minutes = $4 AND tile_y = $5 AND tile_x = $6");
                cmd.Parameters.Add(new NpgsqlParameter<DateTime> { TypedValue = s.ReferenceTime, NpgsqlDbType = NpgsqlDbType.TimestampTz });
                cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = s.RunId });
                cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = s.ParameterId });
                cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = s.LeadMinutes });
                cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = s.TileY });
                cmd.Parameters.Add(new NpgsqlParameter<short> { TypedValue = s.TileX });
                return await cmd.ExecuteScalarAsync(token) as byte[] ?? [];
            },
            cancellationToken: ct);
    }
}
