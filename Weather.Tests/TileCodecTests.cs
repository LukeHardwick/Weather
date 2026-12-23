using Weather.Core;

namespace Weather.Tests;

public sealed class TileCodecTests
{
    private static readonly CellRange Range = new(0, 31, 0, 31);

    [Test]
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
        var data = batch.Tiles.Single().Data.Span;
        Assert.That(data.Length, Is.EqualTo(4 * 2056));
        Assert.That(BitConverter.ToInt32(data), Is.EqualTo(0));
        Assert.That(data[8 + 2], Is.EqualTo(254));
        Assert.That(data[8 + 1024 + 2], Is.EqualTo(255));
        Assert.That(data[8 + 1023], Is.EqualTo(255));
        Assert.That(data[8 + 1024 + 1023], Is.EqualTo(255));
        CheckValues(data, source);
    }

    [TestCase(65536f)]
    [TestCase(float.PositiveInfinity)]
    [TestCase(float.NegativeInfinity)]
    [TestCase(float.NaN)]
    [TestCase(float.MaxValue)]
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
        var data = batch.Tiles.Single().Data.Span;
        Assert.That(data.Length, Is.EqualTo(8192));
        Assert.That(BitConverter.ToInt32(data[4..]), Is.EqualTo(0));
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
                Assert.That(BitConverter.SingleToInt32Bits(decoded[cellIndex]), Is.EqualTo(expectedBits));
                Assert.That(BitConverter.SingleToInt32Bits(codec.ReadCell(levelIndex, cellIndex)), Is.EqualTo(expectedBits));
            }
        }
    }

    [Test]
    public void VerificationRequiresCanonicalStoredZero()
    {
        Assert.That(Weather.Ingest.Verifier.MatchesSource(0f, -0f), Is.True);
        Assert.That(Weather.Ingest.Verifier.MatchesSource(-0f, 0f), Is.False);
        Assert.That(Weather.Ingest.Verifier.MatchesSource(-0f, -0f), Is.False);
    }

    [Test]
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

    [Test]
    public void MixedBatchAccountsForFallbackAndReleasesPooledStorage()
    {
        var range = new CellRange(0, 31, 0, 63);
        var values = new float[2048];
        values[32] = float.NaN;
        using var slab = TestSlabs.Make(range, values);
        using var batch = TileBuilder.Build(slab);
        Assert.That(batch.TotalDataBytes, Is.EqualTo(2056 + 4096));
        Assert.That(batch.Tiles[0].Data.Length, Is.EqualTo(2056));
        Assert.That(batch.Tiles[1].Data.Length, Is.EqualTo(4096));
        batch.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = batch.TotalDataBytes);
    }
}
