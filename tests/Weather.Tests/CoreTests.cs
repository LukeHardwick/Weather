using Weather.Core;

namespace Weather.Tests;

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
        var tiles = TileBuilder.Build(scheme, range, [0, 1], [Field(0), Field(1)]);

        Assert.Equal(2, tiles.Count);
        var right = tiles.Single(t => t.TileX == 1);
        // index = ((lead * levels + level) * 2 + y) * 2 + x ; lead 1, level 1, y 1, x 0 -> col 2
        Assert.Equal(1112f, TileData.Values(right.Data)[scheme.ValueIndex(1, 2, 1, 1, 0)]);
        Assert.Equal(((1 * 2 + 1) * 2 + 1) * 2 + 0, scheme.ValueIndex(1, 2, 1, 1, 0));
    }

    [Fact]
    public void Tile_KeepsValuesExactly_IncludingNaNAndInfinity()
    {
        var scheme = new TileScheme(2, 2, 6);
        var range = new CellRange(0, 1, 0, 1);
        float[] field = [1.23456789f, float.NaN, float.PositiveInfinity, float.NegativeInfinity];
        var tile = TileBuilder.Build(scheme, range, [0], [[field]]).Single();

        Assert.Equal(field, TileData.Values(tile.Data).ToArray());
        // Little-endian IEEE 754: 1.23456789f is 0x3F9E0652.
        Assert.Equal([0x52, 0x06, 0x9E, 0x3F], tile.Data[..4]);
    }
}
