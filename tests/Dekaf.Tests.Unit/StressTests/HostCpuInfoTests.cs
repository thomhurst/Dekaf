using Dekaf.StressTests.Metrics;

namespace Dekaf.Tests.Unit.StressTests;

public sealed class HostCpuInfoTests
{
    [Test]
    public async Task ParseModelName_ReturnsFirstProcessorModel()
    {
        string[] lines =
        [
            "processor\t: 0",
            "vendor_id\t: AuthenticAMD",
            "model\t\t: 1",
            "model name\t: AMD EPYC 9454P 48-Core Processor",
            "processor\t: 1",
            "model name\t: Other",
        ];

        await Assert.That(HostCpuInfo.ParseModelName(lines)).IsEqualTo("AMD EPYC 9454P 48-Core Processor");
    }

    [Test]
    public async Task ParseModelName_WithoutModelName_ReturnsNull()
    {
        await Assert.That(HostCpuInfo.ParseModelName(["processor\t: 0", "model\t\t: 1"])).IsNull();
    }

    [Test]
    public async Task ReadL3CacheSize_ReturnsLevelThreeSize()
    {
        string root = Path.Combine(Path.GetTempPath(), $"host-cpu-{Guid.NewGuid():N}");
        try
        {
            WriteCache(root, "index0", level: "1", size: "32K");
            WriteCache(root, "index2", level: "2", size: "1024K");
            WriteCache(root, "index3", level: "3", size: "32768K");

            await Assert.That(HostCpuInfo.ReadL3CacheSize(root)).IsEqualTo("32768K");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task ReadL3CacheSize_MissingDirectory_ReturnsNull()
    {
        string root = Path.Combine(Path.GetTempPath(), $"host-cpu-missing-{Guid.NewGuid():N}");

        await Assert.That(HostCpuInfo.ReadL3CacheSize(root)).IsNull();
    }

    private static void WriteCache(string root, string index, string level, string size)
    {
        string directory = Path.Combine(root, index);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "level"), level + "\n");
        File.WriteAllText(Path.Combine(directory, "size"), size + "\n");
    }
}
