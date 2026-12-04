using BenchmarkDotNet.Running;

// Run all:   dotnet run -c Release --project benchmarks/Weather.Benchmarks -- --filter '*'
// Run one:   dotnet run -c Release --project benchmarks/Weather.Benchmarks -- --filter '*InsertValues*'
// Needs ConnectionStrings:Weather (user secrets or the ConnectionStrings__Weather environment variable) and a
// run already loaded by Weather.Ingest: the insert
// benchmarks copy real tiles from the tile table. Benchmarks:SamplesDir / Benchmarks:RawDir (user secrets or
// Benchmarks__SamplesDir / Benchmarks__RawDir) point at .nc files for the read and full-day benchmarks
// (defaults: data/samples, data/raw).
// Junior pipeline replay with peak memory: dotnet run -c Release --project benchmarks/Weather.Benchmarks -- junior-replica ef|staging
// Block memory profile (legacy vs current): dotnet run -c Release --project benchmarks/Weather.Benchmarks -- memory-profile legacy|current
if (args is ["junior-replica", var mode])
{
    return await Weather.Benchmarks.JuniorReplica.RunAsync(mode);
}

if (args is ["memory-profile", var profileMode])
{
    return await Weather.Benchmarks.BlockMemoryProfile.RunAsync(profileMode);
}

BenchmarkSwitcher.FromAssembly(typeof(Weather.Benchmarks.DecodeBenchmarks).Assembly).Run(args);
return 0;
