using System.Diagnostics;
using System.Runtime.InteropServices;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using PureHDF;
using PureHDF.Selections;
using PureHDF.VOL.Native;
using Weather.Core;
using Weather.Data;
using Weather.Ingest;

namespace Weather.Benchmarks;

/// <summary>
/// A/B benchmark comparing scalar Wind.ToComponents(float, float) per element against vectorised
/// TensorPrimitives out-of-place and P9's in-place conversion, plus full pressure-wind block encoding
/// (6 distinct leads x 37 levels x 288x240 cells = ~15.3M floats per component).
/// Uses InvocationCount=1 with [IterationSetup] restoring real [0, 360] wind directions and speeds from
/// templates before every invocation so in-place mutation never decays inputs across calls.
/// </summary>
[SimpleJob(RunStrategy.Monitoring, launchCount: 1, warmupCount: 2, iterationCount: 15, invocationCount: 1)]
[MemoryDiagnoser]
public class WindEncodeBenchmarks
{
    private static readonly int[] SixLeads = [0, 60, 120, 180, 240, 300];

    private CellRange _missionLand;
    private float[][][] _speedTemplate = [];
    private float[][][] _dirTemplate = [];
    private float[][][] _speedWork = [];
    private float[][][] _dirWork = [];

    [GlobalSetup]
    public void Setup()
    {
        var dir = BenchServices.DataDir("SamplesDir", "samples");
        var windDirFile = Directory.GetFiles(dir, "*wind_direction_on_pressure_levels.nc").First();
        var grid = GlobalGrid.MetOfficeGlobal10km;
        _missionLand = TileScheme.Default.AlignToTiles(grid.RangeFor(BoundingBox.MissionLand), grid);

        using var dirSlab = NetCdfFieldReader.ReadSlab(windDirFile, _missionLand);
        var levels = dirSlab.LevelCount;
        var cells = dirSlab.CellsPerLevel;
        _speedTemplate = new float[6][][];
        _dirTemplate = new float[6][][];
        _speedWork = new float[6][][];
        _dirWork = new float[6][][];
        for (var lead = 0; lead < 6; lead++)
        {
            _speedTemplate[lead] = new float[levels][];
            _dirTemplate[lead] = new float[levels][];
            _speedWork[lead] = new float[levels][];
            _dirWork[lead] = new float[levels][];
            for (var k = 0; k < levels; k++)
            {
                _dirTemplate[lead][k] = dirSlab.LevelSpan(k).ToArray();
                _speedTemplate[lead][k] = new float[cells];
                for (var i = 0; i < cells; i++)
                {
                    _speedTemplate[lead][k][i] = ((i + lead * 7) % 40) * 0.5f + 1.0f;
                }

                _dirWork[lead][k] = new float[cells];
                _speedWork[lead][k] = new float[cells];
            }
        }
    }

    [IterationSetup]
    public void ResetInputs()
    {
        for (var lead = 0; lead < _speedTemplate.Length; lead++)
        {
            for (var k = 0; k < _speedTemplate[lead].Length; k++)
            {
                Array.Copy(_speedTemplate[lead][k], _speedWork[lead][k], _speedTemplate[lead][k].Length);
                Array.Copy(_dirTemplate[lead][k], _dirWork[lead][k], _dirTemplate[lead][k].Length);
            }
        }
    }

    [Benchmark(Baseline = true)]
    public int WindBlock_Scalar_Loop()
    {
        var levelsDone = 0;
        for (var lead = 0; lead < _speedWork.Length; lead++)
        {
            var speed = _speedWork[lead];
            var dir = _dirWork[lead];
            for (var k = 0; k < speed.Length; k++)
            {
                var s = speed[k];
                var d = dir[k];
                for (var i = 0; i < s.Length; i++)
                {
                    (s[i], d[i]) = Wind.ToComponents(s[i], d[i]);
                }

                levelsDone++;
            }
        }

        return levelsDone;
    }

    [Benchmark]
    public int WindBlock_Simd_OutOfPlace_Allocating()
    {
        var levelsDone = 0;
        for (var lead = 0; lead < _speedWork.Length; lead++)
        {
            var speed = _speedWork[lead];
            var dir = _dirWork[lead];
            var u = new float[speed.Length][];
            var v = new float[speed.Length][];
            for (var k = 0; k < speed.Length; k++)
            {
                u[k] = new float[speed[k].Length];
                v[k] = new float[speed[k].Length];
                Wind.ToComponents(speed[k], dir[k], u[k], v[k]);
                levelsDone++;
            }
        }

        return levelsDone;
    }

    [Benchmark]
    public int WindBlock_Simd_InPlace_PooledScratch() => ConvertInPlace();

