using System.Collections;
using BenchmarkDotNet.Attributes;
using Dekaf.Outbox;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Sparse transport notifications while a sender is busy. Isolates synchronous commit
/// work from the amortized background drain, comparing small and large bucket domains.
/// Buffer storage stays bounded and notifications coalesce throughout measurement.
/// </summary>
[MemoryDiagnoser]
public class OutboxSparseTransportCommitBenchmarks
{
    [Params(8, 1000001)]
    public int BucketCount
    {
        get; set;
    }

    [Params("HashSet", "SortedSet", "CustomSet")]
    public string SetType
    {
        get; set;
    } = "HashSet";

    private IReadOnlySet<int> _committed = null!;
    private Action<IReadOnlySet<int>> _notify = null!;

    [GlobalSetup]
    public void Setup()
    {
        var buckets = new HashSet<int> { 0, BucketCount - 2, BucketCount - 1 };
        _committed = SetType switch
        {
            "HashSet" => buckets,
            "SortedSet" => new SortedSet<int>(buckets),
            _ => new SetAdapter(buckets)
        };
        Type type = typeof(IOutboxNotificationTransport).Assembly.GetType("Dekaf.Outbox.OutboxRemoteNotifications")!;
        object buffer = Activator.CreateInstance(type, BucketCount)!;
        _notify = type.GetMethod("Notify", [typeof(IReadOnlySet<int>)])!
            .CreateDelegate<Action<IReadOnlySet<int>>>(buffer);
        _notify(_committed);
    }

    [Benchmark]
    public void NotifyWhileTransportBusy()
    {
        _notify(_committed);
    }

    private sealed class SetAdapter(HashSet<int> buckets) : IReadOnlySet<int>
    {
        public int Count => buckets.Count;
        public bool Contains(int item)
        {
            return buckets.Contains(item);
        }
        public IEnumerator<int> GetEnumerator()
        {
            return buckets.GetEnumerator();
        }
        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }
        public bool IsProperSubsetOf(IEnumerable<int> other)
        {
            return buckets.IsProperSubsetOf(other);
        }
        public bool IsProperSupersetOf(IEnumerable<int> other)
        {
            return buckets.IsProperSupersetOf(other);
        }
        public bool IsSubsetOf(IEnumerable<int> other)
        {
            return buckets.IsSubsetOf(other);
        }
        public bool IsSupersetOf(IEnumerable<int> other)
        {
            return buckets.IsSupersetOf(other);
        }
        public bool Overlaps(IEnumerable<int> other)
        {
            return buckets.Overlaps(other);
        }
        public bool SetEquals(IEnumerable<int> other)
        {
            return buckets.SetEquals(other);
        }
    }
}
