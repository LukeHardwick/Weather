namespace Weather.Core;

/// <summary>
/// How a grid is cut into tiles. A tile holds TileHeight x TileWidth cells, every level of a parameter,
/// for one forecast lead time.
/// </summary>
public static class TileScheme
{
    public const int TileWidth = 32;
    public const int TileHeight = 32;
    public const int Cells = TileWidth * TileHeight;

    /// <summary>
    /// Position of one value in a tile's values, which are ordered [level][y][x].
    /// Zero-based; PostgreSQL array subscripts are this plus one.
    /// </summary>
    public static int ValueIndex(int level, int y, int x) =>
        (level * TileHeight + y) * TileWidth + x;

    /// <summary>Maps a grid cell (row, col) to its tile coordinates and local (y, x) offset inside that tile.</summary>
    public static (short TileY, short TileX, int Y, int X) Locate(int row, int col) =>
        ((short)(row / TileHeight), (short)(col / TileWidth), row % TileHeight, col % TileWidth);

    /// <summary>Inclusive tile index bounds covering a cell range.</summary>
    public static (int Y0, int Y1, int X0, int X1) TileRange(CellRange r) =>
        (r.I0 / TileHeight, r.I1 / TileHeight, r.J0 / TileWidth, r.J1 / TileWidth);

    /// <summary>
    /// Copies the overlapping portion of one level of a tile (in [y][x] order) into a row-major area buffer.
    /// </summary>
    public static void CopyLevelIntoArea(int tileY, int tileX, ReadOnlySpan<float> levelValues, CellRange area, Span<float> destination)
    {
        var tileOriginRow = tileY * TileHeight;
        var tileOriginColumn = tileX * TileWidth;
        var firstRow = Math.Max(0, area.I0 - tileOriginRow);
        var endRowExclusive = Math.Min(TileHeight, area.I1 - tileOriginRow + 1);
        var firstColumn = Math.Max(0, area.J0 - tileOriginColumn);
        var columnCount = Math.Min(TileWidth, area.J1 - tileOriginColumn + 1) - firstColumn;
        if (columnCount <= 0 || firstRow >= endRowExclusive)
        {
            return;
        }

        var destinationColumn = tileOriginColumn + firstColumn - area.J0;
        for (var tileRow = firstRow; tileRow < endRowExclusive; tileRow++)
        {
            levelValues.Slice(tileRow * TileWidth + firstColumn, columnCount)
                .CopyTo(destination.Slice((tileOriginRow + tileRow - area.I0) * area.Cols + destinationColumn, columnCount));
        }
    }

    /// <summary>Expands a cell range outward so it covers whole tiles.</summary>
    public static CellRange AlignToTiles(CellRange r) => new(
        r.I0 / TileHeight * TileHeight,
        Math.Min(GlobalGrid.LatitudeCount - 1, (r.I1 / TileHeight + 1) * TileHeight - 1),
        r.J0 / TileWidth * TileWidth,
        Math.Min(GlobalGrid.LongitudeCount - 1, (r.J1 / TileWidth + 1) * TileWidth - 1));

    /// <summary>
    /// Splits a coverage range into horizontal bands so no single slab/batch exceeds <paramref name="maxBandBytes"/>
    /// (default 64 MiB), aligned to 128-row Met Office HDF5 chunks when possible. Small coverages and single-level
    /// global fields fit in one band; multi-level global fields stream in 128-row bands so memory stays bounded.
    /// </summary>
    public static IReadOnlyList<CellRange> SplitBands(CellRange range, int levelCount, long maxBandBytes = 64L * 1024 * 1024)
    {
        var bytesPerTileRow = (long)Math.Max(1, levelCount) * TileHeight * range.Cols * sizeof(float);
        var tileRowsPerBand = (int)Math.Max(1, maxBandBytes / bytesPerTileRow);
        const int NetCdfChunkRows = 128;
        const int TileRowsPerChunk = NetCdfChunkRows / TileHeight;
        if (tileRowsPerBand >= TileRowsPerChunk)
        {
            tileRowsPerBand -= tileRowsPerBand % TileRowsPerChunk;
        }

        var bandRows = tileRowsPerBand * TileHeight;
        if (bandRows >= range.Rows)
        {
            return [range];
        }

        var bands = new List<CellRange>((range.Rows + bandRows - 1) / bandRows);
        for (var firstBandRow = range.I0; firstBandRow <= range.I1; firstBandRow += bandRows)
        {
            bands.Add(new CellRange(firstBandRow, Math.Min(range.I1, firstBandRow + bandRows - 1), range.J0, range.J1));
        }

        return bands;
    }
}
