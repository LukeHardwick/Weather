using System.Diagnostics;
using Weather.Core;

namespace Weather.Benchmarks;

/// <summary>Profile concurrent pressure reads and encoding with simulated write latency.</summary>
internal static class BlockMemoryProfile
{
    private const int Files = 48;
    private const int Concurrency = 4;
    private const int SimulatedDbWriteMs = 50;

    public static async Task<int> RunAsync()
    {
        var dir = BenchServices.SamplesDir();
        var tempFile = Directory.GetFiles(dir, "*-temperature_on_pressure_levels.nc").First();
        var windDirFile = Directory.GetFiles(dir, "*wind_direction_on_pressure_levels.nc").First();
        var grid = GlobalGrid.MetOfficeGlobal10km;
        var scheme = TileScheme.Default;
        var range = scheme.AlignToTiles(grid.RangeFor(BoundingBox.MissionLand), grid);

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        using var sampler = new PeakMemorySampler();
        using var proc = Process.GetCurrentProcess();
        var userBefore = proc.UserProcessorTime;
        var sysBefore = proc.PrivilegedProcessorTime;
        var gcBefore = (Gen0: GC.CollectionCount(0), Gen1: GC.CollectionCount(1), Gen2: GC.CollectionCount(2));
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        var wall = Stopwatch.StartNew();

        long tilesBuilt = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, Files), new ParallelOptions { MaxDegreeOfParallelism = Concurrency }, async (i, ct) =>
        {
            using var batch = Encode(i % 2 == 0 ? tempFile : windDirFile);
            await Task.Delay(SimulatedDbWriteMs, ct);
            Interlocked.Add(ref tilesBuilt, batch.Count);
        });

        wall.Stop();
        var userCpu = proc.UserProcessorTime - userBefore;
        var sysCpu = proc.PrivilegedProcessorTime - sysBefore;
        Console.WriteLine($"""
            files={Files} concurrency={Concurrency} tiles={tilesBuilt:N0} wall={wall.Elapsed.TotalSeconds:F2}s
            cpu={(userCpu + sysCpu).TotalSeconds:F2}s (user={userCpu.TotalSeconds:F2}s sys={sysCpu.TotalSeconds:F2}s)
            peak working set={sampler.PeakWorkingSetBytes / 1e6:F0} MB  peak managed heap={sampler.PeakManagedBytes / 1e6:F0} MB
            allocated={(GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore) / 1e9:F2} GB
            gc gen0={GC.CollectionCount(0) - gcBefore.Gen0} gen1={GC.CollectionCount(1) - gcBefore.Gen1} gen2={GC.CollectionCount(2) - gcBefore.Gen2}
            """);
        return 0;

        TileBatch Encode(string path)
        {
            using var slab = NetCdfFieldReader.ReadSlab(path, range);
            return TileBuilder.Build(scheme, range, slab);
        }
    }
}
