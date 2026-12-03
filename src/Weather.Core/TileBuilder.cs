using System.Runtime.InteropServices;

namespace Weather.Core;

/// <summary>
/// One tile's values as little-endian float32 bytes, exactly as read from the source files (NaN and ±Infinity
/// included). Order is [lead][level][y][x]; see <see cref="TileScheme.ValueIndex"/> and <see cref="TileData"/>.
/// </summary>
public sealed record BuiltTile(int TileY, int TileX, int[] LeadMinutes, int LevelCount, byte[] Data);

/// <summary>Cuts cropped fields (one per lead time, same area) into tiles.</summary>
public static class TileBuilder
{
    /// <param name="scheme">Tile size and time-block length.</param>
    /// <param name="range">The crop, aligned to whole tiles.</param>
    /// <param name="leadMinutes">Lead time, in minutes, of each entry in <paramref name="leads"/>.</param>
    /// <param name="leads">One entry per lead time: Values[level][row * cols + col].</param>
    public static List<BuiltTile> Build(TileScheme scheme, CellRange range, int[] leadMinutes, IReadOnlyList<float[][]> leads)
    {
        TileData.EnsureLittleEndian();
        var nLevels = leads[0].Length;
        var tny = scheme.TileNy;
        var tnx = scheme.TileNx;
        var tiles = new List<BuiltTile>();

        for (var ty = range.I0 / tny; ty <= range.I1 / tny; ty++)
        {
            for (var tx = range.J0 / tnx; tx <= range.J1 / tnx; tx++)
            {
                var r0 = ty * tny - range.I0;
                var c0 = tx * tnx - range.J0;
                var data = new byte[leads.Count * nLevels * tny * tnx * sizeof(float)];
                var values = MemoryMarshal.Cast<byte, float>(data.AsSpan());
                var n = 0;
                for (var l = 0; l < leads.Count; l++)
                {
                    for (var k = 0; k < nLevels; k++)
                    {
                        var level = leads[l][k];
                        for (var y = 0; y < tny; y++)
                        {
                            level.AsSpan((r0 + y) * range.Cols + c0, tnx).CopyTo(values[n..]);
                            n += tnx;
                        }
                    }
                }

                tiles.Add(new BuiltTile(ty, tx, leadMinutes, nLevels, data));
            }
        }

        return tiles;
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
