namespace Weather.Data;

/// <summary>
/// One parameter's values for TileHeight x TileWidth cells, all levels, and the lead times in LeadMinutes.
/// Data holds the float32 values exactly as read, as little-endian bytes (bytea), in [lead][level][y][x] order
/// (see TileScheme.ValueIndex and TileData; in SQL, tile_value and tile_values). Block = lead time / (BlockHours hours), a fixed window.
/// Stored in a table partitioned by day of ReferenceTime (created by SQL in the AddTilePartitioning migration).
/// </summary>
public abstract class TileRow
{
    public DateTime ReferenceTime { get; set; }
    public int RunId { get; set; }
    public short ParameterId { get; set; }
    public short Block { get; set; }
    public short TileY { get; set; }
    public short TileX { get; set; }
    public int[] LeadMinutes { get; set; } = [];
    public short LevelCount { get; set; }
    public byte[] Data { get; set; } = [];
}
