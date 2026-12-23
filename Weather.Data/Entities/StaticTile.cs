namespace Weather.Data;

/// <summary>
/// Static (time-invariant) grid field tiles such as <c>height_of_orography</c>, stored once per coverage and
/// parameter. Stored outside the daily partitioned <c>tile</c> table so static terrain never expires when old
/// partitions are dropped and is never duplicated across 6-hourly runs.
/// </summary>
public sealed class StaticTile
{
    public short CoverageId { get; set; }
    public short ParameterId { get; set; }
    public short TileY { get; set; }
    public short TileX { get; set; }
    public short LevelCount { get; set; }
    public DateTime ReferenceTime { get; set; }

    /// <summary>Little-endian packed levels or whole-tile float32. Read with Weather.Core.TileCodec.</summary>
    public byte[] Data { get; set; } = [];
}
