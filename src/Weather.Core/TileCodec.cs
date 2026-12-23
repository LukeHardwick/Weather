using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Weather.Core;

/// <summary>
/// Validated view of one tile. Every level is either raw float32 or a minimum, step
/// and two byte planes of UInt16 offsets. Only the default 32×32 scheme can pack.
/// </summary>
public readonly ref struct TileCodec
{
    internal const int Cells = TileScheme.Cells;
    public const int BlockBytes = 8 + 2 * Cells;
    private readonly ReadOnlySpan<byte> _data;
    private readonly int _stride;

    public TileCodec(int levels, ReadOnlySpan<byte> data)
    {
        EnsureLittleEndian();
        if (!IsValidLength(levels, data.Length))
        {
            throw new InvalidDataException($"Invalid 32×32 tile shape, {levels} levels, {data.Length} bytes.");
        }

        _data = data;
        _stride = data.Length / levels;
    }

    public static bool IsValidLength(int levels, int bytes)
    {
        return levels > 0 && bytes % levels == 0 && bytes / levels is BlockBytes or (Cells * sizeof(float));
    }

    internal static void EnsureLittleEndian()
    {
        if (!BitConverter.IsLittleEndian)
        {
            throw new PlatformNotSupportedException("Tile data requires little-endian byte order.");
        }
    }

    private ReadOnlySpan<byte> Level(int index) => _data.Slice(checked(index * _stride), _stride);

    /// <summary>Reads the row-major cell index within one zero-based level.</summary>
    public float ReadCell(int level, int index)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Cells);
        var block = Level(level);
        if (_stride == Cells * sizeof(float))
        {
            return MemoryMarshal.Cast<byte, float>(block)[index];
        }

        return BitConverter.ToSingle(block) + BitConverter.ToSingle(block[4..]) * Code(block, index);
    }

    private static int Code(ReadOnlySpan<byte> block, int i) => block[8 + i] | (block[8 + Cells + i] << 8);

    public void DecodeLevel(int level, scoped Span<float> destination)
    {
        var block = Level(level);
        var output = destination[..Cells];
        if (_stride == Cells * sizeof(float))
        {
            MemoryMarshal.Cast<byte, float>(block).CopyTo(output);
            return;
        }

        var min = BitConverter.ToSingle(block);
        var step = BitConverter.ToSingle(block[4..]);
        for (var i = 0; i < Cells; i++)
        {
            output[i] = min + step * Code(block, i);
        }
    }

    internal static bool TryPack(FieldSlab slab, int row, int col, int width, Span<float> scratch, Span<byte> data)
    {
        for (var k = 0; k < slab.LevelCount; k++)
        {
            CopyLevel(slab.LevelSpan(k), row, col, width, scratch);
            if (!Encode(scratch, data.Slice(k * BlockBytes, BlockBytes)))
            {
                return false;
            }
        }

        return true;
    }

    private static void CopyLevel(ReadOnlySpan<float> source, int row, int col, int width, Span<float> output)
    {
        for (var y = 0; y < TileScheme.TileHeight; y++)
        {
            source.Slice((row + y) * width + col, TileScheme.TileWidth).CopyTo(output[(y * TileScheme.TileWidth)..]);
        }
    }

    internal static void WriteRaw(FieldSlab slab, int row, int col, int width, Span<byte> data)
    {
        var values = MemoryMarshal.Cast<byte, float>(data);
        for (var k = 0; k < slab.LevelCount; k++)
        {
            CopyLevel(slab.LevelSpan(k), row, col, width, values[(k * TileScheme.TileWidth * TileScheme.TileHeight)..]);
        }

        foreach (ref var value in values)
        {
            if (BitConverter.SingleToInt32Bits(value) == int.MinValue)
            {
                value = 0f;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool Encode(ReadOnlySpan<float> source, Span<byte> block)
    {
        var min = float.PositiveInfinity;
        var exponent = int.MaxValue;
        foreach (var value in source)
        {
            var bits = BitConverter.SingleToInt32Bits(value);
            if (!float.IsFinite(value))
            {
                return false;
            }

            if (value < min)
            {
                min = value;
            }

            if (value != 0)
            {
                var e = (bits >> 23) & 255;
                // The lowest set bit gives the finest required power-of-two unit.
                var significand = (bits & 0x7fffff) | (e == 0 ? 0 : 1 << 23);
                exponent = Math.Min(exponent, Math.Max(1, e) - 150 + BitOperations.TrailingZeroCount(significand));
            }
        }

        min = min == 0 ? 0f : min;
        var step = exponent == int.MaxValue ? 1f : MathF.ScaleB(1f, exponent);
        BitConverter.TryWriteBytes(block, min);
        BitConverter.TryWriteBytes(block[4..], step);
        for (var i = 0; i < Cells; i++)
        {
            var value = source[i];
            var code = (int)((value - min) / step);
            if ((uint)code > ushort.MaxValue || min + code * step != value)
            {
                return false;
            }

            block[8 + i] = (byte)code;
            block[8 + Cells + i] = (byte)(code >> 8);
        }

        return true;
    }
}
