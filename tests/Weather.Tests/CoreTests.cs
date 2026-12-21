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
        Assert.Equal(new CellRange(1120, 1439, 800, 1055), aligned);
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
    public void Tile_HoldsLevelRowColumn_InOrder()
    {
        var scheme = new TileScheme(2, 2);
        var range = new CellRange(0, 1, 0, 3); // 2 rows x 4 cols -> two tiles side by side
        // value = level*100 + row*10 + col
        using var slab = TestSlabs.Make(range, [.. Enumerable.Range(0, 2).Select(k =>
            Enumerable.Range(0, 8).Select(n => (float)(k * 100 + n / 4 * 10 + n % 4)).ToArray())]);
        using var batch = TileBuilder.Build(scheme, range, slab);

        Assert.Equal(2, batch.Count);
        var right = batch.Tiles.Single(t => t.TileX == 1);
        // index = (level * 2 + y) * 2 + x ; level 1, y 1, x 0 -> col 2
        Assert.Equal(112f, new TileCodec(scheme, 2, right.Data.Span).ReadCell(1, 2));
        Assert.Equal((1 * 2 + 1) * 2 + 0, scheme.ValueIndex(1, 1, 0));
    }

    [Fact]
    public void TileScheme_Locate_TileRange_AndCopyLevelIntoArea_ClipCorrectly()
    {
        var scheme = new TileScheme(2, 2);
        Assert.Equal(((short)1, (short)2, 1, 0), scheme.Locate(3, 4));
        Assert.Equal((0, 1, 0, 1), scheme.TileRange(new CellRange(1, 2, 1, 2)));

        // Copy tile (0,0) = [1,2; 3,4] and tile (0,1) = [5,6; 7,8] into a clipped 1x2 area (row 1, cols 1..2).
        var area = new CellRange(1, 1, 1, 2);
        var dst = new float[area.Rows * area.Cols];
        scheme.CopyLevelIntoArea(0, 0, [1f, 2f, 3f, 4f], area, dst);
        scheme.CopyLevelIntoArea(0, 1, [5f, 6f, 7f, 8f], area, dst);
        Assert.Equal([4f, 7f], dst);
    }

    [Fact]
    public void Tile_KeepsValuesExactly_IncludingNaNAndInfinity()
    {
        var scheme = new TileScheme(2, 2);
        var range = new CellRange(0, 1, 0, 1);
        float[] field = [1.23456789f, float.NaN, float.PositiveInfinity, float.NegativeInfinity];
        using var slab = TestSlabs.Make(range, field);
        using var batch = TileBuilder.Build(scheme, range, slab);
        var tile = batch.Tiles.Single();

        var decoded = new float[4];
        new TileCodec(scheme, 1, tile.Data.Span).DecodeLevel(0, decoded);
        Assert.Equal(field, decoded);
        // Little-endian IEEE 754: 1.23456789f is 0x3F9E0652.
        Assert.Equal([0x52, 0x06, 0x9E, 0x3F], tile.Data.Span[..4].ToArray());
    }

    [Fact]
    public void TileBatch_ThrowsAfterDispose_AndAllowsDoubleDispose()
    {
        var scheme = new TileScheme(2, 2);
        var range = new CellRange(0, 1, 0, 1);
        using var slab = TestSlabs.Make(range, [1f, 2f, 3f, 4f]);
        var batch = TileBuilder.Build(scheme, range, slab);
        Assert.Equal(16, batch.TotalDataBytes);

        batch.Dispose();
        batch.Dispose(); // idempotent

        Assert.Throws<ObjectDisposedException>(() => _ = batch.Tiles);
        Assert.Throws<ObjectDisposedException>(() => _ = batch.Count);
        Assert.Throws<ObjectDisposedException>(() => _ = batch.TotalDataBytes);
    }

    [Fact]
    public void FieldSlab_ThrowsAfterDispose_AndAllowsDoubleDispose()
    {
        var range = new CellRange(0, 1, 0, 3);
        var slab = TestSlabs.Make(range, [1, 2, 3, 4, 5, 6, 7, 8], [101, 102, 103, 104, 105, 106, 107, 108]);

        slab.Dispose();
        slab.Dispose(); // idempotent
        Assert.Throws<ObjectDisposedException>(() => _ = slab.LevelSpan(0));
    }

    [Fact]
    public void TileBuilder_HandlesEmptyRange_AndValidatesArguments()
    {
        var scheme = new TileScheme(2, 2);
        var range = new CellRange(0, 1, 0, 5); // 3 tiles, 16 bytes each
        float[] field = Enumerable.Range(1, 12).Select(i => (float)i).ToArray();
        using var slab = TestSlabs.Make(range, field);
        using var shortSlab = TestSlabs.Make(new CellRange(0, 1, 0, 3), field[..8]);

        using var single = TileBuilder.Build(scheme, range, slab);
        Assert.Equal(3, single.Count);
        Assert.Equal(48, single.TotalDataBytes);

        // Empty range returns an empty batch without renting slabs.
        var emptyRange = TileBuilder.Build(scheme, new CellRange(0, -1, 0, -1), slab);
        Assert.Equal(0, emptyRange.Count);
        Assert.Equal(0, emptyRange.TotalDataBytes);
        emptyRange.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = emptyRange.Tiles);

        // Argument validation: mismatched cells, unaligned/inverted range.
        Assert.Throws<ArgumentOutOfRangeException>(() => TileBuilder.Build(scheme, new CellRange(4, 0, 4, 0), slab));
        Assert.Throws<ArgumentException>(() => TileBuilder.Build(scheme, new CellRange(1, 2, 0, 5), slab));
        Assert.Throws<ArgumentException>(() => TileBuilder.Build(scheme, range, shortSlab));
    }

    [Fact]
    public void FieldSlab_ThrowsOnOutOfRangeLevelIndex()
    {
        using var slab = TestSlabs.Make(new CellRange(0, 1, 0, 1), [1f, 2f, 3f, 4f]);

        Assert.Throws<ArgumentOutOfRangeException>(() => _ = slab.LevelSpan(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = slab.LevelSpan(1));
    }

    [Fact]
    public void MetOfficeFileName_TryParse_ReturnsNullOnInvalidDateOrOverflow()
    {
        Assert.Null(MetOfficeFileName.TryParse("/in/20261399T9999Z-PT0006H00M-temperature_at_screen_level.nc"));
        Assert.Null(MetOfficeFileName.TryParse("/in/20261202T0000Z-PT9999999999H00M-temperature_at_screen_level.nc"));
    }

    [Fact]
    public void GlobalGrid_RangeFor_RejectsNonFiniteCoordinates()
    {
        var grid = GlobalGrid.MetOfficeGlobal10km;
        Assert.Throws<ArgumentOutOfRangeException>(() => grid.RangeFor(new BoundingBox(double.NaN, 10, 0, 10)));
        Assert.Throws<ArgumentOutOfRangeException>(() => grid.RangeFor(new BoundingBox(0, double.PositiveInfinity, 0, 10)));
    }
}
