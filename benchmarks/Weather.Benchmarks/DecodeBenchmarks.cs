using BenchmarkDotNet.Attributes;
using Weather.Core;

namespace Weather.Benchmarks;

/// <summary>CPU cost of the ingest steps that do not touch the database, on real files.</summary>
[MemoryDiagnoser]
public class DecodeBenchmarks
{
    private string _pressureFile = "";
    private string _singleFile = "";
    private CellRange _missionLand;
    private List<float[][]> _pressureLeads = [];

    [GlobalSetup]
    public void Setup()
    {
        var dir = BenchServices.DataDir("SamplesDir", "samples");
        _pressureFile = Directory.GetFiles(dir, "*temperature_on_pressure_levels.nc").First();
        _singleFile = Directory.GetFiles(dir, "*temperature_at_screen_level.nc").First();
        var grid = GlobalGrid.MetOfficeGlobal10km;
        _missionLand = TileScheme.Default.AlignToTiles(grid.RangeFor(BoundingBox.MissionLand), grid);

        var slab = NetCdfFieldReader.ReadSlab(_pressureFile, _missionLand);
        _pressureLeads = Enumerable.Repeat(slab.Values, 6).ToList();
    }

    [Benchmark] public FieldSlab PureHdf_ReadMissionLand_SingleLevelFile() => NetCdfFieldReader.ReadSlab(_singleFile, _missionLand);
    [Benchmark] public FieldSlab PureHdf_ReadMissionLand_37LevelFile() => NetCdfFieldReader.ReadSlab(_pressureFile, _missionLand);
    [Benchmark] public FieldSlab PureHdf_ReadWholeWorld_SingleLevelFile() => NetCdfFieldReader.ReadSlab(_singleFile, new CellRange(0, 1919, 0, 2559));
    [Benchmark] public object TileBuilder_PressureBlock_270Tiles() => TileBuilder.Build(TileScheme.Default, _missionLand, [0, 60, 120, 180, 240, 300], _pressureLeads);
}
