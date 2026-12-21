using Weather.Core;

namespace Weather.Tests;

public sealed class TileCodecTests
{
    private static readonly TileScheme Scheme = TileScheme.Default;

    [Fact]
    public void SmallSchemesStayRawAndInvalidShapesAreRejected()
    {
        var bytes = new byte[4096];
        var small = new TileScheme(2, 2);
        Assert.Equal(0f, new TileCodec(small, 1, bytes.AsSpan(0, 16)).ReadCell(0, 0));
        Assert.Throws<InvalidDataException>(() => new TileCodec(new TileScheme(16, 64), 1, new byte[2056]));
        Assert.Throws<InvalidDataException>(() => new TileCodec(new TileScheme(-32, -32), 1, bytes));
        Assert.Throws<InvalidDataException>(() => new TileCodec(Scheme, 0, bytes));
        Assert.Throws<InvalidDataException>(() => new TileCodec(Scheme, 2, new byte[4113]));
        Assert.Throws<InvalidDataException>(() => new TileCodec(Scheme, 2, new byte[4111]));
        Assert.Throws<InvalidDataException>(() => new TileCodec(Scheme, 1, new byte[4095]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TileCodec(Scheme, 1, bytes).ReadCell(0, 1024));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TileCodec(Scheme, 1, bytes).DecodeLevel(1, new float[1024]));
    }
}
