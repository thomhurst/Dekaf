using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Dekaf.Diagnostics;
using Dekaf.Metadata;

namespace Dekaf.Producer;

/// <summary>
/// Per-producer bridge from internal controller state (buffer memory, per-broker
/// delivery budgets, connection scaling, in-flight depth) to the "Dekaf" meter's
/// observable instruments. Registered by the <c>KafkaProducer</c> constructor and
/// unregistered on dispose via <see cref="DekafMetrics"/>.
/// </summary>
/// <remarks>
/// Observable instruments are pull-based: these methods run only when a metrics
/// listener polls (e.g. dotnet-counters at 1 Hz), never on the produce hot path.
/// All reads go through the volatile-published accessors — the raw send-loop-owned
/// estimator fields are single-writer and must not be read from here.
/// </remarks>
internal sealed class ProducerStateSource
{
    private readonly RecordAccumulator _accumulator;
    private readonly ConcurrentDictionary<int, BrokerSender> _brokerSenders;
    private readonly MetadataManager _metadataManager;
    private readonly KeyValuePair<string, object?> _clientIdTag;

    internal ProducerStateSource(
        string? clientId,
        RecordAccumulator accumulator,
        ConcurrentDictionary<int, BrokerSender> brokerSenders,
        MetadataManager metadataManager)
    {
        _accumulator = accumulator;
        _brokerSenders = brokerSenders;
        _metadataManager = metadataManager;
        _clientIdTag = new KeyValuePair<string, object?>(DekafDiagnostics.MessagingClientId, clientId);
    }

    internal Measurement<long> BufferUsedBytes()
    {
        return new(_accumulator.BufferedBytes, _clientIdTag);
    }

    internal Measurement<long> BufferLimitBytes()
    {
        return new((long)_accumulator.MaxBufferMemory, _clientIdTag);
    }

    internal Measurement<long> BufferPressureEvents()
    {
        return new(_accumulator.BufferPressureEvents, _clientIdTag);
    }

    internal Measurement<long> PendingRecords()
    {
        return new(_accumulator.GetPendingRecordCount(), _clientIdTag);
    }

    /// <summary>Reports nothing until the producer has a producer ID.</summary>
    internal IEnumerable<Measurement<long>> ProducerId()
    {
        return Assigned(_accumulator.ProducerId);
    }

    /// <summary>Reports nothing until the producer has a producer ID.</summary>
    internal IEnumerable<Measurement<long>> ProducerEpoch()
    {
        return Assigned(_accumulator.ProducerEpoch);
    }

    private IEnumerable<Measurement<long>> Assigned(long value)
    {
        if (value >= 0)
        {
            yield return new Measurement<long>(value, _clientIdTag);
        }
    }

    internal IEnumerable<Measurement<long>> PartitionBacklogValues(Func<ProducerPartitionBacklog, long> selector)
    {
        foreach ((TopicPartition partition, ProducerPartitionBacklog backlog) in _accumulator.GetPartitionBacklogs())
        {
            yield return PartitionMeasurement(selector(backlog), partition);
        }
    }

    internal IEnumerable<Measurement<long>> PartitionLeaderIds()
    {
        foreach (TopicPartition partition in _accumulator.GetTrackedPartitions())
        {
            int leaderId = _metadataManager.TryGetCachedPartitionLeader(partition.Topic, partition.Partition)?.NodeId ?? -1;
            yield return PartitionMeasurement(leaderId, partition);
        }
    }

    private Measurement<long> PartitionMeasurement(long value, TopicPartition partition)
    {
        return new(
            value,
            _clientIdTag,
            new KeyValuePair<string, object?>(DekafDiagnostics.MessagingDestinationName, partition.Topic),
            new KeyValuePair<string, object?>(
                DekafDiagnostics.MessagingDestinationPartitionId,
                DekafDiagnostics.PartitionIdTagValue(partition.Partition)));
    }

    internal IEnumerable<Measurement<T>> BudgetValues<T>(Func<BrokerUnackedByteBudget, T> selector)
        where T : struct
    {
        foreach ((int brokerId, BrokerUnackedByteBudget? budget) in _accumulator.BrokerUnackedBudgets)
        {
            yield return new Measurement<T>(selector(budget), _clientIdTag, BrokerTag(brokerId));
        }
    }

    internal IEnumerable<Measurement<long>> SenderValues(Func<BrokerSender, long> selector)
    {
        foreach ((int brokerId, BrokerSender? sender) in _brokerSenders)
        {
            yield return new Measurement<long>(selector(sender), _clientIdTag, BrokerTag(brokerId));
        }
    }

    private static KeyValuePair<string, object?> BrokerTag(int brokerId)
    {
        return new(DekafDiagnostics.DekafBrokerId, brokerId);
    }
}

/// <summary>
/// Undelivered records of one partition at the time metrics are collected. Queued records are in
/// open and sealed batches that are not in an unanswered request, retries included.
/// </summary>
internal readonly record struct ProducerPartitionBacklog(long QueuedRecords, long QueuedBytes, long InFlightRecords);
