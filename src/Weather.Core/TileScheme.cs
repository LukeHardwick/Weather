namespace Weather.Core;

/// <summary>
/// How a grid is cut into tiles. A tile holds TileHeight x TileWidth cells, every level of a parameter,
/// for one forecast lead time.
/// </summary>
public sealed record TileScheme(int TileWidth, int TileHeight)
{
    public static readonly TileScheme Default = new(32, 32);

    /// <summary>
    /// Position of one value in a tile's values, which are ordered [level][y][x].
    /// Zero-based; PostgreSQL array subscripts are this plus one.
    /// </summary>
    public int ValueIndex(int level, int y, int x) =>
        (level * TileHeight + y) * TileWidth + x;

    /// <summary>Expands a cell range outward so it covers whole tiles.</summary>
    public CellRange AlignToTiles(CellRange r, GlobalGrid grid) => new(
        r.I0 / TileHeight * TileHeight,
        Math.Min(grid.LatitudeCount - 1, (r.I1 / TileHeight + 1) * TileHeight - 1),
        r.J0 / TileWidth * TileWidth,
        Math.Min(grid.LongitudeCount - 1, (r.J1 / TileWidth + 1) * TileWidth - 1));
}
