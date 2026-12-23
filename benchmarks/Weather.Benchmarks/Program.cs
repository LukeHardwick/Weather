using BenchmarkDotNet.Running;

BenchmarkSwitcher.FromAssembly(typeof(Weather.Benchmarks.DecodeBenchmarks).Assembly).Run(args);
return 0;
