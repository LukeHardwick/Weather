using Weather.Core;

namespace Weather.Tests;

public sealed class TileCodecTests
{
    private static readonly CellRange Range = new(0, 31, 0, 31);

    [Fact]
    public void PacksIndependentLevelsIncludingTopCodesAndSubnormals()
    {
        var codes = new float[1024];
        codes[0] = -0f;
        codes[1] = 1;
        codes[2] = 65534;
        codes[1023] = 65535;
        var tiny = new float[1024];
        tiny[1] = float.Epsilon;
        tiny[2] = -float.Epsilon;
        float[][] source = [codes, tiny, Enumerable.Repeat(-3.5f, 1024).ToArray(), new float[1024]];
        using var slab = TestSlabs.Make(Range, source);
        using var batch = TileBuilder.Build(slab);
        var data = Assert.Single(batch.Tiles).Data.Span;
        Assert.Equal(4 * 2056, data.Length);
        Assert.Equal(0, BitConverter.ToInt32(data));
        Assert.Equal(254, data[8 + 2]);
        Assert.Equal(255, data[8 + 1024 + 2]);
        Assert.Equal(255, data[8 + 1023]);
        Assert.Equal(255, data[8 + 1024 + 1023]);
        CheckValues(data, source);
    }

    [Theory]
    [InlineData(65536f)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    [InlineData(float.NaN)]
    [InlineData(float.MaxValue)]
    public void LastLevelFailureRewritesEveryLevelAsRaw(float invalid)
    {
        var first = Enumerable.Repeat(-0f, 1024).ToArray();
        first[0] = 5f;
        var last = new float[1024];
        last[1] = 1f;
        last[^1] = invalid;
        if (float.IsNaN(invalid))
        {
            last[0] = BitConverter.Int32BitsToSingle(0x7fc00012);
            last[1] = BitConverter.Int32BitsToSingle(0x7fc00034);
        }

        using var slab = TestSlabs.Make(Range, first, last);
        using var batch = TileBuilder.Build(slab);
        var data = Assert.Single(batch.Tiles).Data.Span;
        Assert.Equal(8192, data.Length);
        Assert.Equal(0, BitConverter.ToInt32(data[4..]));
        CheckValues(data, [first, last]);
    }

    private static void CheckValues(ReadOnlySpan<byte> data, float[][] source)
    {
        var codec = new TileCodec(source.Length, data);
        var decoded = new float[1024];
        for (var levelIndex = 0; levelIndex < source.Length; levelIndex++)
        {
            codec.DecodeLevel(levelIndex, decoded);
            for (var cellIndex = 0; cellIndex < decoded.Length; cellIndex++)
            {
                var expectedBits = BitConverter.SingleToInt32Bits(source[levelIndex][cellIndex] == 0 ? 0f : source[levelIndex][cellIndex]);
                Assert.Equal(expectedBits, BitConverter.SingleToInt32Bits(decoded[cellIndex]));
                Assert.Equal(expectedBits, BitConverter.SingleToInt32Bits(codec.ReadCell(levelIndex, cellIndex)));
            }
        }
    }

    [Fact]
    public void VerificationRequiresCanonicalStoredZero()
    {
        Assert.True(Weather.Ingest.Verifier.MatchesSource(0f, -0f));
        Assert.False(Weather.Ingest.Verifier.MatchesSource(-0f, 0f));
        Assert.False(Weather.Ingest.Verifier.MatchesSource(-0f, -0f));
    }

    [Fact]
    public void InvalidShapesAreRejected()
    {
        var bytes = new byte[4096];
        Assert.Throws<InvalidDataException>(() => new TileCodec(0, bytes));
        Assert.Throws<InvalidDataException>(() => new TileCodec(2, new byte[4113]));
        Assert.Throws<InvalidDataException>(() => new TileCodec(2, new byte[4111]));
        Assert.Throws<InvalidDataException>(() => new TileCodec(1, new byte[4095]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TileCodec(1, bytes).ReadCell(0, 1024));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TileCodec(1, bytes).DecodeLevel(1, new float[1024]));
    }

    [Fact]
    public void MixedBatchAccountsForFallbackAndReleasesPooledStorage()
    {
        var range = new CellRange(0, 31, 0, 63);
        var values = new float[2048];
        values[32] = float.NaN;
        using var slab = TestSlabs.Make(range, values);
        using var batch = TileBuilder.Build(slab);
        Assert.Equal(2056 + 4096, batch.TotalDataBytes);
        Assert.Equal(2056, batch.Tiles[0].Data.Length);
        Assert.Equal(4096, batch.Tiles[1].Data.Length);
        batch.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = batch.TotalDataBytes);
    }
}
