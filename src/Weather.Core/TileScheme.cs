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

    /// <summary>Maps a grid cell (row, col) to its tile coordinates and local (y, x) offset inside that tile.</summary>
    public (short TileY, short TileX, int Y, int X) Locate(int row, int col) =>
        ((short)(row / TileHeight), (short)(col / TileWidth), row % TileHeight, col % TileWidth);

    /// <summary>Inclusive tile index bounds covering a cell range.</summary>
    public (int Y0, int Y1, int X0, int X1) TileRange(CellRange r) =>
        (r.I0 / TileHeight, r.I1 / TileHeight, r.J0 / TileWidth, r.J1 / TileWidth);

    /// <summary>
    /// Copies the overlapping portion of one level of a tile (in [y][x] order) into a row-major area buffer.
    /// </summary>
    public void CopyLevelIntoArea(int tileY, int tileX, ReadOnlySpan<float> levelValues, CellRange area, Span<float> destination)
    {
        var i0 = tileY * TileHeight;
        var j0 = tileX * TileWidth;
        var yStart = Math.Max(0, area.I0 - i0);
        var yEnd = Math.Min(TileHeight, area.I1 - i0 + 1);
        var xStart = Math.Max(0, area.J0 - j0);
        var xCount = Math.Min(TileWidth, area.J1 - j0 + 1) - xStart;
        if (xCount <= 0 || yStart >= yEnd)
        {
            return;
        }

        var dstCol = j0 + xStart - area.J0;
        for (var y = yStart; y < yEnd; y++)
        {
            levelValues.Slice(y * TileWidth + xStart, xCount)
                .CopyTo(destination.Slice((i0 + y - area.I0) * area.Cols + dstCol, xCount));
        }
    }

    /// <summary>Expands a cell range outward so it covers whole tiles.</summary>
    public CellRange AlignToTiles(CellRange r, GlobalGrid grid) => new(
        r.I0 / TileHeight * TileHeight,
        Math.Min(grid.LatitudeCount - 1, (r.I1 / TileHeight + 1) * TileHeight - 1),
        r.J0 / TileWidth * TileWidth,
        Math.Min(grid.LongitudeCount - 1, (r.J1 / TileWidth + 1) * TileWidth - 1));
}
