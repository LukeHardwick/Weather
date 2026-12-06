using System.Diagnostics;
using System.Runtime.InteropServices;
using PureHDF;
using PureHDF.Selections;
using PureHDF.VOL.Native;
using Weather.Core;
using Weather.Data;
using Weather.Ingest;

namespace Weather.Benchmarks;

/// <summary>
/// Measures peak memory, total allocations, CPU time, and GC counts across concurrent MissionLand pressure files
/// without requiring a live PostgreSQL server.
///   legacy  - mirrors pre-P10/P2/P9: shared 64 MB chunk cache, unpooled float[][] slabs, per-tile byte[], FileStream reads.
///   current - mmap reads, per-level 4 MB chunk cache, pooled FieldSlab, pooled TileBatch, slab disposed before DB await.
/// Run once per process so peak RSS belongs to one mode:
///   dotnet run -c Release --project benchmarks/Weather.Benchmarks -- memory-profile current
/// </summary>
internal static class BlockMemoryProfile
{
    private const int Files = 48;
    private const int Concurrency = 4;
    private const int SimulatedDbWriteMs = 50;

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
        var work = Enumerable.Range(0, Files)
            .Select(i =>
            {
                var isDir = (i & 1) == 1;
                var code = isDir ? "wind_direction_on_pressure_levels" : "wind_speed_on_pressure_levels";
                var path = isDir ? windDirFile : tempFile;
                return new MetOfficeFileName(path, refTime, (i / 2) * 60, code);
            })
            .ToList();
        var paramIds = new Dictionary<string, short>
        {
            ["wind_speed_on_pressure_levels"] = 1,
            ["wind_direction_on_pressure_levels"] = 2,
        };

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        using var sampler = new PeakMemorySampler();
        var proc = Process.GetCurrentProcess();
        var userBefore = proc.UserProcessorTime;
        var sysBefore = proc.PrivilegedProcessorTime;
        var gcBefore = (Gen0: GC.CollectionCount(0), Gen1: GC.CollectionCount(1), Gen2: GC.CollectionCount(2));
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        var wall = Stopwatch.StartNew();

        long tilesBuilt = 0;
        await Parallel.ForEachAsync(work, new ParallelOptions { MaxDegreeOfParallelism = Concurrency }, async (file, ct) =>
        {
            var count = mode == "current"
                ? await RunCurrentFileAsync(file, paramIds, range, scheme, ct)
                : await RunLegacyFileAsync(file, paramIds, range, scheme, ct);
            Interlocked.Add(ref tilesBuilt, count);
        });

        wall.Stop();
        var userCpu = proc.UserProcessorTime - userBefore;
        var sysCpu = proc.PrivilegedProcessorTime - sysBefore;
        Console.WriteLine($"""
            mode={mode} files={Files} concurrency={Concurrency} tiles={tilesBuilt:N0} wall={wall.Elapsed.TotalSeconds:F2}s
            cpu={(userCpu + sysCpu).TotalSeconds:F2}s (user={userCpu.TotalSeconds:F2}s sys={sysCpu.TotalSeconds:F2}s)
            peak working set={sampler.PeakWorkingSetBytes / 1e6:F0} MB  peak managed heap={sampler.PeakManagedBytes / 1e6:F0} MB
            allocated={(GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore) / 1e9:F2} GB
            gc gen0={GC.CollectionCount(0) - gcBefore.Gen0} gen1={GC.CollectionCount(1) - gcBefore.Gen1} gen2={GC.CollectionCount(2) - gcBefore.Gen2}
            """);
        return 0;
    }

    private static async Task<int> RunCurrentFileAsync(
        MetOfficeFileName file,
        Dictionary<string, short> paramIds,
        CellRange range,
        TileScheme scheme,
        CancellationToken ct)
    {
        using var encoded = await Task.Run(() => Ingester.ReadAndEncodeFile(file.Path, paramIds[file.ParameterCode], range, scheme), ct);
        await Task.Delay(SimulatedDbWriteMs, ct);
        return encoded.TileCount;
    }

    private static async Task<int> RunLegacyFileAsync(
        MetOfficeFileName file,
        Dictionary<string, short> paramIds,
        CellRange range,
        TileScheme scheme,
        CancellationToken ct)
    {
        var slab = await Task.Run(() => ReadLegacySlab(file.Path, range), ct);
        var paramId = paramIds[file.ParameterCode];
        var rows = new List<Tile>();
        foreach (var (ty, tx, data) in BuildLegacyTiles(scheme, range, slab))
        {
            rows.Add(new Tile
            {
                ReferenceTime = file.ReferenceTime,
                RunId = 1,
                ParameterId = paramId,
                LeadMinutes = (short)file.LeadMinutes,
                TileY = (short)ty,
                TileX = (short)tx,
                LevelCount = (short)slab.Length,
                Data = data
            });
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

    private static List<(int TileY, int TileX, byte[] Data)> BuildLegacyTiles(TileScheme scheme, CellRange range, float[][] slab)
    {
        var nLevels = slab.Length;
        var tny = scheme.TileHeight;
        var tnx = scheme.TileWidth;
        var tiles = new List<(int, int, byte[])>();
        for (var ty = range.I0 / tny; ty <= range.I1 / tny; ty++)
        {
            for (var tx = range.J0 / tnx; tx <= range.J1 / tnx; tx++)
            {
                var r0 = ty * tny - range.I0;
                var c0 = tx * tnx - range.J0;
                var data = new byte[nLevels * tny * tnx * sizeof(float)];
                var values = MemoryMarshal.Cast<byte, float>(data.AsSpan());
                var n = 0;
                for (var k = 0; k < nLevels; k++)
                {
                    var level = slab[k];
                    for (var y = 0; y < tny; y++)
                    {
                        level.AsSpan((r0 + y) * range.Cols + c0, tnx).CopyTo(values[n..]);
                        n += tnx;
                    }
                }

                tiles.Add((ty, tx, data));
            }
        }

        return tiles;
    }
}
