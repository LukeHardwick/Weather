namespace Weather.Data;

public sealed class ModelRun
{
    public int Id { get; set; }
    public short DatasetId { get; set; }
    public DateTime ReferenceTime { get; set; }
    /// <summary>loading, complete or failed. Readers should only use complete runs.</summary>
    public required string Status { get; set; }
    public short CoverageId { get; set; }
    public int MaxLeadHours { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
}
