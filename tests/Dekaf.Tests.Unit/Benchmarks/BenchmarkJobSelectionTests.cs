using Dekaf.Benchmarks.Infrastructure;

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
}
