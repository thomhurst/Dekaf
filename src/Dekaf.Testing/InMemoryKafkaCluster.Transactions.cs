using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;

namespace Dekaf.Testing;

public sealed partial class InMemoryKafkaCluster
{
    // The default partition count of a broker's __consumer_offsets topic.
    private const int GroupOffsetsPartitionCount = 50;

    private readonly Dictionary<string, InMemoryTransactionalId> _transactionalIds = new(StringComparer.Ordinal);

    internal long AllocateProducerId()
    {
        return Interlocked.Increment(ref _nextProducerId);
    }

    /// <summary>
    /// Creates the coordinator state of a producer without a transactional ID. No other producer can use it.
    /// </summary>
    internal InMemoryTransactionalId CreatePrivateTransactionalId()
    {
        return new InMemoryTransactionalId(name: null, AllocateProducerId());
    }

    /// <summary>
    /// Returns the coordinator state of a transactional ID, and creates it on first use.
    /// </summary>
    internal InMemoryTransactionalId GetOrCreateTransactionalId(string name)
    {
        lock (_gate)
        {
            if (!_transactionalIds.TryGetValue(name, out InMemoryTransactionalId? transactionalId))
            {
                transactionalId = new InMemoryTransactionalId(name, AllocateProducerId());
                _transactionalIds.Add(name, transactionalId);
            }

            return transactionalId;
        }
    }

    /// <summary>
    /// Starts the initialization of a producer. This fences the producer that used the transactional ID before and
    /// aborts its open transaction. A prepared transaction stays open, because the caller decides what happens to it.
    /// </summary>
    /// <param name="transactionalId">The coordinator state of the producer.</param>
    /// <param name="session">The session from an earlier initialization of the same producer, or null.</param>
    /// <param name="identity">The key of the producer's prepared transaction.</param>
    /// <param name="preparedTransaction">The prepared transaction of the transactional ID, or null.</param>
    internal InMemoryProducerSession StartProducerInitialization(
        InMemoryTransactionalId transactionalId,
        InMemoryProducerSession? session,
        object identity,
        out IInMemoryPreparedTransaction? preparedTransaction)
    {
        TransactionCompletionSignals signals = default;
        lock (_gate)
        {
            preparedTransaction = _preparedTransactions.GetValueOrDefault(identity);
            if (session is null)
            {
                session = transactionalId.ReplaceSession();
            }
            else if (!ReferenceEquals(session, transactionalId.CurrentSession))
            {
                throw CreateProducerFencedException(transactionalId, "InitProducerId");
            }

            if (preparedTransaction is null)
            {
                signals = AbortOpenTransactionUnderLock(transactionalId);
            }
        }

        signals.Publish();
        return session;
    }

    /// <summary>
    /// Gives the producer its new epoch. Does nothing when another producer was initialized in the meantime:
    /// the next request of this producer reports that it is fenced.
    /// </summary>
    internal void FinishProducerInitialization(InMemoryTransactionalId transactionalId, InMemoryProducerSession session)
    {
        lock (_gate)
        {
            if (ReferenceEquals(session, transactionalId.CurrentSession))
            {
                transactionalId.InitializeSession(timeoutMs: null, AllocateProducerId);
            }
        }
    }

    /// <summary>
    /// Fences the producer of a transactional ID and aborts its open transaction, also a prepared one.
    /// Like a broker, this creates a transactional ID that was never used.
    /// </summary>
    internal FenceProducersResultInfo FenceProducer(string name, int timeoutMs)
    {
        InMemoryTransactionalId transactionalId = GetOrCreateTransactionalId(name);
        TransactionCompletionSignals signals;
        FenceProducersResultInfo result;
        lock (_gate)
        {
            InMemoryProducerSession session = transactionalId.ReplaceSession();
            _preparedTransactions.Remove(name);
            signals = AbortOpenTransactionUnderLock(transactionalId);
            transactionalId.InitializeSession(timeoutMs, AllocateProducerId);
            result = new FenceProducersResultInfo
            {
                TransactionalId = name,
                ErrorCode = ErrorCode.None,
                ProducerId = session.ProducerId,
                ProducerEpoch = session.ProducerEpoch
            };
        }

        signals.Publish();
        return result;
    }

