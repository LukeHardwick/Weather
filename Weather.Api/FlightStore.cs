using Microsoft.EntityFrameworkCore;
using Weather.Core;
using Weather.Data;

namespace Weather.Api;

internal sealed class FlightStore(IDbContextFactory<WeatherDbContext> factory) : IFlightStore
{
    private static readonly string[] Codes = ["temperature_on_pressure_levels", "relative_humidity_on_pressure_levels",
        "wind_speed_on_pressure_levels", "wind_direction_on_pressure_levels"];

    public async Task<PublishedHour[]> GetHoursAsync(DateTime first, CancellationToken ct)
    {
        // One snapshot for both hours, even when every tile hits the cache.
        await using var db = await factory.CreateDbContextAsync(ct);
        var second = first.AddHours(1);
        var coverageIds = db.Coverages
            .Where(c => c.Dataset.Code == CoverageLayout.DefaultDatasetCode && c.Name == "MissionLand")
            .Select(c => c.Id);

        var rows = await db.FieldAvailability
            .Where(a => coverageIds.Contains(a.CoverageId) && Codes.Contains(a.Parameter.Code)
                && (a.ValidTime == first || a.ValidTime == second))
            .OrderBy(a => a.ValidTime).ThenBy(a => a.ParameterId)
            .Select(a => new
            {
                a.CoverageId, a.ValidTime,
                Field = new Field(a.ParameterId, a.Parameter.Code, a.Parameter.Units, a.ReferenceTime,
                    a.SourceSha256, a.LevelCount, Array.IndexOf(a.Parameter.Levels, 25000f),
                    Array.IndexOf(a.Parameter.Levels, 30000f))
            }).ToArrayAsync(ct);

        if (rows.Length != Codes.Length * 2 || rows.Any(r => r.Field.Index250 < 0 || r.Field.Index300 < 0))
        {
            return [];
        }

        return rows.GroupBy(r => r.ValidTime)
            .Select(g => new PublishedHour(rows[0].CoverageId, g.Key, g.Select(r => r.Field).ToArray())).ToArray();
    }

    public async ValueTask<FlightTile> LoadAsync(PublishedHour hour, int y, int x, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var ids = hour.Fields.Select(f => f.Id).ToArray();
        var rows = await db.Tiles
            .Where(t => t.CoverageId == hour.CoverageId && t.ValidTime == hour.ValidTime
                && ids.Contains(t.ParameterId) && t.TileY == y && t.TileX == x
                && t.ReferenceTime == t.Availability.ReferenceTime)
            .OrderBy(t => t.ParameterId)
            .Select(t => new { t.ParameterId, t.ReferenceTime, t.Availability.SourceSha256, t.LevelCount, t.Data })
            .ToArrayAsync(ct);

        if (rows.Length != hour.Fields.Length)
        {
            throw new PublicationChangedException();
        }

        var levels = new float[rows.Length * 2][];
        for (var i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            var field = hour.Fields[i];
            if (row.ParameterId != field.Id || row.ReferenceTime != field.ReferenceTime
                || row.SourceSha256 != field.Digest || row.LevelCount != field.LevelCount)
            {
                throw new PublicationChangedException();
            }

            var codec = new TileCodec(row.LevelCount, row.Data);
            codec.DecodeLevel(field.Index250, levels[2 * i] = new float[TileScheme.Cells]);
            codec.DecodeLevel(field.Index300, levels[2 * i + 1] = new float[TileScheme.Cells]);
        }

        return new(levels);
    }
}
