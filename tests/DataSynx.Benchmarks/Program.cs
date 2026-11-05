using BenchmarkDotNet.Running;

BenchmarkSwitcher.FromAssembly(typeof(DataSynx.Benchmarks.ChunkerBenchmarks).Assembly).Run(args);
