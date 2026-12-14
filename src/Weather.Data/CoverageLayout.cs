using Microsoft.EntityFrameworkCore;
using Weather.Core;

namespace Weather.Data;

/// <summary>Where a coverage sits on its dataset's grid, as stored in the lookup tables.</summary>
public sealed record CoverageLayout(Dataset Dataset, Coverage Coverage, GlobalGrid Grid, TileScheme Scheme, CellRange Range)
{
    public const string DefaultDatasetCode = "global-deterministic-10km";

    public int TilesPerField => Range.Rows / Scheme.TileHeight * (Range.Cols / Scheme.TileWidth);

    public static async Task<CoverageLayout> LoadAsync(WeatherDbContext db, string coverageName, CancellationToken ct)
    {
        var dataset = await db.Datasets.AsNoTracking().Include(d => d.Grid).SingleAsync(d => d.Code == DefaultDatasetCode, ct);
        var schemeRow = await db.TileSchemes.AsNoTracking().SingleAsync(s => s.GridId == dataset.GridId, ct);
        var coverage = await db.Coverages.AsNoTracking().SingleOrDefaultAsync(c => c.DatasetId == dataset.Id && c.Name == coverageName, ct)
            ?? throw new InvalidOperationException($"No coverage named '{coverageName}' for {DefaultDatasetCode}.");
        var g = dataset.Grid;
        var grid = new GlobalGrid(g.Code, g.LongitudeCount, g.LatitudeCount, g.OriginLongitude, g.OriginLatitude, g.LongitudeStep, g.LatitudeStep);
        var scheme = new TileScheme(schemeRow.TileWidth, schemeRow.TileHeight);
        var range = scheme.AlignToTiles(grid.RangeFor(new BoundingBox(coverage.MinLatitude, coverage.MaxLatitude, coverage.MinLongitude, coverage.MaxLongitude)), grid);
        return new CoverageLayout(dataset, coverage, grid, scheme, range);
    }
}
