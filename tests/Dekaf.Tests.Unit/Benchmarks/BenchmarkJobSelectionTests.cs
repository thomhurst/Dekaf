using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using Dekaf.Benchmarks.Infrastructure;
using ArgumentsAttribute = TUnit.Core.ArgumentsAttribute;

namespace Dekaf.Tests.Unit.Benchmarks;

public sealed class BenchmarkJobSelectionTests
{
    [Test]
    public async Task GetExplicitJob_SeparatedOptions_ResolvesJob()
    {
        await Assert.That(BenchmarkJobSelection.GetExplicitJob(["--filter", "*Producer*", "--job", "dry"]))
            .IsEqualTo(BenchmarkJob.Dry);
        await Assert.That(BenchmarkJobSelection.GetExplicitJob(["-j", "Short"]))
            .IsEqualTo(BenchmarkJob.Short);
    }

    [Test]
    public async Task GetExplicitJob_EqualsOptions_ResolvesJob()
    {
        await Assert.That(BenchmarkJobSelection.GetExplicitJob(["--job=Medium"]))
            .IsEqualTo(BenchmarkJob.Medium);
        await Assert.That(BenchmarkJobSelection.GetExplicitJob(["-j=Long"]))
            .IsEqualTo(BenchmarkJob.Long);
        await Assert.That(BenchmarkJobSelection.GetExplicitJob(["--job=VeryLong"]))
            .IsEqualTo(BenchmarkJob.VeryLong);
        await Assert.That(BenchmarkJobSelection.GetExplicitJob(["--job=Default"]))
            .IsEqualTo(BenchmarkJob.Default);
    }

    [Test]
    public async Task GetExplicitJob_MissingOrInvalidValue_ReturnsNull()
    {
        await Assert.That(BenchmarkJobSelection.GetExplicitJob(["--filter", "*Producer*"]))
            .IsNull();
        await Assert.That(BenchmarkJobSelection.GetExplicitJob(["--job"]))
            .IsNull();
        await Assert.That(BenchmarkJobSelection.GetExplicitJob(["--job=Unknown"]))
            .IsNull();
    }

    [Test]
    [Arguments("--job Dry")]
    [Arguments("--job=Dry")]
    public async Task ExpandResponseFiles_JobOption_ResolvesExplicitJob(string contents)
    {
        string responseFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(responseFile, contents);

            string[] arguments = BenchmarkJobSelection.ExpandResponseFiles([$"@{responseFile}"]);

            await Assert.That(BenchmarkJobSelection.GetExplicitJob(arguments))
                .IsEqualTo(BenchmarkJob.Dry);
        }
        finally
        {
            File.Delete(responseFile);
        }
    }

    [Test]
    public async Task ExpandResponseFiles_QuotedPath_PreservesBenchmarkDotNetWorkaround()
    {
        string responseFile = Path.GetTempFileName();
        string artifactsPath = Path.Combine(Path.GetTempPath(), "benchmark results");
        try
        {
            await File.WriteAllTextAsync(responseFile, $"--artifacts \"{artifactsPath}\" --job Dry");

            string[] arguments = BenchmarkJobSelection.ExpandResponseFiles([$"@{responseFile}"]);

            await Assert.That(arguments.SequenceEqual(
                ["--artifacts", $" {artifactsPath}", "--job", "Dry"])).IsTrue();
        }
        finally
        {
            File.Delete(responseFile);
        }
    }

    [Test]
    [Arguments(typeof(CustomizedShortJobBenchmark))]
    [Arguments(typeof(ShortJobBenchmark))]
    [Arguments(typeof(OtherJobBenchmark))]
    public async Task ApplyExplicitJob_ShortJob_RunsOnlyPlainShortJob(Type benchmarkType)
    {
        Job[] jobs = GetJobs(benchmarkType, "--job", "short");

        await Assert.That(jobs).Count().IsEqualTo(1);
        await Assert.That(jobs[0].DisplayInfo).IsEqualTo(Job.ShortRun.DisplayInfo);
        await Assert.That(jobs[0].HasValue(EnvironmentMode.EnvironmentVariablesCharacteristic)).IsFalse();
    }

    [Test]
    public async Task ApplyExplicitJob_ClassWithJobSetting_KeepsSettingOnSelectedJob()
    {
        Job[] jobs = GetJobs(typeof(ShortJobWithInvocationCountBenchmark), "--job", "short");

        await Assert.That(jobs).Count().IsEqualTo(1);
        await Assert.That(jobs[0].ResolvedId).IsEqualTo(Job.ShortRun.ResolvedId);
        await Assert.That(jobs[0].Run.InvocationCount).IsEqualTo(256);
    }

    [Test]
    public async Task ApplyExplicitJob_NoJobOption_KeepsClassJob()
    {
        Job[] jobs = GetJobs(typeof(CustomizedShortJobBenchmark), "--filter", "*");

        await Assert.That(jobs).Count().IsEqualTo(1);
        await Assert.That(jobs[0].DisplayInfo).IsEqualTo(CustomizedShortJobConfig.CustomizedJob.DisplayInfo);
        await Assert.That(jobs[0].Environment.EnvironmentVariables!.Single().Key).IsEqualTo("DOTNET_GCgen0size");
        await Assert.That(jobs[0].Environment.EnvironmentVariables!.Single().Value).IsEqualTo("0x400000");
    }

    private static Job[] GetJobs(Type benchmarkType, params string[] arguments)
    {
        ManualConfig config = BenchmarkJobSelection.ApplyExplicitJob(ManualConfig.CreateEmpty(), arguments);

        return BenchmarkConverter.TypeToBenchmarks(benchmarkType, config)
            .BenchmarksCases
            .Select(benchmarkCase => benchmarkCase.Job)
            .ToArray();
    }

    private sealed class CustomizedShortJobConfig : ManualConfig
    {
        internal static readonly Job CustomizedJob =
            Job.ShortRun.WithEnvironmentVariable("DOTNET_GCgen0size", "0x400000");

        public CustomizedShortJobConfig()
        {
            AddJob(CustomizedJob);
        }
    }

    public abstract class BenchmarkBase
    {
        private int _value;

        [Benchmark]
        public int Run()
        {
            return ++_value;
        }
    }

    [Config(typeof(CustomizedShortJobConfig))]
    public class CustomizedShortJobBenchmark : BenchmarkBase;

    [ShortRunJob]
    public class ShortJobBenchmark : BenchmarkBase;

    [SimpleJob(launchCount: 1, warmupCount: 5, iterationCount: 10)]
    public class OtherJobBenchmark : BenchmarkBase;

    [ShortRunJob]
    [InvocationCount(256)]
    public class ShortJobWithInvocationCountBenchmark : BenchmarkBase;
}