    [Benchmark]
    public long Encode_PressureWindBlock_540Tiles()
    {
        ConvertInPlace();
        using var uBatch = TileBuilder.Build(TileScheme.Default, _missionLand, SixLeads, _speedWork);
        using var vBatch = TileBuilder.Build(TileScheme.Default, _missionLand, SixLeads, _dirWork);
        return uBatch.TotalDataBytes + vBatch.TotalDataBytes;
    }

    private int ConvertInPlace()
    {
        var levelsDone = 0;
        for (var lead = 0; lead < _speedWork.Length; lead++)
        {
            var speed = _speedWork[lead];
            var dir = _dirWork[lead];
            for (var k = 0; k < speed.Length; k++)
            {
                Wind.ToComponentsInPlace(speed[k], dir[k]);
                levelsDone++;
            }
        }

        return levelsDone;
    }
}

/// <summary>
/// Measures peak memory, total allocations, and GC counts across concurrent MissionLand pressure-wind blocks
/// without requiring a live PostgreSQL server.
///   legacy  - mirrors pre-P10/P2/P9 ProcessBlockAsync: shared 64 MB chunk cache, unpooled float[][] slabs,
///             out-of-place u/v, per-tile byte[], single file open per slab.
///   current - per-level 4 MB chunk cache, pooled FieldSlab, in-place u/v, pooled TileBatch, slabs disposed before DB await.
/// Run once per process so peak RSS belongs to one mode:
///   dotnet run -c Release --project benchmarks/Weather.Benchmarks -- memory-profile current
/// </summary>
internal static class BlockMemoryProfile
{
    private const int Blocks = 8;
    private const int Concurrency = 4;
    private const int SimulatedDbWriteMs = 200;

    public static async Task<int> RunAsync(string mode)
    {
        if (mode is not ("legacy" or "current"))
        {
            throw new ArgumentException($"Unknown mode '{mode}': use legacy or current.", nameof(mode));
        }

        var dir = BenchServices.DataDir("SamplesDir", "samples");
        var tempFile = Directory.GetFiles(dir, "*temperature_on_pressure_levels.nc").First();
        var windDirFile = Directory.GetFiles(dir, "*wind_direction_on_pressure_levels.nc").First();
        var grid = GlobalGrid.MetOfficeGlobal10km;
        var scheme = TileScheme.Default;
        var range = scheme.AlignToTiles(grid.RangeFor(BoundingBox.MissionLand), grid);

        var refTime = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);
        var leads = Enumerable.Range(0, 6).Select(h => new[]
        {
            new MetOfficeFileName(tempFile, refTime.AddHours(h), h * 60, "wind_speed_on_pressure_levels"),
            new MetOfficeFileName(windDirFile, refTime.AddHours(h), h * 60, "wind_direction_on_pressure_levels"),
        }).ToList();
        var work = Enumerable.Range(0, Blocks)
            .Select(b => new WorkItem(
                ["wind_speed_on_pressure_levels", "wind_direction_on_pressure_levels"],
                ["eastward_wind_on_pressure_levels", "northward_wind_on_pressure_levels"],
                b,
                leads))
            .ToList();
        var paramIds = new Dictionary<string, short>
        {
            ["eastward_wind_on_pressure_levels"] = 1,
            ["northward_wind_on_pressure_levels"] = 2,
        };

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        using var reads = new SemaphoreSlim(Concurrency);
        using var sampler = new PeakMemorySampler();
        var gcBefore = (Gen0: GC.CollectionCount(0), Gen1: GC.CollectionCount(1), Gen2: GC.CollectionCount(2));
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        var wall = Stopwatch.StartNew();

        long tilesBuilt = 0;
        await Parallel.ForEachAsync(work, new ParallelOptions { MaxDegreeOfParallelism = Concurrency }, async (item, ct) =>
        {
            var count = mode == "current"
                ? await RunCurrentBlockAsync(item, paramIds, range, scheme, reads, ct)
                : await RunLegacyBlockAsync(item, paramIds, range, scheme, reads, ct);
            Interlocked.Add(ref tilesBuilt, count);
        });

