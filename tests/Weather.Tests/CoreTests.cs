using System.Buffers;
using Weather.Core;

namespace Weather.Tests;

internal static class TestSlabs
{
    public static FieldSlab Make(CellRange range, params float[][] levels)
    {
        var cells = range.Rows * range.Cols;
        var rented = ArrayPool<float>.Shared.Rent(levels.Length * cells);
        for (var k = 0; k < levels.Length; k++)
        {
            levels[k].CopyTo(rented.AsSpan(k * cells, cells));
        }

        var levelType = levels.Length > 1 ? LevelType.Pressure : LevelType.SingleLevel;
        var coords = levels.Length > 1 ? Enumerable.Range(1, levels.Length).Select(i => i * 100f).ToArray() : [];
        var info = new FieldInfo("v", "v", null, "1", null, levelType, coords, range.Rows, range.Cols);
        return new FieldSlab(info, range, levels.Length, cells, rented);
    }
}

public class WindTests
{
    [Theory]
    [InlineData(10, 0, 0, -10)]    // wind from the north blows southward
    [InlineData(10, 90, -10, 0)]   // wind from the east blows westward
    [InlineData(5, 225, 3.5355, 3.5355)]
    public void ToComponents_UsesMeteorologicalConvention(float speed, float dir, double u, double v)
    {
        var (cu, cv) = Wind.ToComponents(speed, dir);
        Assert.Equal(u, cu, 3);
        Assert.Equal(v, cv, 3);
    }

    [Fact]
    public void RoundTrip_HandlesDirectionWrapAround()
    {
        var (u, v) = Wind.ToComponents(12, 355);
        var (speed, dir) = Wind.FromComponents(u, v);
        Assert.Equal(12, speed, 3);
        Assert.Equal(355, dir, 3);
    }

    [Fact]
    public void ToComponentsInPlace_MatchesOutOfPlaceAndScalar()
    {
        float[] speedOrig = [0f, 10f, 10f, 5f, 12.5f, 33.3f, float.NaN, 10f, 10f];
        float[] dirOrig = [0f, 0f, 90f, 225f, 355f, 180f, 45f, float.NaN, float.PositiveInfinity];

        var uOut = new float[speedOrig.Length];
        var vOut = new float[speedOrig.Length];
        Wind.ToComponents(speedOrig, dirOrig, uOut, vOut);

        var speedInPlace = (float[])speedOrig.Clone();
        var dirInPlace = (float[])dirOrig.Clone();
        Wind.ToComponentsInPlace(speedInPlace, dirInPlace);

        for (var i = 0; i < speedOrig.Length; i++)
        {
            Assert.Equal(uOut[i], speedInPlace[i]);
            Assert.Equal(vOut[i], dirInPlace[i]);
            if (float.IsFinite(speedOrig[i]) && float.IsFinite(dirOrig[i]))
            {
                var (su, sv) = Wind.ToComponents(speedOrig[i], dirOrig[i]);
                Assert.Equal(su, speedInPlace[i], 1e-4f);
                Assert.Equal(sv, dirInPlace[i], 1e-4f);
            }
            else
            {
                Assert.True(float.IsNaN(speedInPlace[i]));
                Assert.True(float.IsNaN(dirInPlace[i]));
            }
        }
    }

    [Fact]
    public void ToComponents_HandlesSwappedAliasOutputs()
    {
        const int N = 67;
        var speedOrig = Enumerable.Range(0, N).Select(i => (i % 25) * 0.7f + 0.5f).ToArray();
        var dirOrig = Enumerable.Range(0, N).Select(i => (i * 19.3f) % 360f).ToArray();
        var expectedU = new float[N];
        var expectedV = new float[N];
        Wind.ToComponents(speedOrig, dirOrig, expectedU, expectedV);

        // Write u into dir and v into speed: exercises SIMD-width v.Overlaps(speed) staging path.
        var speedBuf = (float[])speedOrig.Clone();
        var dirBuf = (float[])dirOrig.Clone();
        Wind.ToComponents(speedBuf, dirBuf, dirBuf, speedBuf);

        Assert.Equal(expectedU, dirBuf);
        Assert.Equal(expectedV, speedBuf);
    }

