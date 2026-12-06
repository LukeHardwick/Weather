namespace Weather.Data;

public sealed class TileSchemeEntity
{
    public short Id { get; set; }
    public short GridId { get; set; }
    public int TileWidth { get; set; }
    public int TileHeight { get; set; }
    public int BlockHours { get; set; }
}
