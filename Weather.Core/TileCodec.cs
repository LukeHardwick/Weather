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
    private const int HeaderBytes = 2 * sizeof(float); // Minimum followed by step.
    public const int BlockBytes = HeaderBytes + sizeof(ushort) * Cells;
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

        return BitConverter.ToSingle(block) + BitConverter.ToSingle(block[sizeof(float)..]) * Code(block, index);
    }

    private static int Code(ReadOnlySpan<byte> block, int cellIndex) =>
        block[HeaderBytes + cellIndex] | (block[HeaderBytes + Cells + cellIndex] << 8);

    public void DecodeLevel(int level, scoped Span<float> destination)
    {
        var block = Level(level);
        var output = destination[..Cells];
        if (_stride == Cells * sizeof(float))
        {
            MemoryMarshal.Cast<byte, float>(block).CopyTo(output);
            return;
        }

        var minimum = BitConverter.ToSingle(block);
        var step = BitConverter.ToSingle(block[sizeof(float)..]);
        for (var cellIndex = 0; cellIndex < Cells; cellIndex++)
        {
            output[cellIndex] = minimum + step * Code(block, cellIndex);
        }
    }

    internal static bool TryPack(FieldSlab slab, int row, int col, int width, Span<float> scratch, Span<byte> data)
    {
        for (var levelIndex = 0; levelIndex < slab.LevelCount; levelIndex++)
        {
            CopyLevel(slab.LevelSpan(levelIndex), row, col, width, scratch);
            if (!Encode(scratch, data.Slice(levelIndex * BlockBytes, BlockBytes)))
            {
                return false;
            }
        }

        return true;
    }

    private static void CopyLevel(ReadOnlySpan<float> source, int row, int col, int width, Span<float> output)
    {
        for (var tileRow = 0; tileRow < TileScheme.TileHeight; tileRow++)
        {
            source.Slice((row + tileRow) * width + col, TileScheme.TileWidth).CopyTo(output[(tileRow * TileScheme.TileWidth)..]);
        }
    }

    internal static void WriteRaw(FieldSlab slab, int row, int col, int width, Span<byte> data)
    {
        var values = MemoryMarshal.Cast<byte, float>(data);
        for (var levelIndex = 0; levelIndex < slab.LevelCount; levelIndex++)
        {
            CopyLevel(slab.LevelSpan(levelIndex), row, col, width, values[(levelIndex * TileScheme.TileWidth * TileScheme.TileHeight)..]);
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
        var minimum = float.PositiveInfinity;
        var stepExponent = int.MaxValue;
        foreach (var value in source)
        {
            var bits = BitConverter.SingleToInt32Bits(value);
            if (!float.IsFinite(value))
            {
                return false;
            }

            if (value < minimum)
            {
                minimum = value;
            }

            if (value != 0)
            {
                var biasedExponent = (bits >> 23) & 255;
                // The lowest set bit gives the finest required power-of-two unit.
                var significand = (bits & 0x7fffff) | (biasedExponent == 0 ? 0 : 1 << 23);
                // Remove the float32 exponent bias and the 23 fraction bits. Subnormals use exponent 1.
                var unitExponent = Math.Max(1, biasedExponent) - 127 - 23;
                stepExponent = Math.Min(stepExponent, unitExponent + BitOperations.TrailingZeroCount(significand));
            }
        }

        minimum = minimum == 0 ? 0f : minimum;
        var step = stepExponent == int.MaxValue ? 1f : MathF.ScaleB(1f, stepExponent);
        BitConverter.TryWriteBytes(block, minimum);
        BitConverter.TryWriteBytes(block[sizeof(float)..], step);
        for (var cellIndex = 0; cellIndex < Cells; cellIndex++)
        {
            var value = source[cellIndex];
            var code = (int)((value - minimum) / step);
            if ((uint)code > ushort.MaxValue || minimum + code * step != value)
            {
                return false;
            }

            block[HeaderBytes + cellIndex] = (byte)code;
            block[HeaderBytes + Cells + cellIndex] = (byte)(code >> 8);
        }

        return true;
    }
}