    [Fact]
    public void ToComponentsInPlace_RejectsOverlappingBuffers()
    {
        var buf = new float[16];
        Assert.Throws<ArgumentException>(() => Wind.ToComponentsInPlace(buf, buf));
        Assert.Throws<ArgumentException>(() => Wind.ToComponentsInPlace(buf.AsSpan(0, 8), buf.AsSpan(2, 8)));
    }

    [Fact]
    public void ToComponents_HandlesSimdWidthPartialOverlapBetweenUAndSpeed()
    {
        // 67 elements (> AVX2/NEON vector widths) with u offset +1 from speed: catches forward-loop clobbering.
        const int N = 67;
        var speedOrig = Enumerable.Range(0, N).Select(i => (i % 25) * 0.7f + 0.5f).ToArray();
        var dirOrig = Enumerable.Range(0, N).Select(i => (i * 19.3f) % 360f).ToArray();
        var expectedU = new float[N];
        var expectedV = new float[N];
        Wind.ToComponents(speedOrig, dirOrig, expectedU, expectedV);

        var shared = new float[N + 1];
        speedOrig.CopyTo(shared.AsSpan(0, N));
        var vOut = new float[N];
        Wind.ToComponents(shared.AsSpan(0, N), dirOrig, shared.AsSpan(1, N), vOut);

        Assert.Equal(expectedU, shared.AsSpan(1, N).ToArray());
        Assert.Equal(expectedV, vOut);
    }

    [Fact]
    public void ToComponents_RejectsOverlappingOutputs_AndHandlesEmpty()
    {
        var speed = new float[16];
        var dir = new float[16];
        var outBuf = new float[20];
        Assert.Throws<ArgumentException>(() => Wind.ToComponents(speed, dir, outBuf.AsSpan(0, 16), outBuf.AsSpan(4, 16)));

        // Empty spans (even sharing the same backing array) are a no-op.
        Wind.ToComponents([], [], [], []);
        Wind.ToComponentsInPlace([], []);
    }
}

public class GridTests
{
    [Fact]
    public void MissionLand_MapsToExpectedCells()
    {
        var grid = GlobalGrid.MetOfficeGlobal10km;
        var r = grid.RangeFor(BoundingBox.MissionLand);
        Assert.True(grid.Lat(r.I0) >= 17 && grid.Lat(r.I0 - 1) < 17);
        Assert.True(grid.Lat(r.I1) <= 43 && grid.Lat(r.I1 + 1) > 43);
        Assert.True(grid.Lon(r.J0) >= -64 && grid.Lon(r.J0 - 1) < -64);
        Assert.True(grid.Lon(r.J1) <= -32 && grid.Lon(r.J1 + 1) > -32);

        var aligned = TileScheme.Default.AlignToTiles(r, grid);
        Assert.Equal(new CellRange(1136, 1423, 816, 1055), aligned);
    }

    [Fact]
    public void Fractional_WrapsLongitude()
    {
        var grid = GlobalGrid.MetOfficeGlobal10km;
        Assert.Equal(grid.Fractional(10, -170).J, grid.Fractional(10, 190).J, 6);
    }
}

public class FileNameTests
{
    [Fact]
    public void Parses_ReferenceTime_Lead_AndParameter()
    {
        var f = MetOfficeFileName.TryParse("/data/x/20261202T0600Z-PT0006H00M-temperature_on_pressure_levels.nc")!;
        Assert.Equal(new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc), f.ReferenceTime);
        Assert.Equal(6, f.LeadHours);
        Assert.Equal("temperature_on_pressure_levels", f.ParameterCode);
    }

    [Fact]
    public void Keeps_PeriodSuffix_InParameterCode()
    {
        var f = MetOfficeFileName.TryParse("20261202T0100Z-PT0001H00M-precipitation_accumulation-PT01H.nc")!;
        Assert.Equal("precipitation_accumulation-PT01H", f.ParameterCode);
    }

    [Fact]
    public void Ignores_OtherFiles() => Assert.Null(MetOfficeFileName.TryParse("notes.nc"));
}

