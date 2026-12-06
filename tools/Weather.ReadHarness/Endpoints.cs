using System.Globalization;
using System.Runtime.InteropServices;
using Weather.Core;

namespace Weather.ReadHarness;

/// <summary>
/// Four read patterns, shaped after OGC EDR query types (position, area) so results carry over to a real API later.
/// Every pattern answers as JSON (default) or raw little-endian float32 (<c>format=bin</c>), so the cost of
/// serialising can be told apart from the cost of reading.
/// </summary>
public static class Endpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/backends", (BackendRegistry backends) => backends.Names);

        app.MapGet("/coverage", (Catalogue c) =>
        {
            var r = c.Layout.Range;
            var g = c.Layout.Grid;
            return new { c.Layout.Coverage.Name, MinLat = g.Lat(r.I0), MaxLat = g.Lat(r.I1), MinLon = g.Lon(r.J0), MaxLon = g.Lon(r.J1), r.Rows, r.Cols };
        });

        app.MapGet("/runs", (Catalogue c) => c.Runs.Values.OrderBy(r => r.ReferenceTime));

        app.MapGet("/parameters", (Catalogue c) => c.Parameters.Values.OrderBy(p => p.Code, StringComparer.Ordinal));

        // Point time series: one cell, one level, every lead.
        app.MapGet("/{backend}/runs/{runId:int}/position", async (
            string backend, int runId, string parameter, double lat, double lon, float? level, string? format,
            BackendRegistry backends, Catalogue c, CancellationToken ct) =>
        {
            var resolved = Resolve(backends, c, backend, runId, parameter);
            if (resolved.Error is { } err)
            {
                return err;
            }

            var (b, run, p, _) = resolved;
            if (!c.TryCell(lat, lon, out var cell))
            {
                return Results.BadRequest("Position is outside the stored coverage.");
            }

            if (Catalogue.LevelIndex(p!, level) is not { } k)
            {
                return Results.BadRequest(LevelHelp(p!));
            }

            var s = await b!.ReadSeriesAsync(new SeriesQuery(run!, p!, cell, k), ct);
            return IsBinary(format)
                ? Binary(s.Values)
                : Results.Json(new { Parameter = p!.Code, p.Units, Cell = Describe(c, cell), Level = level, s.LeadMinutes, s.Values });
        });

        // Vertical profile: one cell, one lead, every level.
        app.MapGet("/{backend}/runs/{runId:int}/profile", async (
            string backend, int runId, string parameter, double lat, double lon, int leadMinutes, string? format,
            BackendRegistry backends, Catalogue c, CancellationToken ct) =>
        {
            var resolved = Resolve(backends, c, backend, runId, parameter);
            if (resolved.Error is { } err)
            {
                return err;
            }

            var (b, run, p, _) = resolved;
            if (!c.TryCell(lat, lon, out var cell))
            {
                return Results.BadRequest("Position is outside the stored coverage.");
            }

            var profile = await b!.ReadProfileAsync(new ProfileQuery(run!, p!, cell, leadMinutes), ct);
            if (profile is null)
            {
                return Results.NotFound($"Run {runId} has no lead {leadMinutes} min for {parameter}.");
            }

            return IsBinary(format)
                ? Binary(profile.Values)
                : Results.Json(new { Parameter = p!.Code, p.Units, Cell = Describe(c, cell), LeadMinutes = leadMinutes, p.Levels, profile.Values });
        });

        // 2D field: a box of cells (bbox=minLon,minLat,maxLon,maxLat as in EDR; whole coverage if omitted), one level, one lead.
        app.MapGet("/{backend}/runs/{runId:int}/area", async (
            string backend, int runId, string parameter, int leadMinutes, float? level, string? bbox, string? format,
            BackendRegistry backends, Catalogue c, CancellationToken ct) =>
        {
            var resolved = Resolve(backends, c, backend, runId, parameter);
            if (resolved.Error is { } err)
            {
                return err;
            }

            var (b, run, p, _) = resolved;
            if (Catalogue.LevelIndex(p!, level) is not { } k)
            {
                return Results.BadRequest(LevelHelp(p!));
            }

            BoundingBox? box = null;
            if (bbox is not null)
            {
                if (ParseBbox(bbox) is not { } parsed)
                {
                    return Results.BadRequest("bbox must be minLon,minLat,maxLon,maxLat.");
                }

                box = parsed;
            }

            if (c.RangeFor(box) is not { } range)
            {
                return Results.BadRequest("bbox does not overlap the stored coverage.");
            }

            var field = await b!.ReadAreaAsync(new AreaQuery(run!, p!, range, k, leadMinutes), ct);
            if (field is null)
            {
                return Results.NotFound($"Run {runId} has no lead {leadMinutes} min for {parameter}.");
            }

            var g = c.Layout.Grid;
            return IsBinary(format)
                ? Binary(field.Values, field.Range)
                : Results.Json(new
                {
                    Parameter = p!.Code, p.Units, LeadMinutes = leadMinutes, Level = level,
                    field.Range.Rows, field.Range.Cols,
                    Lat0 = g.Lat(field.Range.I0), Lon0 = g.Lon(field.Range.J0), DLat = g.LatitudeStep, DLon = g.LongitudeStep,
                    field.Values,
                });
        });
    }

    private readonly record struct Resolved(IReadBackend? Backend, RunInfo? Run, ParameterInfo? Parameter, IResult? Error);

    private static Resolved Resolve(BackendRegistry backends, Catalogue c, string backend, int runId, string parameter)
    {
        if (!backends.TryGet(backend, out var b))
        {
            return new(null, null, null, Results.NotFound($"No backend '{backend}'. Known: {string.Join(", ", backends.Names)}."));
        }

        if (!c.Runs.TryGetValue(runId, out var run))
        {
            return new(null, null, null, Results.NotFound($"No complete run {runId} for this coverage."));
        }

        return c.Parameters.TryGetValue(parameter, out var p)
            ? new(b, run, p, null)
            : new(null, null, null, Results.NotFound($"No parameter '{parameter}'."));
    }

    private static object Describe(Catalogue c, Cell cell) =>
        new { cell.I, cell.J, Lat = c.Layout.Grid.Lat(cell.I), Lon = c.Layout.Grid.Lon(cell.J) };

    private static string LevelHelp(ParameterInfo p) =>
        p.Levels.Length <= 1
            ? "This parameter has a single level; omit level."
            : $"level must be one of: {string.Join(", ", p.Levels.Select(l => l.ToString(CultureInfo.InvariantCulture)))}.";

    private static bool IsBinary(string? format) => string.Equals(format, "bin", StringComparison.OrdinalIgnoreCase);

    private static BinaryResult Binary(float[] values, CellRange? range = null)
    {
        TileData.Values([]); // throws on big-endian machines, where the bytes below would be wrong
        var bytes = MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
        return new BinaryResult(bytes, range);
    }

    private static BoundingBox? ParseBbox(string s)
    {
        var parts = s.Split(',');
        if (parts.Length != 4)
        {
            return null;
        }

        var v = new double[4];
        for (var i = 0; i < 4; i++)
        {
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out v[i]) || !double.IsFinite(v[i]))
            {
                return null;
            }
        }

        return new BoundingBox(MinLatitude: v[1], MaxLatitude: v[3], MinLongitude: v[0], MaxLongitude: v[2]);
    }

    /// <summary>Raw little-endian float32; an area also reports its shape in X-Rows / X-Cols.</summary>
    private sealed class BinaryResult(byte[] bytes, CellRange? range) : IResult
    {
        public Task ExecuteAsync(HttpContext http)
        {
            http.Response.ContentType = "application/octet-stream";
            http.Response.Headers["X-Value-Format"] = "float32-le";
            if (range is { } r)
            {
                http.Response.Headers["X-Rows"] = r.Rows.ToString(CultureInfo.InvariantCulture);
                http.Response.Headers["X-Cols"] = r.Cols.ToString(CultureInfo.InvariantCulture);
            }

            http.Response.ContentLength = bytes.Length;
            return http.Response.Body.WriteAsync(bytes).AsTask();
        }
    }
}
