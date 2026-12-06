using BenchmarkDotNet.Attributes;
using Weather.Core;

namespace Weather.Benchmarks;

/// <summary>CPU and GC cost of the non-mutating ingest steps that do not touch the database, on real files.</summary>
[MemoryDiagnoser]
public class DecodeBenchmarks
{
    private string _pressureFile = "";
    private string _singleFile = "";
    private CellRange _missionLand;
    private FieldSlab? _pressureSlab;
    private FieldSlab? _singleSlab;

    [GlobalSetup]
    public void Setup()
    {
        var dir = BenchServices.DataDir("SamplesDir", "samples");
        _pressureFile = Directory.GetFiles(dir, "*temperature_on_pressure_levels.nc").First();
        _singleFile = Directory.GetFiles(dir, "*temperature_at_screen_level.nc").First();

        var grid = GlobalGrid.MetOfficeGlobal10km;
        _missionLand = TileScheme.Default.AlignToTiles(grid.RangeFor(BoundingBox.MissionLand), grid);

        _pressureSlab = NetCdfFieldReader.ReadSlab(_pressureFile, _missionLand);
        _singleSlab = NetCdfFieldReader.ReadSlab(_singleFile, _missionLand);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _pressureSlab?.Dispose();
        _singleSlab?.Dispose();
    }

    [Benchmark]
    public int PureHdf_ReadMissionLand_SingleLevelFile()
    {
        using var slab = NetCdfFieldReader.ReadSlab(_singleFile, _missionLand);
        return slab.LevelCount;
    }

    [Benchmark]
    public int PureHdf_ReadMissionLand_37LevelFile()
    {
        using var slab = NetCdfFieldReader.ReadSlab(_pressureFile, _missionLand);
        return slab.LevelCount;
    }

    [Benchmark]
    public int PureHdf_ReadWholeWorld_SingleLevelFile()
    {
        using var slab = NetCdfFieldReader.ReadSlab(_singleFile, new CellRange(0, 1919, 0, 2559));
        return slab.LevelCount;
    }

    [Benchmark]
    public long TileBuilder_SingleLevelField_80Tiles()
    {
        using var batch = TileBuilder.Build(TileScheme.Default, _missionLand, _singleSlab!);
        return batch.TotalDataBytes;
    }

    [Benchmark]
    public long TileBuilder_PressureField_80Tiles()
    {
        using var batch = TileBuilder.Build(TileScheme.Default, _missionLand, _pressureSlab!);
        return batch.TotalDataBytes;
    }
}
