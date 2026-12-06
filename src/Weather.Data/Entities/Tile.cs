namespace Weather.Data;

/// <summary>
/// One parameter's values for TileHeight x TileWidth cells, all levels, for one forecast lead time.
/// Data holds the float32 values exactly as read, as little-endian bytes (bytea), in [level][y][x] order
/// (see TileScheme.ValueIndex and TileData; in SQL, tile_value and tile_values).
/// Stored in a table partitioned by day of ReferenceTime (created by SQL in the AddTilePartitioning migration).
/// </summary>
public sealed class Tile
{
    public DateTime ReferenceTime { get; set; }
    public int RunId { get; set; }
    public short ParameterId { get; set; }
    public short LeadMinutes { get; set; }
    public short TileY { get; set; }
    public short TileX { get; set; }
    public short LevelCount { get; set; }
    public byte[] Data { get; set; } = [];
}
