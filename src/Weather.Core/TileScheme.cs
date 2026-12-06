namespace Weather.Core;

/// <summary>
/// How a grid is cut into tiles. A tile holds TileHeight x TileWidth cells, every level of a parameter,
/// and the lead times that fall in one fixed window of BlockHours hours (a "time block").
/// </summary>
public sealed record TileScheme(int TileWidth, int TileHeight, int BlockHours)
{
    public static readonly TileScheme Default = new(16, 16, 6);

    /// <summary>
    /// The time block a lead time belongs to. Blocks are fixed windows (block 0 = T+0..T+5h for 6-hour blocks),
    /// so a block's contents never depend on which other files happen to be present.
    /// </summary>
    public int BlockOf(int leadMinutes) => leadMinutes / (BlockHours * 60);

    /// <summary>
    /// Position of one value in a tile's values, which are ordered [lead][level][y][x].
    /// <paramref name="leadIndex"/> is the position in the tile's lead_minutes, not the lead time.
    /// Zero-based; PostgreSQL array subscripts are this plus one.
    /// </summary>
    public int ValueIndex(int leadIndex, int levelCount, int level, int y, int x) =>
        ((leadIndex * levelCount + level) * TileHeight + y) * TileWidth + x;

    /// <summary>Expands a cell range outward so it covers whole tiles.</summary>
    public CellRange AlignToTiles(CellRange r, GlobalGrid grid) => new(
        r.I0 / TileHeight * TileHeight,
        Math.Min(grid.LatitudeCount - 1, (r.I1 / TileHeight + 1) * TileHeight - 1),
        r.J0 / TileWidth * TileWidth,
        Math.Min(grid.LongitudeCount - 1, (r.J1 / TileWidth + 1) * TileWidth - 1));
}