        wall.Stop();
        Console.WriteLine($"""
            mode={mode} blocks={Blocks} concurrency={Concurrency} tiles={tilesBuilt:N0} wall={wall.Elapsed.TotalSeconds:F2}s
            peak working set={sampler.PeakWorkingSetBytes / 1e6:F0} MB  peak managed heap={sampler.PeakManagedBytes / 1e6:F0} MB
            allocated={(GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore) / 1e9:F2} GB
            gc gen0={GC.CollectionCount(0) - gcBefore.Gen0} gen1={GC.CollectionCount(1) - gcBefore.Gen1} gen2={GC.CollectionCount(2) - gcBefore.Gen2}
            """);
        return 0;
    }

    private static async Task<int> RunCurrentBlockAsync(
        WorkItem item,
        Dictionary<string, short> paramIds,
        CellRange range,
        TileScheme scheme,
        SemaphoreSlim reads,
        CancellationToken ct)
    {
        using var encoded = await Ingester.ReadAndEncodeBlockAsync(item, paramIds, range, scheme, reads, ct);
        await Task.Delay(SimulatedDbWriteMs, ct);
        return encoded.TileCount;
    }

    private static async Task<int> RunLegacyBlockAsync(
        WorkItem item,
        Dictionary<string, short> paramIds,
        CellRange range,
        TileScheme scheme,
        SemaphoreSlim reads,
        CancellationToken ct)
    {
        // Mirrors pre-P10/P2/P9 ProcessBlockAsync in Release mode (no artificial GC.KeepAlive).
        var slabs = await Task.WhenAll(item.Leads.Select(lead =>
            Task.WhenAll(lead.Select(async f =>
            {
                await reads.WaitAsync(ct);
                try
                {
                    return await Task.Run(() => ReadLegacySlab(f.Path, range), ct);
                }
                finally
                {
                    reads.Release();
                }
            }))));

        var leadMinutes = item.Leads.Select(l => l[0].LeadMinutes).ToArray();
        var uLeads = new List<float[][]>(slabs.Length);
        var vLeads = new List<float[][]>(slabs.Length);
        foreach (var lead in slabs)
        {
            var speed = lead[0];
            var dir = lead[1];
            var u = new float[speed.Length][];
            var v = new float[speed.Length][];
            for (var k = 0; k < speed.Length; k++)
            {
                u[k] = new float[speed[k].Length];
                v[k] = new float[speed[k].Length];
                Wind.ToComponents(speed[k], dir[k], u[k], v[k]);
            }

            uLeads.Add(u);
            vLeads.Add(v);
        }

        var rows = new List<Tile>();
        foreach (var (code, leadsData) in new[] { (item.OutputCodes[0], uLeads), (item.OutputCodes[1], vLeads) })
        {
            var paramId = paramIds[code];
            foreach (var (ty, tx, data) in BuildLegacyTiles(scheme, range, leadsData))
            {
                rows.Add(new Tile
                {
                    ReferenceTime = item.Leads[0][0].ReferenceTime,
                    RunId = 1,
                    ParameterId = paramId,
                    Block = (short)item.Block,
                    TileY = (short)ty,
                    TileX = (short)tx,
                    LeadMinutes = leadMinutes,
                    LevelCount = (short)leadsData[0].Length,
                    Data = data
                });
            }
        }

        await Task.Delay(SimulatedDbWriteMs, ct);
        return rows.Count;
    }

    private static float[][] ReadLegacySlab(string path, CellRange range)
    {
        using var file = H5File.OpenRead(path);
        var info = NetCdfFieldReader.ReadInfo(file);
        var dataset = (NativeDataset)file.Dataset(info.VariableName);
        var nLevels = Math.Max(1, info.Levels.Length);
        var cells = range.Rows * range.Cols;
        var values = new float[nLevels][];
        var access = new H5DatasetAccess(ChunkCache: new SimpleReadingChunkCache(4099, 64 * 1024 * 1024));
        for (var k = 0; k < nLevels; k++)
        {
            Selection selection = info.LevelType == LevelType.SingleLevel
                ? new HyperslabSelection(2, [(ulong)range.I0, (ulong)range.J0], [(ulong)range.Rows, (ulong)range.Cols])
                : new HyperslabSelection(3, [(ulong)k, (ulong)range.I0, (ulong)range.J0], [1, (ulong)range.Rows, (ulong)range.Cols]);
            values[k] = dataset.Read<float[]>(access, selection, memoryDims: [(ulong)cells]);
        }

        return values;
    }

    private static List<(int TileY, int TileX, byte[] Data)> BuildLegacyTiles(TileScheme scheme, CellRange range, List<float[][]> leads)
    {
        var nLevels = leads[0].Length;
        var tny = scheme.TileNy;
        var tnx = scheme.TileNx;
        var tiles = new List<(int, int, byte[])>();
        for (var ty = range.I0 / tny; ty <= range.I1 / tny; ty++)
        {
            for (var tx = range.J0 / tnx; tx <= range.J1 / tnx; tx++)
            {
                var r0 = ty * tny - range.I0;
                var c0 = tx * tnx - range.J0;
                var data = new byte[leads.Count * nLevels * tny * tnx * sizeof(float)];
                var values = MemoryMarshal.Cast<byte, float>(data.AsSpan());
                var n = 0;
                for (var l = 0; l < leads.Count; l++)
                {
                    for (var k = 0; k < nLevels; k++)
                    {
                        var level = leads[l][k];
                        for (var y = 0; y < tny; y++)
                        {
                            level.AsSpan((r0 + y) * range.Cols + c0, tnx).CopyTo(values[n..]);
                            n += tnx;
                        }
                    }
                }

                tiles.Add((ty, tx, data));
            }
        }

        return tiles;
    }
}
