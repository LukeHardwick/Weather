namespace Weather.Data;

public sealed class Dataset
{
    public short Id { get; set; }
    public required string Code { get; set; }
    public required string Name { get; set; }
    public required string Provider { get; set; }
    public required string Licence { get; set; }
    public required string SourceUri { get; set; }
    public short GridId { get; set; }
    public Grid Grid { get; set; } = null!;
}
