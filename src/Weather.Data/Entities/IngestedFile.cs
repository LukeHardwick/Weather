namespace Weather.Data;

public sealed class IngestedFile
{
    public long Id { get; set; }
    public int RunId { get; set; }
    /// <summary>File name only (e.g. 20261202T0600Z-PT0006H00M-temperature_on_pressure_levels.nc).</summary>
    public required string FileName { get; set; }
    public string? SourceSha256 { get; set; }
    public long SizeBytes { get; set; }
    public required string Status { get; set; }
    public string? Error { get; set; }
    public DateTime ProcessedAt { get; set; }
}

public static class FileOutcome
{
    public const string Ok = "ok";
    public const string Superseded = "superseded";
    public const string Failed = "failed";
}
