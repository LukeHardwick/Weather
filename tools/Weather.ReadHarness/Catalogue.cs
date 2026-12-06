using Microsoft.EntityFrameworkCore;
using Weather.Core;
using Weather.Data;
using Weather.Ingest;

namespace Weather.ReadHarness;

public sealed record ParameterInfo(short Id, string Code, string Units, string LevelType, float[] Levels)
{
    /// <summary>Single-level parameters have no levels listed but one value per cell.</summary>
    public int LevelCount => Math.Max(1, Levels.Length);
}

public sealed record RunInfo(int Id, DateTime ReferenceTime, int MaxLeadHours, short[] LeadMinutes);

/// <summary>
/// Metadata every backend shares, read once from PostgreSQL at start-up: the coverage's place on the grid,
/// the parameters and the complete runs. Values never come from here.
/// </summary>
public sealed class Catalogue(CoverageLayout layout, IReadOnlyDictionary<string, ParameterInfo> parameters, IReadOnlyDictionary<int, RunInfo> runs)
{
    public CoverageLayout Layout { get; } = layout;
    public IReadOnlyDictionary<string, ParameterInfo> Parameters { get; } = parameters;
    public IReadOnlyDictionary<int, RunInfo> Runs { get; } = runs;

    public static async Task<Catalogue> LoadAsync(WeatherDbContext db, string coverageName, CancellationToken ct)
    {
        var layout = await CoverageLayout.LoadAsync(db, coverageName, ct);
        var parameters = await db.Parameters.AsNoTracking()
            .Where(p => p.DatasetId == layout.Dataset.Id)
            .Select(p => new ParameterInfo(p.Id, p.Code, p.Units, p.LevelType, p.Levels))
            .ToDictionaryAsync(p => p.Code, StringComparer.Ordinal, ct);
        var rawRuns = await db.ModelRuns.AsNoTracking()
            .Where(r => r.DatasetId == layout.Dataset.Id && r.CoverageId == layout.Coverage.Id && r.Status == "complete")
            .Select(r => new { r.Id, r.ReferenceTime, r.MaxLeadHours })
            .ToListAsync(ct);
        var runs = new Dictionary<int, RunInfo>(rawRuns.Count);
        foreach (var r in rawRuns)
        {
            var leads = await db.Tiles.AsNoTracking()
                .Where(t => t.ReferenceTime == r.ReferenceTime && t.RunId == r.Id)
                .Select(t => t.LeadMinutes)
                .Distinct()
                .OrderBy(m => m)
                .ToArrayAsync(ct);
            runs[r.Id] = new RunInfo(r.Id, r.ReferenceTime, r.MaxLeadHours, leads);
        }

        return new Catalogue(layout, parameters, runs);
    }

    /// <summary>The nearest cell centre to a lat/lon, if it lies inside the stored coverage.</summary>
    public bool TryCell(double lat, double lon, out Cell cell)
    {
        if (!double.IsFinite(lat) || !double.IsFinite(lon))
        {
            cell = default;
            return false;
        }

        var (fi, fj) = Layout.Grid.Fractional(lat, lon);
        if (fi is < -0.5 or > double.MaxValue || fi > Layout.Grid.LatitudeCount - 0.5)
        {
            cell = default;
            return false;
        }

        var i = Math.Clamp((int)Math.Round(fi), 0, Layout.Grid.LatitudeCount - 1);
        var j = Math.Clamp((int)Math.Round(fj), 0, Layout.Grid.LongitudeCount - 1);
        cell = new Cell(i, j);
        var r = Layout.Range;
        return cell.I >= r.I0 && cell.I <= r.I1 && cell.J >= r.J0 && cell.J <= r.J1;
    }

    /// <summary>The stored cells inside a lat/lon box (the whole coverage when box is null); null if they don't overlap.</summary>
    public CellRange? RangeFor(BoundingBox? box)
    {
        var r = Layout.Range;
        if (box is null)
        {
            return r;
        }

        var b = Layout.Grid.RangeFor(box.Value);
        var clipped = new CellRange(Math.Max(r.I0, b.I0), Math.Min(r.I1, b.I1), Math.Max(r.J0, b.J0), Math.Min(r.J1, b.J1));
        return clipped.I0 <= clipped.I1 && clipped.J0 <= clipped.J1 ? clipped : null;
    }

    /// <summary>Index of a level value (e.g. 85000 Pa) in the parameter's levels; null level means the only level.</summary>
    public static int? LevelIndex(ParameterInfo p, float? level)
    {
        if (level is null)
        {
            return p.Levels.Length <= 1 ? 0 : null;
        }

        var k = Array.IndexOf(p.Levels, level.Value);
        return k >= 0 ? k : null;
    }
}
