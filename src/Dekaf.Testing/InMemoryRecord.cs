using Dekaf.Consumer;
using Dekaf.Serialization;

namespace Dekaf.Testing;

/// <summary>
/// Raw record stored by <see cref="InMemoryKafkaCluster"/>.
/// </summary>
public sealed record InMemoryRecord
{
    public required string Topic
    {
        get; init;
    }
    public required int Partition
    {
        get; init;
    }
    public required long Offset
    {
        get; init;
    }
    public required byte[] Key
    {
        get; init;
    }
    public required bool IsKeyNull
    {
        get; init;
    }
    public required byte[] Value
    {
        get; init;
    }
    public required bool IsValueNull
    {
        get; init;
    }
    public IReadOnlyList<Header> Headers
    {
        get; init;
    } = Array.Empty<Header>();
    public required long TimestampMs
    {
        get; init;
    }
    public DateTimeOffset Timestamp => DateTimeOffset.FromUnixTimeMilliseconds(TimestampMs);
    internal TimestampType TimestampType
    {
        get; init;
    }
    internal InMemoryPartitionTransaction? Transaction
    {
        get; init;
    }
    internal long ShareAcquisitionId
    {
        get; init;
    }
}

internal sealed class InMemoryTransactionMarker(InMemoryTransactionalId transactionalId, InMemoryProducerSession session)
{
    public InMemoryTransactionalId TransactionalId
    {
        get;
    } = transactionalId;

    /// <summary>The session of the producer that began the transaction.</summary>
    public InMemoryProducerSession Session
    {
        get;
    } = session;

    /// <summary>
    /// True after a record or offset reached the cluster, also when the cluster rejected it because the producer
    /// is fenced. The producer ends a transaction without any on its own, so it does not notice a fence then.
    /// Guarded by the cluster lock.
    /// </summary>
    public bool ReachedCluster
    {
        get; set;
    }

    public InMemoryTransactionState State
    {
        get; set;
    } = InMemoryTransactionState.Ongoing;
}

/// <summary>
/// The records that a transaction wrote to one partition. The admin client can abort a transaction on one partition
/// only, so the partitions of a transaction can end differently. Guarded by the cluster lock.
/// </summary>
internal sealed class InMemoryPartitionTransaction(long producerId, long startOffset)
{
    public long ProducerId
    {
        get;
    } = producerId;

    public long StartOffset
    {
        get;
    } = startOffset;

    /// <summary>False while the transaction is open, and after an abort.</summary>
    public bool IsCommitted
    {
        get; set;
    }
}

internal enum InMemoryTransactionState : byte
{
    Ongoing,
    Committed,
    Aborted
}
