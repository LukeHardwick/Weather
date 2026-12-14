namespace Weather.Data;

/// <summary>
/// One parameter's values for TileHeight x TileWidth cells, all levels, for one forecast valid time.
/// Keyed by (coverage_id, parameter_id, valid_time, tile_y, tile_x) with reference_time stored as provenance
/// so overlapping runs resolve cleanly (newer reference_time wins) and consumers query valid_time directly.
/// Data holds the float32 values exactly as read, as little-endian bytes (bytea), in [level][y][x] order
/// (see TileScheme.ValueIndex and TileData; in SQL, tile_value and tile_values).
/// Stored in a table partitioned by UTC day of ValidTime.
/// </summary>
public sealed class Tile
{
    public DateTime ValidTime { get; set; }
    public DateTime ReferenceTime { get; set; }
    public short CoverageId { get; set; }
    public short ParameterId { get; set; }
    public short TileY { get; set; }
    public short TileX { get; set; }
    public short LevelCount { get; set; }
    public byte[] Data { get; set; } = [];
}
