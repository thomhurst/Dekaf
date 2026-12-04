using System.Collections.Concurrent;

namespace Dekaf.Metadata;

/// <summary>The live children of a KafkaClient contribute their topics at refresh time.</summary>
internal sealed class SharedTopicInterests
{
    private readonly List<Func<IEnumerable<string>?>> _providers = [];

    internal IDisposable Register(Func<IEnumerable<string>?> provider)
    {
        lock (_providers)
        {
            _providers.Add(provider);
        }

        return new Registration(this, provider);
    }

    private void Remove(Func<IEnumerable<string>?> provider)
    {
        lock (_providers)
        {
            _providers.Remove(provider);
        }
    }

    // Keep these topics available while the caller consumes their routing metadata.
    internal IDisposable Retain(IReadOnlyCollection<string>? names)
    {
        return Register(() => names);
    }

    private sealed class Registration(SharedTopicInterests owner, Func<IEnumerable<string>?> provider) : IDisposable
    {
        public void Dispose()
        {
            owner.Remove(provider);
        }
    }

    internal HashSet<string>? GetTopics()
    {
        var topics = new HashSet<string>(StringComparer.Ordinal);
        bool discoverAll = false;
        lock (_providers)
        {
            foreach (Func<IEnumerable<string>?> provider in _providers)
            {
                // Visit producers even during full discovery so idle interests still expire.
                if (provider() is { } names)
                {
                    topics.UnionWith(names);
                }
                else
                {
                    discoverAll = true;
                }
            }
        }

        return discoverAll ? null : topics;
    }
}

/// <summary>
/// Producer activity belongs to the child even when a sibling discovered the topic first.
/// Thread-local route cache hits renew the same activity generation without a dictionary lookup.
/// </summary>
internal sealed class SharedProducerTopics(int idleMs, ClusterMetadata metadata, Func<string, TopicInfo?, bool> hasPendingDelivery)
{
    private readonly ConcurrentDictionary<string, ProducerTopicActivity> _topics = new(StringComparer.Ordinal);

    internal ProducerTopicActivity RecordUse(string topic, long now)
    {
        while (true)
        {
            ProducerTopicActivity activity = _topics.GetOrAdd(topic,
                static (_, state) => new ProducerTopicActivity(state.IdleMs, state.Now),
                (IdleMs: idleMs, Now: now));
            if (activity.TryUse(now))
            {
                return activity;
            }

            _topics.TryRemove(new KeyValuePair<string, ProducerTopicActivity>(topic, activity));
        }
    }

    internal IEnumerable<string> GetActiveTopics()
    {
        long now = MonotonicClock.GetMilliseconds();
        foreach (KeyValuePair<string, ProducerTopicActivity> entry in _topics)
        {
            if (entry.Value.TryExpire(now, hasPendingDelivery, entry.Key, metadata.GetTopic(entry.Key)))
            {
                _topics.TryRemove(entry);
            }
            else
            {
                yield return entry.Key;
            }
        }
    }
}
