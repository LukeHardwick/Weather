using Microsoft.EntityFrameworkCore;
using Weather.Core;

namespace Weather.Data;

/// <summary>Where a coverage sits on its dataset's grid, as stored in the lookup tables.</summary>
public sealed record CoverageLayout(Dataset Dataset, Coverage Coverage, CellRange Range)
{
    public const string DefaultDatasetCode = "global-deterministic-10km";

    public int TilesPerField => Range.Rows / TileScheme.TileHeight * (Range.Cols / TileScheme.TileWidth);

    public static async Task<CoverageLayout> LoadAsync(WeatherDbContext db, string coverageName, CancellationToken ct)
    {
        var dataset = await db.Datasets.AsNoTracking().Include(d => d.Grid).SingleAsync(d => d.Code == DefaultDatasetCode, ct);
        var storedScheme = await db.TileSchemes.AsNoTracking().SingleAsync(s => s.GridId == dataset.GridId, ct);
        var coverage = await db.Coverages.AsNoTracking().SingleOrDefaultAsync(c => c.DatasetId == dataset.Id && c.Name == coverageName, ct)
            ?? throw new InvalidOperationException($"No coverage named '{coverageName}' for {DefaultDatasetCode}.");
        var storedGrid = dataset.Grid;
        if (storedGrid.Code != GlobalGrid.Code || storedGrid.LongitudeCount != GlobalGrid.LongitudeCount ||
            storedGrid.LatitudeCount != GlobalGrid.LatitudeCount || storedGrid.OriginLatitude != GlobalGrid.OriginLatitude ||
            storedGrid.OriginLongitude != GlobalGrid.OriginLongitude || storedGrid.LatitudeStep != GlobalGrid.LatitudeStep ||
            storedGrid.LongitudeStep != GlobalGrid.LongitudeStep || storedScheme.TileWidth != TileScheme.TileWidth ||
            storedScheme.TileHeight != TileScheme.TileHeight)
        {
            throw new InvalidDataException("Unsupported stored grid or tile scheme.");
        }

        var bounds = new BoundingBox(coverage.MinLatitude, coverage.MaxLatitude, coverage.MinLongitude, coverage.MaxLongitude);
        return new CoverageLayout(dataset, coverage, TileScheme.AlignToTiles(GlobalGrid.RangeFor(bounds)));
    }
}
