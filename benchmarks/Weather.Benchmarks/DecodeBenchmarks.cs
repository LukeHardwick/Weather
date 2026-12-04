using BenchmarkDotNet.Attributes;
using Weather.Core;

namespace Weather.Benchmarks;

/// <summary>CPU and GC cost of the non-mutating ingest steps that do not touch the database, on real files.</summary>
[MemoryDiagnoser]
public class DecodeBenchmarks
{
    private static readonly int[] SixLeads = [0, 60, 120, 180, 240, 300];

    private string _pressureFile = "";
    private string _singleFile = "";
    private CellRange _missionLand;
    private FieldSlab[] _pressureLeads = [];
    private FieldSlab[] _singleLeads = [];

    [GlobalSetup]
    public void Setup()
    {
        var dir = BenchServices.DataDir("SamplesDir", "samples");
        _pressureFile = Directory.GetFiles(dir, "*temperature_on_pressure_levels.nc").First();
        _singleFile = Directory.GetFiles(dir, "*temperature_at_screen_level.nc").First();

        var grid = GlobalGrid.MetOfficeGlobal10km;
        _missionLand = TileScheme.Default.AlignToTiles(grid.RangeFor(BoundingBox.MissionLand), grid);

        // Allocate 6 distinct slabs so TileBuilder benchmarks read the realistic 6-lead memory footprint (~61 MB / ~1.7 MB).
        _pressureLeads = Enumerable.Range(0, 6).Select(_ => NetCdfFieldReader.ReadSlab(_pressureFile, _missionLand)).ToArray();
        _singleLeads = Enumerable.Range(0, 6).Select(_ => NetCdfFieldReader.ReadSlab(_singleFile, _missionLand)).ToArray();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        foreach (var slab in _pressureLeads)
        {
            slab.Dispose();
        }

        foreach (var slab in _singleLeads)
        {
            slab.Dispose();
        }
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
    public long TileBuilder_SingleLevelBlock_270Tiles()
    {
        using var batch = TileBuilder.Build(TileScheme.Default, _missionLand, SixLeads, _singleLeads);
        return batch.TotalDataBytes;
    }

    [Benchmark]
    public long TileBuilder_PressureBlock_270Tiles()
    {
        using var batch = TileBuilder.Build(TileScheme.Default, _missionLand, SixLeads, _pressureLeads);
        return batch.TotalDataBytes;
    }
}
