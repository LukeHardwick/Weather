using System.Buffers;
using System.Runtime.InteropServices;

namespace Weather.Core;

/// <summary>
/// One tile's values as little-endian float32 bytes, exactly as read from the source files (NaN and ±Infinity
/// included). Order is [lead][level][y][x]; see <see cref="TileScheme.ValueIndex"/> and <see cref="TileData"/>.
/// <see cref="Data"/> slices a pooled buffer owned by its <see cref="TileBatch"/> and is valid only while that
/// batch has not been disposed.
/// </summary>
public readonly record struct BuiltTile(int TileY, int TileX, int[] LeadMinutes, int LevelCount, ReadOnlyMemory<byte> Data);

/// <summary>
/// All tiles built for one parameter and time block, backed by one or more pooled byte slabs (review item P2).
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

/// <summary>Cuts cropped fields (one per lead time, same area) into pooled tiles.</summary>
public static class TileBuilder
{
    // Cap each rented slab at 64 MiB so large coverages (e.g. World pressure blocks, ~4.4 GB) never overflow int
    // or exceed ArrayPool<byte>.Shared's 1 GiB bucket limit while MissionLand (~58.5 MiB) still fits in one slab.
    internal const int DefaultMaxSlabBytes = 64 * 1024 * 1024;

    /// <param name="scheme">Tile size and time-block length.</param>
    /// <param name="range">The crop, aligned to whole tiles.</param>
    /// <param name="leadMinutes">Lead time, in minutes, of each entry in <paramref name="leads"/>.</param>
    /// <param name="leads">One <see cref="FieldSlab"/> per lead time.</param>
    public static TileBatch Build(TileScheme scheme, CellRange range, int[] leadMinutes, IReadOnlyList<FieldSlab> leads) =>
        BuildCore(scheme, range, leadMinutes, new FieldSlabLeads(leads), DefaultMaxSlabBytes);

    /// <param name="scheme">Tile size and time-block length.</param>
    /// <param name="range">The crop, aligned to whole tiles.</param>
    /// <param name="leadMinutes">Lead time, in minutes, of each entry in <paramref name="leads"/>.</param>
    /// <param name="leads">One entry per lead time: Values[level][row * cols + col].</param>
    public static TileBatch Build(TileScheme scheme, CellRange range, int[] leadMinutes, IReadOnlyList<float[][]> leads) =>
        BuildCore(scheme, range, leadMinutes, new JaggedArrayLeads(leads), DefaultMaxSlabBytes);

    internal static TileBatch Build(TileScheme scheme, CellRange range, int[] leadMinutes, IReadOnlyList<float[][]> leads, int maxSlabBytes) =>
        BuildCore(scheme, range, leadMinutes, new JaggedArrayLeads(leads), maxSlabBytes);

    private static TileBatch BuildCore<TLeads>(TileScheme scheme, CellRange range, int[] leadMinutes, TLeads leads, int maxSlabBytes)
        where TLeads : struct, ILeadLevels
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

        var nLeads = leads.LeadCount;
        if (leadMinutes.Length != nLeads)
        {
            throw new ArgumentException($"Expected {nLeads} lead minute entries, got {leadMinutes.Length}.", nameof(leadMinutes));
        }

        if (range.Rows == 0 || range.Cols == 0 || nLeads == 0)
        {
            return new TileBatch([], []);
        }

        if (range.I0 < 0 || range.J0 < 0
            || range.I0 % tny != 0 || range.J0 % tnx != 0
            || range.Rows % tny != 0 || range.Cols % tnx != 0)
        {
            throw new ArgumentException("Cell range must be non-negative and aligned to whole tiles.", nameof(range));
        }

        var nLevels = leads.GetLevelCount(0);
        if (nLevels == 0)
        {
            return new TileBatch([], []);
        }

        var expectedCells = checked(range.Rows * range.Cols);
        for (var l = 0; l < nLeads; l++)
        {
            var leadLevels = leads.GetLevelCount(l);
            if (leadLevels != nLevels)
            {
                throw new ArgumentException($"Lead {l} has {leadLevels} levels, expected {nLevels}.", nameof(leads));
            }

            for (var k = 0; k < nLevels; k++)
            {
                var levelLen = leads.GetLevel(l, k).Length;
                if (levelLen != expectedCells)
                {
                    throw new ArgumentException($"Lead {l} level {k} has {levelLen} cells, expected {expectedCells}.", nameof(leads));
                }
            }
        }

        var ty0 = range.I0 / tny;
        var ty1 = range.I1 / tny;
        var tx0 = range.J0 / tnx;
        var tx1 = range.J1 / tnx;
        var tileCount = checked((ty1 - ty0 + 1) * (tx1 - tx0 + 1));
        var tileBytes = checked(nLeads * nLevels * tny * tnx * sizeof(float));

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
                    var slab = slabs[idx / tilesPerSlab];
                    var offset = (idx % tilesPerSlab) * tileBytes;
                    var values = MemoryMarshal.Cast<byte, float>(slab.AsSpan(offset, tileBytes));
                    var n = 0;
                    for (var l = 0; l < nLeads; l++)
                    {
                        for (var k = 0; k < nLevels; k++)
                        {
                            var level = leads.GetLevel(l, k);
                            for (var y = 0; y < tny; y++)
                            {
                                level.Slice((r0 + y) * range.Cols + c0, tnx).CopyTo(values[n..]);
                                n += tnx;
                            }
                        }
                    }

                    tiles[idx] = new BuiltTile(ty, tx, leadMinutes, nLevels, slab.AsMemory(offset, tileBytes));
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

    private interface ILeadLevels
    {
        int LeadCount { get; }
        int GetLevelCount(int lead);
        ReadOnlySpan<float> GetLevel(int lead, int level);
    }

    private readonly struct FieldSlabLeads(IReadOnlyList<FieldSlab> leads) : ILeadLevels
    {
        public int LeadCount => leads.Count;
        public int GetLevelCount(int lead) => leads[lead].LevelCount;
        public ReadOnlySpan<float> GetLevel(int lead, int level) => leads[lead].LevelSpan(level);
    }

    private readonly struct JaggedArrayLeads(IReadOnlyList<float[][]> leads) : ILeadLevels
    {
        public int LeadCount => leads.Count;
        public int GetLevelCount(int lead) => leads[lead].Length;
        public ReadOnlySpan<float> GetLevel(int lead, int level) => leads[lead][level];
    }
}

/// <summary>
/// Reads a tile's data: little-endian IEEE 754 float32 values, 4 bytes each, in [lead][level][y][x] order.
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
