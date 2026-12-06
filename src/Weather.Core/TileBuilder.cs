using System.Buffers;
using System.Runtime.InteropServices;

namespace Weather.Core;

/// <summary>
/// One tile's values as little-endian float32 bytes, exactly as read from the source file (NaN and ±Infinity
/// included). Order is [level][y][x]; see <see cref="TileScheme.ValueIndex"/> and <see cref="TileData"/>.
/// <see cref="Data"/> slices a pooled buffer owned by its <see cref="TileBatch"/> and is valid only while that
/// batch has not been disposed.
/// </summary>
public readonly record struct BuiltTile(int TileY, int TileX, int LevelCount, ReadOnlyMemory<byte> Data);

/// <summary>
/// All tiles built for one file (parameter and lead time), backed by one or more pooled byte slabs (review item P2).
/// Dispose after writing to return every slab to <see cref="ArrayPool{T}.Shared"/>.
/// </summary>
public sealed class TileBatch : IDisposable
{
    private byte[][]? _slabs;
    private readonly BuiltTile[] _tiles;

    internal TileBatch(byte[][] slabs, BuiltTile[] tiles)
    {
        _slabs = slabs;
        _tiles = tiles;
    }

    /// <summary>
    /// Built tiles in this batch. The <see cref="BuiltTile.Data"/> views remain valid only while this
    /// <see cref="TileBatch"/> is undisposed.
    /// </summary>
    public IReadOnlyList<BuiltTile> Tiles
    {
        get
        {
            ObjectDisposedException.ThrowIf(_slabs is null, this);
            return _tiles;
        }
    }

    public int Count
    {
        get
        {
            ObjectDisposedException.ThrowIf(_slabs is null, this);
            return _tiles.Length;
        }
    }

    public long TotalDataBytes
    {
        get
        {
            ObjectDisposedException.ThrowIf(_slabs is null, this);
            return _tiles.Length == 0 ? 0L : (long)_tiles.Length * _tiles[0].Data.Length;
        }
    }

    internal int SlabCount
    {
        get
        {
            ObjectDisposedException.ThrowIf(_slabs is null, this);
            return _slabs.Length;
        }
    }

    public void Dispose()
    {
        var slabs = Interlocked.Exchange(ref _slabs, null);
        if (slabs is null)
        {
            return;
        }

        for (var i = 0; i < slabs.Length; i++)
        {
            if (slabs[i].Length > 0)
            {
                ArrayPool<byte>.Shared.Return(slabs[i]);
            }
        }
    }
}

/// <summary>Cuts a cropped field (all levels, one lead time) into pooled tiles.</summary>
public static class TileBuilder
{
    // Cap each rented slab at 64 MiB so large coverages (e.g. World pressure fields, ~728 MiB) never overflow int
    // or exceed ArrayPool<byte>.Shared's 1 GiB bucket limit while MissionLand (~12 MiB) still fits in one slab.
    internal const int DefaultMaxSlabBytes = 64 * 1024 * 1024;

    /// <param name="scheme">Tile dimensions.</param>
    /// <param name="range">The crop, aligned to whole tiles.</param>
    /// <param name="slab">Decoded field values for one lead time (all levels).</param>
    public static TileBatch Build(TileScheme scheme, CellRange range, FieldSlab slab) =>
        Build(scheme, range, slab, DefaultMaxSlabBytes);

    internal static TileBatch Build(TileScheme scheme, CellRange range, FieldSlab slab, int maxSlabBytes)
    {
        TileData.EnsureLittleEndian();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSlabBytes);
        var tny = scheme.TileHeight;
        var tnx = scheme.TileWidth;
        if (tny <= 0 || tnx <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(scheme), "Tile dimensions must be positive.");
        }

        if (range.Rows < 0 || range.Cols < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(range), "Cell range must not have negative dimensions.");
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
            throw new ArgumentException("Cell range must be non-negative and aligned to whole tiles.", nameof(range));
        }

        var expectedCells = checked(range.Rows * range.Cols);
        if (slab.CellsPerLevel != expectedCells)
        {
            throw new ArgumentException($"Slab has {slab.CellsPerLevel} cells per level, expected {expectedCells}.", nameof(slab));
        }

        var ty0 = range.I0 / tny;
        var ty1 = range.I1 / tny;
        var tx0 = range.J0 / tnx;
        var tx1 = range.J1 / tnx;
        var tileCount = checked((ty1 - ty0 + 1) * (tx1 - tx0 + 1));
        var tileBytes = checked(nLevels * tny * tnx * sizeof(float));

        var tiles = new BuiltTile[tileCount];
        var tilesPerSlab = Math.Max(1, maxSlabBytes / tileBytes);
        var slabCount = (tileCount - 1) / tilesPerSlab + 1;
        var slabs = new byte[slabCount][];
        var rented = 0;
        try
        {
            for (var s = 0; s < slabCount; s++)
            {
                var tilesInSlab = Math.Min(tilesPerSlab, tileCount - s * tilesPerSlab);
                slabs[s] = ArrayPool<byte>.Shared.Rent(checked(tilesInSlab * tileBytes));
                rented = s + 1;
            }

            var idx = 0;
            for (var ty = ty0; ty <= ty1; ty++)
            {
                for (var tx = tx0; tx <= tx1; tx++)
                {
                    var r0 = ty * tny - range.I0;
                    var c0 = tx * tnx - range.J0;
                    var buf = slabs[idx / tilesPerSlab];
                    var offset = (idx % tilesPerSlab) * tileBytes;
                    var values = MemoryMarshal.Cast<byte, float>(buf.AsSpan(offset, tileBytes));
                    var n = 0;
                    for (var k = 0; k < nLevels; k++)
                    {
                        var level = slab.LevelSpan(k);
                        for (var y = 0; y < tny; y++)
                        {
                            level.Slice((r0 + y) * range.Cols + c0, tnx).CopyTo(values[n..]);
                            n += tnx;
                        }
                    }

                    tiles[idx] = new BuiltTile(ty, tx, nLevels, buf.AsMemory(offset, tileBytes));
                    idx++;
                }
            }

            return new TileBatch(slabs, tiles);
        }
        catch
        {
            for (var s = 0; s < rented; s++)
            {
                if (slabs[s].Length > 0)
                {
                    ArrayPool<byte>.Shared.Return(slabs[s]);
                }
            }

            throw;
        }
    }
}

/// <summary>
/// Reads a tile's data: little-endian IEEE 754 float32 values, 4 bytes each, in [level][y][x] order.
/// In SQL, use tile_value(data, index) or tile_values(data) (created by the migrations).
/// </summary>
public static class TileData
{
    /// <summary>The values, without copying.</summary>
    public static ReadOnlySpan<float> Values(ReadOnlySpan<byte> data)
    {
        EnsureLittleEndian();
        return MemoryMarshal.Cast<byte, float>(data);
    }

    /// <summary>The bytes are reinterpreted in place, which is only correct on a little-endian machine.</summary>
    internal static void EnsureLittleEndian()
    {
        if (!BitConverter.IsLittleEndian)
        {
            throw new PlatformNotSupportedException("Tile data is little-endian float32; big-endian machines are not supported.");
        }
    }
}
