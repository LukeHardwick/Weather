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
    public const double LongitudeStep = 360d / LongitudeCount;
    public const double LatitudeStep = 180d / LatitudeCount;

    // NetCDF coordinates mark cell centres, half a step inside the western and southern edges.
    public const double OriginLongitude = -180 + LongitudeStep / 2;
    public const double OriginLatitude = -90 + LatitudeStep / 2;

    public static double Lat(int i) => OriginLatitude + i * LatitudeStep;
    public static double Lon(int j) => OriginLongitude + j * LongitudeStep;

    /// <summary>Inclusive index range of cell centres inside a lat/lon box (no date-line wrapping).</summary>
    public static CellRange RangeFor(BoundingBox box)
    {
        if (!double.IsFinite(box.MinLatitude) || !double.IsFinite(box.MaxLatitude)
            || !double.IsFinite(box.MinLongitude) || !double.IsFinite(box.MaxLongitude))
        {
            throw new ArgumentOutOfRangeException(nameof(box), "Bounding box coordinates must be finite.");
        }

        // Allow for rounding when a box edge passes exactly through a cell centre.
        const double CellTolerance = 1e-9;
        var firstRow = (int)Math.Ceiling((box.MinLatitude - OriginLatitude) / LatitudeStep - CellTolerance);
        var lastRow = (int)Math.Floor((box.MaxLatitude - OriginLatitude) / LatitudeStep + CellTolerance);
        var firstColumn = (int)Math.Ceiling((box.MinLongitude - OriginLongitude) / LongitudeStep - CellTolerance);
        var lastColumn = (int)Math.Floor((box.MaxLongitude - OriginLongitude) / LongitudeStep + CellTolerance);
        return new CellRange(Math.Max(0, firstRow), Math.Min(LatitudeCount - 1, lastRow), Math.Max(0, firstColumn), Math.Min(LongitudeCount - 1, lastColumn));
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
