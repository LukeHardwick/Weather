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
        var r = GlobalGrid.RangeFor(BoundingBox.MissionLand);
        Assert.True(GlobalGrid.Lat(r.I0) >= 17 && GlobalGrid.Lat(r.I0 - 1) < 17);
        Assert.True(GlobalGrid.Lat(r.I1) <= 43 && GlobalGrid.Lat(r.I1 + 1) > 43);
        Assert.True(GlobalGrid.Lon(r.J0) >= -64 && GlobalGrid.Lon(r.J0 - 1) < -64);
        Assert.True(GlobalGrid.Lon(r.J1) <= -32 && GlobalGrid.Lon(r.J1 + 1) > -32);

        var aligned = TileScheme.AlignToTiles(r);
        Assert.Equal(new CellRange(1120, 1439, 800, 1055), aligned);
    }

    [Fact]
    public void Fractional_WrapsLongitude()
    {
        Assert.Equal(GlobalGrid.Fractional(10, -170).J, GlobalGrid.Fractional(10, 190).J, 6);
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
        var range = new CellRange(0, 31, 0, 63);
        using var slab = TestSlabs.Make(range, new float[2048], [.. Enumerable.Range(0, 2048).Select(n => (float)n)]);
        using var batch = TileBuilder.Build(range, slab);
        Assert.Equal(2, batch.Count);
        var right = batch.Tiles.Single(t => t.TileX == 1);
        Assert.Equal(96f, new TileCodec(2, right.Data.Span).ReadCell(1, 32));
        Assert.Equal(1056, TileScheme.ValueIndex(1, 1, 0));
    }

    [Fact]
    public void TileSchemeClipsAtTileBoundaries()
    {
        Assert.Equal(((short)1, (short)2, 1, 0), TileScheme.Locate(33, 64));
        var area = new CellRange(31, 31, 31, 32);
        Assert.Equal((0, 0, 0, 1), TileScheme.TileRange(area));
        var dst = new float[2];
        var tile = Enumerable.Range(0, 1024).Select(i => (float)i).ToArray();
        TileScheme.CopyLevelIntoArea(0, 0, tile, area, dst);
        TileScheme.CopyLevelIntoArea(0, 1, tile, area, dst);
        Assert.Equal([1023f, 992f], dst);
    }

    [Fact]
    public void TileBatch_ThrowsAfterDispose_AndAllowsDoubleDispose()
    {
        var range = new CellRange(0, 31, 0, 31);
        using var slab = TestSlabs.Make(range, new float[1024]);
        var batch = TileBuilder.Build(range, slab);
        Assert.Equal(2056, batch.TotalDataBytes);
        batch.Dispose();
        batch.Dispose();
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
        var range = new CellRange(0, 31, 0, 95);
        using var slab = TestSlabs.Make(range, new float[3072]);
        using var single = TileBuilder.Build(range, slab);
        Assert.Equal(3, single.Count);
        using var empty = TileBuilder.Build(new CellRange(0, -1, 0, -1), slab);
        Assert.Empty(empty.Tiles);
        Assert.Throws<ArgumentOutOfRangeException>(() => TileBuilder.Build(new CellRange(4, 0, 4, 0), slab));
        Assert.Throws<ArgumentException>(() => TileBuilder.Build(new CellRange(1, 32, 0, 95), slab));
        Assert.Throws<ArgumentException>(() => TileBuilder.Build(new CellRange(0, 31, 0, 31), slab));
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
        Assert.Throws<ArgumentOutOfRangeException>(() => GlobalGrid.RangeFor(new BoundingBox(double.NaN, 10, 0, 10)));
        Assert.Throws<ArgumentOutOfRangeException>(() => GlobalGrid.RangeFor(new BoundingBox(0, double.PositiveInfinity, 0, 10)));
    }
}