public class TileBuilderTests
{
    [Fact]
    public void Tile_HoldsLeadLevelRowColumn_InOrder()
    {
        var scheme = new TileScheme(2, 2, 6);
        var range = new CellRange(0, 1, 0, 3); // 2 rows x 4 cols -> two tiles side by side
        // value = lead*1000 + level*100 + row*10 + col
        float[][] Field(int lead) => [.. Enumerable.Range(0, 2).Select(k =>
            Enumerable.Range(0, 8).Select(n => (float)(lead * 1000 + k * 100 + n / 4 * 10 + n % 4)).ToArray())];
        using var batch = TileBuilder.Build(scheme, range, [0, 1], [Field(0), Field(1)]);

        Assert.Equal(2, batch.Count);
        var right = batch.Tiles.Single(t => t.TileX == 1);
        // index = ((lead * levels + level) * 2 + y) * 2 + x ; lead 1, level 1, y 1, x 0 -> col 2
        Assert.Equal(1112f, TileData.Values(right.Data.Span)[scheme.ValueIndex(1, 2, 1, 1, 0)]);
        Assert.Equal(((1 * 2 + 1) * 2 + 1) * 2 + 0, scheme.ValueIndex(1, 2, 1, 1, 0));
    }

    [Fact]
    public void Tile_KeepsValuesExactly_IncludingNaNAndInfinity()
    {
        var scheme = new TileScheme(2, 2, 6);
        var range = new CellRange(0, 1, 0, 1);
        float[] field = [1.23456789f, float.NaN, float.PositiveInfinity, float.NegativeInfinity];
        using var batch = TileBuilder.Build(scheme, range, [0], [[field]]);
        var tile = batch.Tiles.Single();

        Assert.Equal(field, TileData.Values(tile.Data.Span).ToArray());
        // Little-endian IEEE 754: 1.23456789f is 0x3F9E0652.
        Assert.Equal([0x52, 0x06, 0x9E, 0x3F], tile.Data.Span[..4].ToArray());
    }

    [Fact]
    public void TileBatch_ThrowsAfterDispose_AndAllowsDoubleDispose()
    {
        var scheme = new TileScheme(2, 2, 6);
        var range = new CellRange(0, 1, 0, 1);
        var batch = TileBuilder.Build(scheme, range, [0], [[[1f, 2f, 3f, 4f]]]);
        Assert.Equal(16, batch.TotalDataBytes);

        batch.Dispose();
        batch.Dispose(); // idempotent

        Assert.Throws<ObjectDisposedException>(() => _ = batch.Tiles);
        Assert.Throws<ObjectDisposedException>(() => _ = batch.Count);
        Assert.Throws<ObjectDisposedException>(() => _ = batch.TotalDataBytes);
    }

    [Fact]
    public void FieldSlab_BuildMatchesJaggedArrays_AndThrowsAfterDispose()
    {
        var scheme = new TileScheme(2, 2, 6);
        var range = new CellRange(0, 1, 0, 3); // 2 rows x 4 cols = 8 cells/level
        float[] level0 = [1, 2, 3, 4, 5, 6, 7, 8];
        float[] level1 = [101, 102, 103, 104, 105, 106, 107, 108];
        var slab = TestSlabs.Make(range, level0, level1);

        using var fromSlab = TileBuilder.Build(scheme, range, [0], [slab]);
        using var fromJagged = TileBuilder.Build(scheme, range, [0], [[level0, level1]]);

        Assert.Equal(fromJagged.Count, fromSlab.Count);
        for (var i = 0; i < fromJagged.Count; i++)
        {
            Assert.Equal(fromJagged.Tiles[i].TileY, fromSlab.Tiles[i].TileY);
            Assert.Equal(fromJagged.Tiles[i].TileX, fromSlab.Tiles[i].TileX);
            Assert.Equal(fromJagged.Tiles[i].Data.ToArray(), fromSlab.Tiles[i].Data.ToArray());
        }

        slab.Dispose();
        slab.Dispose(); // idempotent
        Assert.Throws<ObjectDisposedException>(() => _ = slab.LevelSpan(0));
        Assert.Throws<ObjectDisposedException>(() => _ = slab.Level(0));
    }

