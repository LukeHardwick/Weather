namespace Weather.Core;

/// <summary>
/// A regular latitude/longitude grid whose cell centres are at
/// lat = Lat0 + i * DLat (row i) and lon = Lon0 + j * DLon (column j).
/// </summary>
public sealed record GlobalGrid(string Code, int Nx, int Ny, double Lon0, double Lat0, double DLon, double DLat)
{
    /// <summary>Met Office global 10km "standard" grid (2560 x 1920), as found in the files' latitude/longitude variables.</summary>
    public static readonly GlobalGrid MetOfficeGlobal10km =
        new("metoffice-global-10km", 2560, 1920, -179.9296875, -89.953125, 0.140625, 0.09375);

    public double Lat(int i) => Lat0 + i * DLat;
    public double Lon(int j) => Lon0 + j * DLon;

    /// <summary>Fractional row/column of a lat/lon. Longitude is wrapped into [-180, 180).</summary>
    public (double I, double J) Fractional(double lat, double lon)
    {
        lon = ((lon + 180.0) % 360.0 + 360.0) % 360.0 - 180.0;
        return ((lat - Lat0) / DLat, (lon - Lon0) / DLon);
    }

    /// <summary>Inclusive index range of cell centres inside a lat/lon box (no date-line wrapping).</summary>
    public CellRange RangeFor(BoundingBox box)
    {
        var i0 = (int)Math.Ceiling((box.MinLat - Lat0) / DLat - 1e-9);
        var i1 = (int)Math.Floor((box.MaxLat - Lat0) / DLat + 1e-9);
        var j0 = (int)Math.Ceiling((box.MinLon - Lon0) / DLon - 1e-9);
        var j1 = (int)Math.Floor((box.MaxLon - Lon0) / DLon + 1e-9);
        return new CellRange(Math.Max(0, i0), Math.Min(Ny - 1, i1), Math.Max(0, j0), Math.Min(Nx - 1, j1));
    }
}

public readonly record struct BoundingBox(double MinLat, double MaxLat, double MinLon, double MaxLon)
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
