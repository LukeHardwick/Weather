namespace Weather.Data;

public sealed class ModelRun
{
    public List<ExpectedFile> ExpectedFiles { get; } = [];
    public int Id { get; set; }
    public short DatasetId { get; set; }
    public DateTime ReferenceTime { get; set; }
    /// <summary>loading, partial, complete or failed. Readers use field availability independently.</summary>
    public required string Status { get; set; }
    public short CoverageId { get; set; }
    public int MaxLeadHours { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
}

public static class RunStatus
{
    public const string Loading = "loading";
    public const string Partial = "partial";
    public const string Complete = "complete";
    public const string Failed = "failed";
}
