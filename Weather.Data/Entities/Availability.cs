namespace Weather.Data;

/// <summary>Provenance of the field visible to readers in the current PostgreSQL snapshot.</summary>
public abstract class PublishedField
{
    public short DatasetId { get; set; }
    public short CoverageId { get; set; }
    public short ParameterId { get; set; }
    public DateTime ReferenceTime { get; set; }
    public required string SourceSha256 { get; set; }
    public short LevelCount { get; set; }
    public int TileCount { get; set; }
    public Parameter Parameter { get; set; } = null!;
}

public sealed class FieldAvailability : PublishedField
{
    public DateTime ValidTime { get; set; }
    public DateTime? IntervalStart { get; set; }
    public DateTime? IntervalEnd { get; set; }
}

public sealed class StaticAvailability : PublishedField;

/// <summary>Canonical parameter/lead key expected even when a run starts with a subset.</summary>
public sealed class ExpectedFile
{
    public int RunId { get; set; }
    public required string FileName { get; set; }
}
