using BenchmarkDotNet.Running;

if (args is ["memory-profile"])
{
    return await Weather.Benchmarks.BlockMemoryProfile.RunAsync();
}

BenchmarkSwitcher.FromAssembly(typeof(Weather.Benchmarks.DecodeBenchmarks).Assembly).Run(args);
return 0;
