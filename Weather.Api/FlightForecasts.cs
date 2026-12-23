using System.ComponentModel;
using Microsoft.Extensions.Caching.Hybrid;
using Weather.Core;

namespace Weather.Api;

internal readonly record struct GridCell(int Row, int Column)
{
    public static GridCell? At(double latitude, double longitude)
    {
        var bounds = BoundingBox.MissionLand;
        if (!double.IsFinite(latitude) || !double.IsFinite(longitude)
            || latitude < bounds.MinLatitude || latitude > bounds.MaxLatitude
            || longitude < bounds.MinLongitude || longitude > bounds.MaxLongitude)
        {
            return null;
        }

        // The equator and prime meridian are grid lines. On a line, take the cell north or east.
        var row = GlobalGrid.LatitudeCount / 2 + (int)Math.Floor(latitude / GlobalGrid.LatitudeStep);
        var column = GlobalGrid.LongitudeCount / 2 + (int)Math.Floor(longitude / GlobalGrid.LongitudeStep);
        return new GridCell(row, column);
    }
}

internal sealed record Forecast(double CellLatitude, double CellLongitude, List<Reading> Readings);
internal sealed record Reading(string Code, string Units, DateTime ValidTime, DateTime ReferenceTime,
    int PressurePa, float Value);

internal sealed record Field(short Id, string Code, string Units, DateTime ReferenceTime, string Digest,
    int LevelCount, int Index250, int Index300);

internal sealed record PublishedHour(short CoverageId, DateTime ValidTime, Field[] Fields)
{
    // One spatial tile holds all four parameters for this hour. Corrections can keep the same owner.
    public string CacheKey(int y, int x) =>
        $"flight:v1:{CoverageId}:{ValidTime.Ticks}:{y}:{x}:{string.Join(':', Fields.Select(f => $"{f.Id}:{f.ReferenceTime.Ticks}:{f.Digest}"))}";
}

internal interface IFlightStore
{
    Task<PublishedHour[]> GetHoursAsync(DateTime first, CancellationToken ct);
    ValueTask<FlightTile> LoadAsync(PublishedHour hour, int y, int x, CancellationToken ct);
}

// The cache shares a decoded tile across nearby requests. Callers only receive scalar values.
[ImmutableObject(true)]
internal sealed class FlightTile(float[][] levels)
{
    public float this[int level, int cell] => levels[level][cell];
}

internal sealed class FlightForecasts(IFlightStore store, HybridCache cache)
{
    private static readonly HybridCacheEntryOptions Options = new() { LocalCacheExpiration = TimeSpan.FromMinutes(2) };

    public async Task<Forecast?> ReadAsync(GridCell cell, DateTime utc, CancellationToken ct)
    {
        var first = utc.Date.AddHours(utc.Hour);
        var (tileY, tileX, y, x) = TileScheme.Locate(cell.Row, cell.Column);
        var index = TileScheme.ValueIndex(0, y, x);

        // If publication changes during a cache fill, retry both hours from a fresh snapshot.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var hours = await store.GetHoursAsync(first, ct);
            if (hours.Length != 2)
            {
                return null;
            }

            var readings = new List<Reading>(16);
            try
            {
                foreach (var hour in hours)
                {
                    var tile = await cache.GetOrCreateAsync(hour.CacheKey(tileY, tileX),
                        token => store.LoadAsync(hour, tileY, tileX, token), Options, cancellationToken: ct);
                    for (var i = 0; i < hour.Fields.Length; i++)
                    {
                        var field = hour.Fields[i];
                        readings.Add(new(field.Code, field.Units, hour.ValidTime, field.ReferenceTime, 25000, tile[2 * i, index]));
                        readings.Add(new(field.Code, field.Units, hour.ValidTime, field.ReferenceTime, 30000, tile[2 * i + 1, index]));
                    }
                }

                return new(GlobalGrid.Lat(cell.Row), GlobalGrid.Lon(cell.Column), readings);
            }
            catch (PublicationChangedException)
            {
                // HybridCache does not retain a failed fill.
            }
        }

        return null;
    }
}

internal sealed class PublicationChangedException : Exception;
