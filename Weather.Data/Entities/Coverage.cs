namespace Weather.Data;

public sealed class Coverage
{
    public short Id { get; set; }
    public short DatasetId { get; set; }
    public Dataset Dataset { get; set; } = null!;
    public required string Name { get; set; }
    public double MinLatitude { get; set; }
    public double MaxLatitude { get; set; }
    public double MinLongitude { get; set; }
    public double MaxLongitude { get; set; }
}
