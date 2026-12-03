namespace Weather.Core;

/// <summary>
/// How a grid is cut into tiles. A tile holds TileNy x TileNx cells, every level of a parameter,
/// and the lead times that fall in one fixed window of BlockSteps hours (a "time block").
/// </summary>
public sealed record TileScheme(int TileNx, int TileNy, int BlockSteps)
{
    public static readonly TileScheme Default = new(16, 16, 6);

    /// <summary>
    /// The time block a lead time belongs to. Blocks are fixed windows (block 0 = T+0..T+5h for 6-hour blocks),
    /// so a block's contents never depend on which other files happen to be present.
    /// </summary>
    public int BlockOf(int leadMinutes) => leadMinutes / (BlockSteps * 60);

    /// <summary>
    /// Position of one value in a tile's values, which are ordered [lead][level][y][x].
    /// <paramref name="leadIndex"/> is the position in the tile's lead_minutes, not the lead time.
    /// Zero-based; PostgreSQL array subscripts are this plus one.
    /// </summary>
    public int ValueIndex(int leadIndex, int levelCount, int level, int y, int x) =>
        ((leadIndex * levelCount + level) * TileNy + y) * TileNx + x;

    /// <summary>Expands a cell range outward so it covers whole tiles.</summary>
    public CellRange AlignToTiles(CellRange r, GlobalGrid grid) => new(
        r.I0 / TileNy * TileNy,
        Math.Min(grid.Ny - 1, (r.I1 / TileNy + 1) * TileNy - 1),
        r.J0 / TileNx * TileNx,
        Math.Min(grid.Nx - 1, (r.J1 / TileNx + 1) * TileNx - 1));
}
