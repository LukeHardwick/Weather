namespace Weather.Core;

/// <summary>
/// A regular latitude/longitude grid whose cell centres are at
/// lat = OriginLatitude + i * LatitudeStep (row i) and lon = OriginLongitude + j * LongitudeStep (column j).
/// </summary>
public static class GlobalGrid
{
    public const string Code = "metoffice-global-10km";
    public const int LongitudeCount = 2560;
    public const int LatitudeCount = 1920;
    public const double OriginLongitude = -179.9296875;
    public const double OriginLatitude = -89.953125;
    public const double LongitudeStep = 0.140625;
    public const double LatitudeStep = 0.09375;

    public static double Lat(int i) => OriginLatitude + i * LatitudeStep;
    public static double Lon(int j) => OriginLongitude + j * LongitudeStep;

    /// <summary>Fractional row/column of a lat/lon. Longitude is wrapped into [-180, 180).</summary>
    public static (double I, double J) Fractional(double lat, double lon)
    {
        lon = ((lon + 180.0) % 360.0 + 360.0) % 360.0 - 180.0;
        return ((lat - OriginLatitude) / LatitudeStep, (lon - OriginLongitude) / LongitudeStep);
    }

    /// <summary>Inclusive index range of cell centres inside a lat/lon box (no date-line wrapping).</summary>
    public static CellRange RangeFor(BoundingBox box)
    {
        if (!double.IsFinite(box.MinLatitude) || !double.IsFinite(box.MaxLatitude)
            || !double.IsFinite(box.MinLongitude) || !double.IsFinite(box.MaxLongitude))
        {
            throw new ArgumentOutOfRangeException(nameof(box), "Bounding box coordinates must be finite.");
        }

        var i0 = (int)Math.Ceiling((box.MinLatitude - OriginLatitude) / LatitudeStep - 1e-9);
        var i1 = (int)Math.Floor((box.MaxLatitude - OriginLatitude) / LatitudeStep + 1e-9);
        var j0 = (int)Math.Ceiling((box.MinLongitude - OriginLongitude) / LongitudeStep - 1e-9);
        var j1 = (int)Math.Floor((box.MaxLongitude - OriginLongitude) / LongitudeStep + 1e-9);
        return new CellRange(Math.Max(0, i0), Math.Min(LatitudeCount - 1, i1), Math.Max(0, j0), Math.Min(LongitudeCount - 1, j1));
    }
}

public readonly record struct BoundingBox(double MinLatitude, double MaxLatitude, double MinLongitude, double MaxLongitude)
{
    /// <summary>MissionLand extent from NLR-TP-2011-482 Table 1: top-left N43 W64, bottom-right N17 W32.</summary>
    public static readonly BoundingBox MissionLand = new(17, 43, -64, -32);
}

/// <summary>Inclusive row (I) and column (J) index range.</summary>
public readonly record struct CellRange(int I0, int I1, int J0, int J1)
{
    public int Rows => I1 - I0 + 1;
    public int Cols => J1 - J0 + 1;
}
