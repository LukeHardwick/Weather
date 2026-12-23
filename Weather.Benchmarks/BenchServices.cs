namespace Weather.Benchmarks;

internal static class BenchServices
{
    public static string SamplesDir()
    {
        if (Environment.GetEnvironmentVariable("Benchmarks__SamplesDir") is { Length: > 0 } configured)
        {
            return configured;
        }

        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "data", "samples");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException("Set Benchmarks__SamplesDir to a folder of .nc files.");
    }
}
