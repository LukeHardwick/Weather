namespace Weather.Data;

/// <summary>The naive layout: one row per value. Used only by the benchmarks.</summary>
public sealed class BenchValue
{
    public long Id { get; set; }
    public int RunId { get; set; }
    public short ParameterId { get; set; }
    public short LeadHour { get; set; }
    public short LatitudeIndex { get; set; }
    public short LongitudeIndex { get; set; }
    public float Value { get; set; }
}
