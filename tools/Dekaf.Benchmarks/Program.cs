using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Running;
using Dekaf.Benchmarks.Infrastructure;

ManualConfig config = DefaultConfig.Instance
    .WithOptions(ConfigOptions.DisableOptimizationsValidator);
string[] benchmarkArguments = BenchmarkJobSelection.ExpandResponseFiles(args);

config = BenchmarkJobSelection.ApplyExplicitJob(config, benchmarkArguments);

// Pass all arguments to BenchmarkSwitcher for flexible filtering
// Examples:
//   dotnet run -c Release -- --filter "*Unit*"     (run unit benchmarks)
//   dotnet run -c Release -- --filter "*Client*"   (run client benchmarks)
//   dotnet run -c Release -- --filter "*Producer*" (run producer benchmarks)
//   dotnet run -c Release -- --filter "*Producer*" --job Dry (override class jobs)
//   dotnet run -c Release                          (run all benchmarks)

IEnumerable<BenchmarkDotNet.Reports.Summary> summaries = BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly)
    .Run(benchmarkArguments, config);

// A later launch can fail after earlier launches produced valid statistics.
// Preserve BDN's report status in the process exit code consumed by CI.
return summaries.Any(summary => summary.HasCriticalValidationErrors
    || summary.Reports.Any(report => !report.Success)) ? 1 : 0;
