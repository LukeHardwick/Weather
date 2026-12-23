namespace Weather.Data;

public sealed class Grid
{
    public short Id { get; set; }
    public required string Code { get; set; }
    public string CoordinateReferenceSystem { get; set; } = "EPSG:4326";
    public int LongitudeCount { get; set; }
    public int LatitudeCount { get; set; }
    public double OriginLongitude { get; set; }
    public double OriginLatitude { get; set; }
    public double LongitudeStep { get; set; }
    public double LatitudeStep { get; set; }
}
