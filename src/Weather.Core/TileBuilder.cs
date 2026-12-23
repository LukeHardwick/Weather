using System.Buffers;

namespace Weather.Core;

/// <summary>
/// One tile's encoded values. Both signed zeros become +0. NaN bits and infinities are preserved.
/// Logical order is [level][y][x]. See <see cref="TileScheme.ValueIndex"/> and <see cref="TileCodec"/>.
/// <see cref="Data"/> may slice a pooled buffer owned by its <see cref="TileBatch"/> and is valid only while that
/// batch has not been disposed.
/// </summary>
public readonly record struct BuiltTile(int TileY, int TileX, int LevelCount, ReadOnlyMemory<byte> Data);

/// <summary>
/// All tiles built for one file or band, using a pooled buffer plus individual raw fallback arrays.
/// Dispose after writing to return the buffer to <see cref="ArrayPool{T}.Shared"/>.
/// </summary>
public sealed class TileBatch : IDisposable
{
    private byte[]? _slab;
    private readonly BuiltTile[] _tiles;

    private readonly long _bytes;
    public int FallbackCount { get; }

    internal TileBatch(byte[] slab, BuiltTile[] tiles, long bytes = 0, int fallbackCount = 0)
    {
        _slab = slab;
        _tiles = tiles;
        _bytes = bytes;
        FallbackCount = fallbackCount;
    }

    /// <summary>
    /// Built tiles in this batch. The <see cref="BuiltTile.Data"/> views remain valid only while this
    /// <see cref="TileBatch"/> is undisposed.
    /// </summary>
    public IReadOnlyList<BuiltTile> Tiles
    {
        get
        {
            ObjectDisposedException.ThrowIf(_slab is null, this);
            return _tiles;
        }
    }

    public int Count
    {
        get
        {
            ObjectDisposedException.ThrowIf(_slab is null, this);
            return _tiles.Length;
        }
    }

    public long TotalDataBytes
    {
        get
        {
            ObjectDisposedException.ThrowIf(_slab is null, this);
            return _bytes;
        }
    }

    public void Dispose()
    {
        var slab = Interlocked.Exchange(ref _slab, null);
        if (slab is { Length: > 0 })
        {
            ArrayPool<byte>.Shared.Return(slab);
        }
    }
}

/// <summary>Cuts a cropped field (all levels, one lead time) into pooled tiles.</summary>
public static class TileBuilder
{
    /// <param name="slab">Decoded field values for one lead time (all levels).</param>
    public static TileBatch Build(FieldSlab slab)
    {
        var range = slab.Range;
        TileCodec.EnsureLittleEndian();
        var tileHeight = TileScheme.TileHeight;
        var tileWidth = TileScheme.TileWidth;
        if (range.Rows < 0 || range.Cols < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(slab), "Cell range must not have negative dimensions.");
        }

        var levelCount = slab.LevelCount;
        if (range.Rows == 0 || range.Cols == 0 || levelCount == 0)
        {
            return new TileBatch([], []);
        }

        if (range.I0 < 0 || range.J0 < 0
            || range.I0 % tileHeight != 0 || range.J0 % tileWidth != 0
            || range.Rows % tileHeight != 0 || range.Cols % tileWidth != 0)
        {
            throw new ArgumentException("Cell range must be non-negative and aligned to whole tiles.", nameof(slab));
        }

        var expectedCells = checked(range.Rows * range.Cols);
        if (slab.CellsPerLevel != expectedCells)
        {
            throw new ArgumentException($"Slab has {slab.CellsPerLevel} cells per level, expected {expectedCells}.", nameof(slab));
        }

        var (firstTileY, lastTileY, firstTileX, lastTileX) = TileScheme.TileRange(range);
        var tileCount = checked((lastTileY - firstTileY + 1) * (lastTileX - firstTileX + 1));
        var rawTileBytes = checked(levelCount * tileHeight * tileWidth * sizeof(float));
        var packedTileBytes = checked(levelCount * TileCodec.BlockBytes);
        Span<float> scratch = stackalloc float[TileCodec.Cells];

        var tiles = new BuiltTile[tileCount];
        var tileBuffer = ArrayPool<byte>.Shared.Rent(checked(tileCount * packedTileBytes));
        try
        {
            var tileIndex = 0;
            long totalBytes = 0;
            var fallbackCount = 0;
            for (var tileY = firstTileY; tileY <= lastTileY; tileY++)
            {
                for (var tileX = firstTileX; tileX <= lastTileX; tileX++)
                {
                    var slabRow = tileY * tileHeight - range.I0;
                    var slabColumn = tileX * tileWidth - range.J0;
                    var byteOffset = tileIndex * packedTileBytes;
                    var data = tileBuffer.AsMemory(byteOffset, packedTileBytes);
                    if (!TileCodec.TryPack(slab, slabRow, slabColumn, range.Cols, scratch, data.Span))
                    {
                        fallbackCount++;
                        data = new byte[rawTileBytes];
                        TileCodec.WriteRaw(slab, slabRow, slabColumn, range.Cols, data.Span);
                    }

                    totalBytes += data.Length;
                    tiles[tileIndex] = new BuiltTile(tileY, tileX, levelCount, data);
                    tileIndex++;
                }
            }

            return new TileBatch(tileBuffer, tiles, totalBytes, fallbackCount);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(tileBuffer);
            throw;
        }
    }
}
