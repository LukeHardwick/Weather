namespace Weather.Benchmarks;

internal static class BenchServices
{
    public static string SamplesDir()
    {
        if (Environment.GetEnvironmentVariable("Benchmarks__SamplesDir") is { Length: > 0 } configured)
        {
            return configured;
        }

        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var candidate = Path.Combine(d.FullName, "data", "samples");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException("Set Benchmarks__SamplesDir to a folder of .nc files.");
    }
}

internal sealed class PeakMemorySampler : IDisposable
{
    private readonly Timer _timer;
    private long _peakWorkingSet;
    private long _peakManaged;

    public PeakMemorySampler(int intervalMs = 20) => _timer = new Timer(_ => Sample(), null, 0, intervalMs);

    public long PeakWorkingSetBytes
    {
        get
        {
            Sample();
            return Interlocked.Read(ref _peakWorkingSet);
        }
    }

    public long PeakManagedBytes
    {
        get
        {
            Sample();
            return Interlocked.Read(ref _peakManaged);
        }
    }

    public void Dispose() => _timer.Dispose();

    private void Sample()
    {
        UpdateMax(ref _peakWorkingSet, Environment.WorkingSet);
        UpdateMax(ref _peakManaged, GC.GetTotalMemory(forceFullCollection: false));
    }

    private static void UpdateMax(ref long target, long value)
    {
        long seen;
        while (value > (seen = Interlocked.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }
}
