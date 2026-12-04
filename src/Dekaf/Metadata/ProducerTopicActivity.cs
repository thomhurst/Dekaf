namespace Dekaf.Metadata;

/// <summary>
/// Shared by successive routing snapshots and producer thread caches for one topic.
/// A retired generation cannot admit another send while its replacement is being fetched.
/// </summary>
internal sealed class ProducerTopicActivity(int idleMs, long now)
{
    private const long Expired = long.MinValue;
    private readonly int _sampleMs = Math.Min(1000, idleMs / 10);
    private long _lastUse = now;

    internal bool IsExpired => Volatile.Read(ref _lastUse) == Expired;

    internal bool TryUse(long nowMs)
    {
        long lastUse = Volatile.Read(ref _lastUse);
        if (lastUse == Expired)
        {
            return false;
        }

        // Share a timestamp sample across sends. Only renewal contends with retirement.
        return nowMs - lastUse <= _sampleMs
            || Interlocked.CompareExchange(ref _lastUse, nowMs, lastUse) != Expired;
    }

    internal bool TryExpire(long nowMs, Func<string, TopicInfo?, bool>? hasPendingDelivery, string topicName, TopicInfo? topic)
    {
        long lastUse = Volatile.Read(ref _lastUse);
        if (lastUse == Expired)
        {
            return true;
        }

        // The last actual send can be up to one sample newer than the recorded timestamp.
        return nowMs - lastUse > (long)idleMs + _sampleMs
            && hasPendingDelivery?.Invoke(topicName, topic) != true
            && Interlocked.CompareExchange(ref _lastUse, Expired, lastUse) == lastUse;
    }
}
