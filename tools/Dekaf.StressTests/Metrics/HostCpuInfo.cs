namespace Dekaf.StressTests.Metrics;

/// <summary>
/// The host CPU model and L3 cache size, read once per run so a trend report can
/// tell a host change from a product change. Linux only; null elsewhere or when
/// the kernel does not expose the value.
/// </summary>
internal sealed record HostCpuInfo(string? ModelName, string? L3CacheSize)
{
    public static HostCpuInfo Read()
    {
        if (!OperatingSystem.IsLinux())
        {
            return new HostCpuInfo(null, null);
        }

        return new HostCpuInfo(
            TryRead(() => ParseModelName(File.ReadLines("/proc/cpuinfo"))),
            TryRead(() => ReadL3CacheSize("/sys/devices/system/cpu/cpu0/cache")));
    }

    internal static string? ParseModelName(IEnumerable<string> cpuInfoLines)
    {
        foreach (string line in cpuInfoLines)
        {
            int separator = line.IndexOf(':', StringComparison.Ordinal);
            if (separator > 0 && line.AsSpan(0, separator).Trim().SequenceEqual("model name"))
            {
                string value = line[(separator + 1)..].Trim();
                return value.Length > 0 ? value : null;
            }
        }

        return null;
    }

    internal static string? ReadL3CacheSize(string cacheDirectory)
    {
        if (!Directory.Exists(cacheDirectory))
        {
            return null;
        }

        foreach (string index in Directory.EnumerateDirectories(cacheDirectory, "index*"))
        {
            string levelPath = Path.Combine(index, "level");
            string sizePath = Path.Combine(index, "size");
            if (File.Exists(levelPath)
                && File.Exists(sizePath)
                && File.ReadAllText(levelPath).Trim() == "3")
            {
                string size = File.ReadAllText(sizePath).Trim();
                return size.Length > 0 ? size : null;
            }
        }

        return null;
    }

    private static string? TryRead(Func<string?> read)
    {
        try
        {
            return read();
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