    /// <summary>
    /// Registers a prepared transaction, so that a replacement producer can complete it. The prepare sends no
    /// request, so a fenced producer does not notice the fence until it completes the transaction.
    /// </summary>
    internal void RegisterPreparedTransaction(
        IInMemoryPreparedTransaction transaction,
        InMemoryTransactionMarker transactionMarker)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        lock (_gate)
        {
            if (IsFencedUnderLock(transactionMarker))
            {
                return;
            }

            if (!_preparedTransactions.TryAdd(transaction.TransactionalIdentity, transaction))
            {
                throw new TransactionException(ErrorCode.InvalidTxnState,
                    "A prepared transaction is already pending for this transactional identity.");
            }
        }
    }

    /// <summary>
    /// Returns true when a record or offset of the transaction reached the cluster.
    /// </summary>
    internal bool HasReachedCluster(InMemoryTransactionMarker transactionMarker)
    {
        lock (_gate)
        {
            return transactionMarker.ReachedCluster;
        }
    }

    /// <summary>
    /// Completes a transaction. Returns the failure when the consumer group metadata is out of date, after the
    /// transaction was aborted. Throws without a change when the producer of <paramref name="session"/> is fenced.
    /// </summary>
    internal FatalTransactionException? CompleteTransaction(
        InMemoryTransactionMarker transactionMarker,
        InMemoryProducerSession session,
        bool committed,
        Dictionary<string, InMemoryPendingGroupOffsets> pendingOffsets,
        IInMemoryPreparedTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(pendingOffsets);
        ArgumentNullException.ThrowIfNull(transactionMarker);
        ArgumentNullException.ThrowIfNull(transaction);

        TransactionCompletionSignals signals;
        FatalTransactionException? failure = null;
        lock (_gate)
        {
            // The producer completes a transaction on its own when the coordinator does not know it. A prepared
            // transaction always needs a request, because the caller may have saved its producer epoch.
            InMemoryTransactionalId transactionalId = transactionMarker.TransactionalId;
            bool sendsRequest = transactionMarker.ReachedCluster || transaction.IsPrepared;
            if (sendsRequest && !ReferenceEquals(session, transactionalId.CurrentSession))
            {
                throw CreateProducerFencedException(transactionalId, $"EndTxn ({(committed ? "commit" : "abort")})");
            }

            if (transactionMarker.State != InMemoryTransactionState.Ongoing)
            {
                throw new InvalidOperationException("The in-memory transaction is no longer active.");
            }

            if (committed)
            {
                failure = ValidatePendingGroupMetadataUnderLock(pendingOffsets);
                committed = failure is null;
            }

            if (committed)
            {
                foreach ((string groupId, InMemoryPendingGroupOffsets pending) in pendingOffsets)
                {
                    Dictionary<TopicPartition, TopicPartitionOffset> groupOffsets = GetOrCreateConsumerGroupOffsetsUnderLock(groupId);
                    for (int i = 0; i < pending.Offsets.Count; i++)
                    {
                        TopicPartitionOffset offset = pending.Offsets[i];
                        groupOffsets[new TopicPartition(offset.Topic, offset.Partition)] = offset;
                    }
                }
            }

            if (_preparedTransactions.TryGetValue(transaction.TransactionalIdentity, out IInMemoryPreparedTransaction? registered) &&
                ReferenceEquals(registered, transaction))
            {
                _preparedTransactions.Remove(transaction.TransactionalIdentity);
            }

            signals = EndTransactionUnderLock(transactionMarker, committed, sendsRequest);
        }

        signals.Publish();
        return failure;
    }

    /// <summary>
    /// Lists the transactional IDs that match the filters.
    /// </summary>
    internal List<TransactionListing> ListTransactions(Func<string, InMemoryCoordinatorState, long, long, bool> matches)
    {
        lock (_gate)
        {
            var listings = new List<TransactionListing>();
            foreach ((string name, InMemoryTransactionalId transactionalId) in _transactionalIds)
            {
                // An ID without an epoch is still being initialized.
                InMemoryProducerSession session = transactionalId.CurrentSession;
                if (session.ProducerEpoch >= 0 &&
                    matches(name, transactionalId.State, session.ProducerId, transactionalId.StartTimeMs))
                {
                    listings.Add(new TransactionListing
                    {
                        TransactionalId = name,
                        ProducerId = session.ProducerId,
                        TransactionState = transactionalId.State.ToString(),
                        CoordinatorId = 0
                    });
                }
            }

            return listings;
        }
    }

    /// <summary>
    /// Describes a transactional ID, or returns null when no producer used it.
    /// </summary>
    internal TransactionDescription? DescribeTransaction(string name)
    {
        lock (_gate)
        {
            if (!_transactionalIds.TryGetValue(name, out InMemoryTransactionalId? transactionalId) ||
                transactionalId.CurrentSession.ProducerEpoch < 0)
            {
                return null;
            }

            return new TransactionDescription
            {
                TransactionalId = name,
                ErrorCode = ErrorCode.None,
                TransactionState = transactionalId.State.ToString(),
                TransactionTimeoutMs = transactionalId.TimeoutMs,
                TransactionStartTimeMs = transactionalId.StartTimeMs,
                ProducerId = transactionalId.CurrentSession.ProducerId,
                ProducerEpoch = transactionalId.CurrentSession.ProducerEpoch,
                CoordinatorId = 0,
                TopicPartitions = [.. transactionalId.Partitions]
            };
        }
    }

    /// <summary>
    /// Returns the producers that wrote transactional records to the partition, or null when it does not exist.
    /// </summary>
    internal IReadOnlyList<ActiveProducerDescription>? DescribeTransactionalProducers(TopicPartition topicPartition)
    {
        lock (_gate)
        {
            return _topics.TryGetValue(topicPartition.Topic, out TopicState? topic) &&
                   (uint)topicPartition.Partition < (uint)topic.Partitions.Count
                ? topic.Partitions[topicPartition.Partition].DescribeTransactionalProducers()
                : null;
        }
    }

    /// <summary>
    /// Ends the open transaction of a producer on one partition. The coordinator does not notice: the transaction
    /// stays open on its other partitions. Returns null when the partition does not exist.
    /// </summary>
    internal ErrorCode? AbortPartitionTransaction(AbortTransactionSpec transaction)
    {
        TaskCompletionSource signal;
        lock (_gate)
        {
            TopicPartition topicPartition = transaction.TopicPartition;
            if (!_topics.TryGetValue(topicPartition.Topic, out TopicState? topic) ||
                (uint)topicPartition.Partition >= (uint)topic.Partitions.Count)
            {
                return null;
            }

            ErrorCode error = topic.Partitions[topicPartition.Partition].AbortTransaction(
                transaction.ProducerId,
                transaction.ProducerEpoch,
                transaction.CoordinatorEpoch);
            if (error != ErrorCode.None)
            {
                return error;
            }

            signal = _recordsChanged;
        }

        signal.TrySetResult();
        return ErrorCode.None;
    }

    private static bool IsFencedUnderLock(InMemoryTransactionMarker transactionMarker)
    {
        return !ReferenceEquals(transactionMarker.Session, transactionMarker.TransactionalId.CurrentSession);
    }

    private static FatalTransactionException CreateProducerFencedException(
        InMemoryTransactionalId transactionalId,
        string request)
    {
        return new FatalTransactionException(
            ErrorCode.ProducerFenced,
            $"{request} failed: {ErrorCode.ProducerFenced}")
        {
            TransactionalId = transactionalId.Name
        };
    }

    // The partition leader cannot tell a fence from a transaction timeout, so the producer reports an abortable
    // error. The abort that follows reports the fence.
    private static void ThrowIfProduceFencedUnderLock(
        InMemoryTransactionMarker transactionMarker,
        PartitionState partitionState,
        string topic,
        int partition)
    {
        if (!IsFencedUnderLock(transactionMarker) && !partitionState.IsFenced(transactionMarker.Session))
        {
            return;
        }

        transactionMarker.ReachedCluster = true;
        throw new AbortableTransactionException(
            ErrorCode.InvalidProducerEpoch,
            $"Produce to {topic}-{partition} failed: {ErrorCode.InvalidProducerEpoch}. The transaction must be aborted.")
        {
            TransactionalId = transactionMarker.TransactionalId.Name
        };
    }

    private static void ThrowIfOffsetsFencedUnderLock(InMemoryTransactionMarker transactionMarker, string groupId)
    {
        if (!IsFencedUnderLock(transactionMarker))
        {
            return;
        }

        transactionMarker.ReachedCluster = true;
        throw new FatalTransactionException(
            ErrorCode.InvalidProducerEpoch,
            $"TxnOffsetCommit for group '{groupId}' failed: {ErrorCode.InvalidProducerEpoch}")
        {
            TransactionalId = transactionMarker.TransactionalId.Name
        };
    }

    private static void JoinTransactionUnderLock(InMemoryTransactionMarker transactionMarker, TopicPartition partition)
    {
        transactionMarker.ReachedCluster = true;
        transactionMarker.TransactionalId.AddPartition(transactionMarker, partition);
    }

    // The broker stores group offsets in the partition that matches the Java hash code of the group ID.
    private static TopicPartition GetGroupOffsetsPartition(string groupId)
    {
        int hash = 0;
        foreach (char character in groupId)
        {
            hash = unchecked((31 * hash) + character);
        }

        return new TopicPartition(
            "__consumer_offsets",
            hash == int.MinValue ? 0 : Math.Abs(hash) % GroupOffsetsPartitionCount);
    }

    private FatalTransactionException? ValidatePendingGroupMetadataUnderLock(
        Dictionary<string, InMemoryPendingGroupOffsets> pendingOffsets)
    {
        foreach ((string groupId, InMemoryPendingGroupOffsets pending) in pendingOffsets)
        {
            for (int i = 0; i < pending.MetadataSnapshots.Count; i++)
            {
                if (ValidateConsumerGroupMetadataUnderLock(groupId, pending.MetadataSnapshots[i]) is { } failure)
                {
                    return failure;
                }
            }
        }

        return null;
    }

    private TransactionCompletionSignals AbortOpenTransactionUnderLock(InMemoryTransactionalId transactionalId)
    {
        return transactionalId.OpenTransaction is { } openTransaction
            ? EndTransactionUnderLock(openTransaction, committed: false, endsOnCoordinator: true)
            : default;
    }

    private TransactionCompletionSignals EndTransactionUnderLock(
        InMemoryTransactionMarker transactionMarker,
        bool committed,
        bool endsOnCoordinator)
    {
        transactionMarker.State = committed
            ? InMemoryTransactionState.Committed
            : InMemoryTransactionState.Aborted;

        InMemoryTransactionalId transactionalId = transactionMarker.TransactionalId;
        if (_transactionPartitions.Remove(transactionMarker, out HashSet<PartitionState>? transactionPartitions))
        {
            // The control records carry the epoch that the end of the transaction starts.
            long producerId = transactionalId.CurrentSession.ProducerId;
            short producerEpoch = (short)(transactionalId.CurrentSession.ProducerEpoch + 1);
            foreach (PartitionState partition in transactionPartitions)
            {
                partition.CompleteTransaction(transactionMarker, producerId, producerEpoch, committed);
            }
        }

        if (endsOnCoordinator)
        {
            transactionalId.EndTransaction(committed, AllocateProducerId);
        }

        bool offsetsCompleted = _pendingConsumerGroupOffsets?.Remove(transactionMarker) == true;
        TaskCompletionSource? offsetsSignal = offsetsCompleted ? _groupOffsetsChanged : null;
        if (offsetsCompleted)
        {
            _groupOffsetsChanged = null;
        }

        return new TransactionCompletionSignals(_recordsChanged, offsetsSignal);
    }

    /// <summary>Wakes the readers that waited for the transaction. Publish it outside the cluster lock.</summary>
    private readonly record struct TransactionCompletionSignals(
        TaskCompletionSource? Records,
        TaskCompletionSource? GroupOffsets)
    {
        public void Publish()
        {
            Records?.TrySetResult();
            GroupOffsets?.TrySetResult();
        }
    }
}
