namespace Dekaf.Testing;

/// <summary>
/// What the transaction coordinator knows about one transactional ID. A producer without a transactional ID has
/// its own instance, which the cluster does not list. The cluster lock guards the mutable state.
/// </summary>
internal sealed class InMemoryTransactionalId(string? name, long producerId)
{
    // The producer's default transaction.timeout.ms.
    private const int DefaultTimeoutMs = 60_000;

    public string? Name
    {
        get;
    } = name;

    /// <summary>The producer ID and epoch in use. Replacing the session fences the producer that holds the old one.</summary>
    public InMemoryProducerSession CurrentSession
    {
        get; private set;
    } = new(producerId, producerEpoch: -1);

    public InMemoryCoordinatorState State
    {
        get; private set;
    } = InMemoryCoordinatorState.Empty;

    public int TimeoutMs
    {
        get; private set;
    } = DefaultTimeoutMs;

    public long StartTimeMs
    {
        get; private set;
    } = -1;

    /// <summary>The partitions of the open transaction.</summary>
    public HashSet<TopicPartition> Partitions
    {
        get;
    } = [];

    /// <summary>The transaction that has records or offsets on the cluster and is not completed, or null.</summary>
    public InMemoryTransactionMarker? OpenTransaction
    {
        get; private set;
    }

    public InMemoryProducerSession ReplaceSession()
    {
        CurrentSession = new InMemoryProducerSession(CurrentSession.ProducerId, CurrentSession.ProducerEpoch);
        return CurrentSession;
    }

    public void AddPartition(InMemoryTransactionMarker transaction, TopicPartition partition)
    {
        if (OpenTransaction is null)
        {
            OpenTransaction = transaction;
            State = InMemoryCoordinatorState.Ongoing;
            StartTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        Partitions.Add(partition);
    }

    /// <summary>Ends the open transaction. Like transaction version 2, this uses a new producer epoch.</summary>
    public void EndTransaction(bool committed, Func<long> allocateProducerId)
    {
        OpenTransaction = null;
        Partitions.Clear();
        State = committed ? InMemoryCoordinatorState.CompleteCommit : InMemoryCoordinatorState.CompleteAbort;
        CurrentSession.BumpEpoch(allocateProducerId);
    }

    /// <summary>Answers InitProducerId. An open transaction, which the new session adopts, stays open.</summary>
    public void InitializeSession(int? timeoutMs, Func<long> allocateProducerId)
    {
        CurrentSession.BumpEpoch(allocateProducerId);
        TimeoutMs = timeoutMs ?? DefaultTimeoutMs;
        if (OpenTransaction is null)
        {
            State = InMemoryCoordinatorState.Empty;
            StartTimeMs = -1;
        }
    }
}

/// <summary>
/// The producer ID and epoch that one producer instance received. A fenced producer keeps its last epoch.
/// </summary>
internal sealed class InMemoryProducerSession(long producerId, short producerEpoch)
{
    public long ProducerId
    {
        get; private set;
    } = producerId;

    public short ProducerEpoch
    {
        get; private set;
    } = producerEpoch;

    public void BumpEpoch(Func<long> allocateProducerId)
    {
        // Kafka reserves the highest epoch for fencing.
        if (ProducerEpoch >= short.MaxValue - 1)
        {
            ProducerId = allocateProducerId();
            ProducerEpoch = 0;
            return;
        }

        ProducerEpoch++;
    }
}

/// <summary>Kafka's transaction states. The names are the ones that the admin client reports.</summary>
internal enum InMemoryCoordinatorState : byte
{
    Empty,
    Ongoing,
    PrepareCommit,
    PrepareAbort,
    CompleteCommit,
    CompleteAbort,
    Dead,
    PrepareEpochFence
}