    [Fact]
    public void TileBuilder_SplitsAcrossMultipleSlabs_AndValidatesArguments()
    {
        var scheme = new TileScheme(2, 2, 6);
        var range = new CellRange(0, 1, 0, 5); // 3 tiles, 16 bytes each
        float[] field = Enumerable.Range(1, 12).Select(i => (float)i).ToArray();

        // Cap each slab at 32 bytes -> 2 tiles in slab 0 (offsets 0, 16) + 1 tile in slab 1 (offset 0).
        using var multi = TileBuilder.Build(scheme, range, [0], [[field]], maxSlabBytes: 32);
        // Cap below a single tile's size -> still 1 tile per slab (no divide-by-zero).
        using var undersized = TileBuilder.Build(scheme, range, [0], [[field]], maxSlabBytes: 8);
        using var single = TileBuilder.Build(scheme, range, [0], [[field]]);

        Assert.Equal(2, multi.SlabCount);
        Assert.Equal(3, undersized.SlabCount);
        Assert.Equal(1, single.SlabCount);
        Assert.Equal(single.TotalDataBytes, multi.TotalDataBytes);
        for (var i = 0; i < single.Count; i++)
        {
            Assert.Equal(single.Tiles[i].TileY, multi.Tiles[i].TileY);
            Assert.Equal(single.Tiles[i].TileX, multi.Tiles[i].TileX);
            Assert.Equal(single.Tiles[i].Data.ToArray(), multi.Tiles[i].Data.ToArray());
            Assert.Equal(single.Tiles[i].Data.ToArray(), undersized.Tiles[i].Data.ToArray());
        }

        // Empty leads or empty range return an empty batch without renting slabs.
        var empty = TileBuilder.Build(scheme, range, [], Array.Empty<float[][]>());
        Assert.Equal(0, empty.Count);
        Assert.Equal(0, empty.SlabCount);
        Assert.Equal(0, empty.TotalDataBytes);
        empty.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = empty.Tiles);

        using var emptyRange = TileBuilder.Build(scheme, new CellRange(0, -1, 0, -1), [0], [[field]]);
        Assert.Equal(0, emptyRange.Count);

        // Argument validation: bad slab size, mismatched leads/levels/cells, unaligned/inverted range.
        Assert.Throws<ArgumentOutOfRangeException>(() => TileBuilder.Build(scheme, range, [0], [[field]], maxSlabBytes: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => TileBuilder.Build(scheme, new CellRange(4, 0, 4, 0), [0], [[field]]));
        Assert.Throws<ArgumentException>(() => TileBuilder.Build(scheme, new CellRange(1, 2, 0, 5), [0], [[field]]));
        Assert.Throws<ArgumentException>(() => TileBuilder.Build(scheme, range, [0, 60], [[field]]));
        Assert.Throws<ArgumentException>(() => TileBuilder.Build(scheme, range, [0, 60], [[field], [field, field]]));
        Assert.Throws<ArgumentException>(() => TileBuilder.Build(scheme, range, [0], [[field[..8]]]));
    }

    [Fact]
    public void FieldSlab_ThrowsOnOutOfRangeLevelIndex()
    {
        using var slab = TestSlabs.Make(new CellRange(0, 1, 0, 1), [1f, 2f, 3f, 4f]);

        Assert.Throws<ArgumentOutOfRangeException>(() => _ = slab.LevelSpan(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = slab.LevelSpan(1));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = slab.Level(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = slab.Level(1));
    }
}
