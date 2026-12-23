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
        var samplesDirectory = BenchServices.SamplesDir();
        _pressureFile = Directory.GetFiles(samplesDirectory, "*-temperature_on_pressure_levels.nc").First();
        _singleFile = Directory.GetFiles(samplesDirectory, "*temperature_at_screen_level.nc").First();

        _missionLand = TileScheme.AlignToTiles(GlobalGrid.RangeFor(BoundingBox.MissionLand));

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
        var world = new CellRange(0, GlobalGrid.LatitudeCount - 1, 0, GlobalGrid.LongitudeCount - 1);
        using var slab = NetCdfFieldReader.ReadSlab(_singleFile, world);
        return slab.LevelCount;
    }

    [Benchmark]
    public long TileBuilder_SingleLevelField_80Tiles()
    {
        using var batch = TileBuilder.Build(_singleSlab!);
        return batch.TotalDataBytes;
    }

    [Benchmark]
    public long TileBuilder_PressureField_80Tiles()
    {
        using var batch = TileBuilder.Build(_pressureSlab!);
        return batch.TotalDataBytes;
    }
}
