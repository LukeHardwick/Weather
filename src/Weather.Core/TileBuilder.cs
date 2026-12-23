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
    /// <param name="scheme">Tile dimensions.</param>
    /// <param name="slab">Decoded field values for one lead time (all levels).</param>
    public static TileBatch Build(TileScheme scheme, FieldSlab slab)
    {
        var range = slab.Range;
        TileCodec.EnsureLittleEndian();
        var tny = scheme.TileHeight;
        var tnx = scheme.TileWidth;
        if (tny <= 0 || tnx <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(scheme), "Tile dimensions must be positive.");
        }

        if (range.Rows < 0 || range.Cols < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(slab), "Cell range must not have negative dimensions.");
        }

        var nLevels = slab.LevelCount;
        if (range.Rows == 0 || range.Cols == 0 || nLevels == 0)
        {
            return new TileBatch([], []);
        }

        if (range.I0 < 0 || range.J0 < 0
            || range.I0 % tny != 0 || range.J0 % tnx != 0
            || range.Rows % tny != 0 || range.Cols % tnx != 0)
        {
            throw new ArgumentException("Cell range must be non-negative and aligned to whole tiles.", nameof(slab));
        }

        var expectedCells = checked(range.Rows * range.Cols);
        if (slab.CellsPerLevel != expectedCells)
        {
            throw new ArgumentException($"Slab has {slab.CellsPerLevel} cells per level, expected {expectedCells}.", nameof(slab));
        }

        var (ty0, ty1, tx0, tx1) = scheme.TileRange(range);
        var tileCount = checked((ty1 - ty0 + 1) * (tx1 - tx0 + 1));
        var pack = scheme == TileScheme.Default;
        var rawBytes = checked(nLevels * tny * tnx * sizeof(float));
        var tileBytes = pack ? checked(nLevels * TileCodec.BlockBytes) : rawBytes;
        Span<float> scratch = stackalloc float[TileCodec.Cells];

        var tiles = new BuiltTile[tileCount];
        var buf = ArrayPool<byte>.Shared.Rent(checked(tileCount * tileBytes));
        try
        {
            var idx = 0;
            long bytes = 0;
            var fallback = 0;
            for (var ty = ty0; ty <= ty1; ty++)
            {
                for (var tx = tx0; tx <= tx1; tx++)
                {
                    var r0 = ty * tny - range.I0;
                    var c0 = tx * tnx - range.J0;
                    var offset = idx * tileBytes;
                    var data = buf.AsMemory(offset, tileBytes);
                    if (!pack || !TileCodec.TryPack(slab, r0, c0, range.Cols, scratch, data.Span))
                    {
                        fallback++;
                        if (pack)
                        {
                            // A single failed level invalidates the entire packed tile.
                            data = new byte[rawBytes];
                        }

                        TileCodec.WriteRaw(slab, r0, c0, range.Cols, scheme, data.Span);
                    }

                    bytes += data.Length;
                    tiles[idx] = new BuiltTile(ty, tx, nLevels, data);
                    idx++;
                }
            }

            return new TileBatch(buf, tiles, bytes, fallback);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(buf);
            throw;
        }
    }
}
