using System.Reflection;
using Dekaf.Diagnostics;
using Dekaf.Errors;
using Dekaf.Internal;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;
using Dekaf.Tests.Unit.Diagnostics;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// A transactional producer whose produce requests fail, driven end to end: the real
/// <see cref="BrokerSender"/> answers each batch from a scripted broker that is also the transaction
/// coordinator, and the transaction state that results decides what commit, abort, SendOffsets and
/// the next transaction may do. A fence is fatal; every other failed batch (including a rejected
/// epoch, KIP-588) makes the transaction abortable, as in Java's
/// <c>TransactionManager.maybeTransitionToErrorState</c>.
/// </summary>
public sealed class TransactionalProduceFaultTests
{
    private const string Topic = "orders";

    [Test]
    [Arguments((short)1)]
    [Arguments((short)2)]
    [Timeout(60_000)]
    public async Task CommitAsync_AfterABatchFailedTerminally_ThrowsAbortableWithTheFailureAndSendsNoCommit(
        short transactionVersion,
        CancellationToken cancellationToken)
    {
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion,
            produceError: static (partition, _) => partition == 1 ? ErrorCode.MessageTooLarge : ErrorCode.None);

        await using ITransaction<string, string> transaction = harness.Producer.BeginTransaction();
        await transaction.ProduceAsync(Message(partition: 0), cancellationToken);
        // The caller does not await this produce: only the transaction can report the loss.
        Task<RecordMetadata> unobserved = transaction.ProduceAsync(Message(partition: 1), cancellationToken).AsTask();

        AbortableTransactionException? commitException = await Assert.That(async () => await transaction.CommitAsync(cancellationToken))
            .Throws<AbortableTransactionException>();
        await Assert.That(commitException!.ErrorCode).IsEqualTo(ErrorCode.MessageTooLarge);
        // The failed batch's own error, so the caller can see which records were lost and why.
        await Assert.That(commitException.InnerException).IsTypeOf<ProduceException>();
        await Assert.That(async () => await unobserved).Throws<ProduceException>();
        await Assert.That(harness.Broker.CommitRequests).IsEqualTo(0);

        await transaction.AbortAsync(cancellationToken);
        await Assert.That(harness.Broker.AbortRequests).IsEqualTo(1);
        await harness.CommitOneRecordAsync(partition: 0, cancellationToken);
    }

    [Test]
    [Timeout(60_000)]
    public async Task CommitAsync_AfterABatchExceededTheDeliveryTimeout_ThrowsAbortable(
        CancellationToken cancellationToken)
    {
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion: 2,
            produceError: static (partition, _) => partition == 1 ? ErrorCode.NotEnoughReplicas : ErrorCode.None,
            deliveryTimeoutMs: 1_000);

        await using ITransaction<string, string> transaction = harness.Producer.BeginTransaction();
        await transaction.ProduceAsync(Message(partition: 0), cancellationToken);
        Task<RecordMetadata> unobserved = transaction.ProduceAsync(Message(partition: 1), cancellationToken).AsTask();

        AbortableTransactionException? commitException = await Assert.That(async () => await transaction.CommitAsync(cancellationToken))
            .Throws<AbortableTransactionException>();
        await Assert.That(commitException!.InnerException).IsTypeOf<KafkaTimeoutException>();
        await Assert.That(async () => await unobserved).Throws<KafkaTimeoutException>();
        await Assert.That(harness.Broker.CommitRequests).IsEqualTo(0);
    }

    /// <summary>
    /// A fence on the produce path is fatal at once, and the rejected stamp is not resent until
    /// the delivery timeout.
    /// </summary>
    [Test]
    [Arguments((short)1)]
    [Arguments((short)2)]
    [Timeout(60_000)]
    public async Task ProduceAsync_ProducerFencedByTheBroker_FailsOnceAndTheProducerIsFatal(
        short transactionVersion,
        CancellationToken cancellationToken)
    {
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion,
            produceError: static (_, _) => ErrorCode.ProducerFenced,
            // Long enough that a retry-until-delivery-timeout would outlast the test.
            deliveryTimeoutMs: 120_000);

        ITransaction<string, string> transaction = harness.Producer.BeginTransaction();
        await Assert.That(async () => await transaction.ProduceAsync(Message(partition: 0), cancellationToken))
            .Throws<FatalTransactionException>();

        await Assert.That(harness.Broker.ProduceAttempts(partition: 0)).IsEqualTo(1);
        await Assert.That(async () => await transaction.CommitAsync(cancellationToken))
            .Throws<FatalTransactionException>();
        await Assert.That(harness.Broker.CommitRequests).IsEqualTo(0);
        await Assert.That(() => harness.Producer.BeginTransaction())
            .Throws<FatalTransactionException>();
    }

    /// <summary>
    /// A rejected epoch (which on a produce can also mean the coordinator timed the transaction
    /// out, KIP-588) or lost sequence state cannot be cured by resending the same stamp, and no
    /// record of the batch is in the transaction: the batch fails once, the transaction must
    /// abort, and after the abort the producer is usable again.
    /// </summary>
    [Test]
    [Arguments((short)1, ErrorCode.InvalidProducerEpoch)]
    [Arguments((short)2, ErrorCode.InvalidProducerEpoch)]
    [Arguments((short)2, ErrorCode.OutOfOrderSequenceNumber)]
    [Arguments((short)2, ErrorCode.UnknownProducerId)]
    [Timeout(60_000)]
    public async Task ProduceAsync_StampRejected_FailsOnceAndTheTransactionMustAbort(
        short transactionVersion,
        ErrorCode error,
        CancellationToken cancellationToken)
    {
        int failures = 0;
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion,
            produceError: (_, _) => Interlocked.Increment(ref failures) == 1 ? error : ErrorCode.None,
            deliveryTimeoutMs: 120_000);

        await using ITransaction<string, string> transaction = harness.Producer.BeginTransaction();
        AbortableTransactionException? produceException = await Assert.That(
                async () => await transaction.ProduceAsync(Message(partition: 0), cancellationToken))
            .Throws<AbortableTransactionException>();
        await Assert.That(produceException!.ErrorCode).IsEqualTo(error);

        await Assert.That(harness.Broker.ProduceAttempts(partition: 0)).IsEqualTo(1);
        await Assert.That(async () => await transaction.CommitAsync(cancellationToken))
            .Throws<AbortableTransactionException>();
        await Assert.That(harness.Broker.CommitRequests).IsEqualTo(0);

        await transaction.AbortAsync(cancellationToken);
        await Assert.That(harness.Broker.AbortRequests).IsEqualTo(1);
        await harness.CommitOneRecordAsync(partition: 0, cancellationToken);
    }

    /// <summary>
    /// Offsets sent into an abortable transaction would be lost with it: SendOffsetsToTransaction
    /// refuses before contacting the coordinator (Java parity).
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task SendOffsetsToTransactionAsync_InAbortableError_ThrowsWithoutContactingTheCoordinator(
        CancellationToken cancellationToken)
    {
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion: 2,
            produceError: static (_, _) => ErrorCode.MessageTooLarge);

        await using ITransaction<string, string> transaction = harness.Producer.BeginTransaction();
        await Assert.That(async () => await transaction.ProduceAsync(Message(partition: 0), cancellationToken))
            .Throws<ProduceException>();
        int requestsBefore = harness.Broker.CoordinatorRequests;

        AbortableTransactionException? exception = await Assert.That(async () => await transaction.SendOffsetsToTransactionAsync(
                [new TopicPartitionOffset("input", 0, 42)],
                "consumer-group",
                cancellationToken))
            .Throws<AbortableTransactionException>();
        await Assert.That(exception!.InnerException).IsTypeOf<ProduceException>();
        await Assert.That(harness.Broker.CoordinatorRequests).IsEqualTo(requestsBefore);
    }

    /// <summary>
    /// Every failure path of a pooled batch ends in the batch's own failure completion (a produce
    /// error, the delivery timeout, a reroute that finds no leader, a local rejection, a purge,
    /// disposal), so the transaction is told there exactly once per batch, with the batch's
    /// stamp, before any record completes.
    /// </summary>
    [Test]
    public async Task ReadyBatchFailure_ReportsOnceWithItsStampBeforeTheRecordsComplete()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            TransactionalId = "txn-produce-fault"
        };
        await using var accumulator = new RecordAccumulator(options);
        await using var sourcePool = new ValueTaskSourcePool<RecordMetadata>();
        PooledValueTaskSource<RecordMetadata>[] sources = System.Buffers.ArrayPool<PooledValueTaskSource<RecordMetadata>>.Shared.Rent(1);
        sources[0] = sourcePool.Rent();
        ValueTask<RecordMetadata> completion = sources[0].Task;
        var reports = new List<(long ProducerId, short Epoch, ErrorCode ErrorCode, Exception Failure, bool Completed)>();
        accumulator.OnTransactionalBatchFailed = (producerId, epoch, errorCode, failure) =>
        {
            reports.Add((producerId, epoch, errorCode, failure, completion.IsCompleted));
            return true;
        };

        var batch = new ReadyBatch(accumulator);
        batch.Initialize(
            new TopicPartition(Topic, 0),
            new Dekaf.Protocol.Records.RecordBatch
            {
                Records = Array.Empty<Dekaf.Protocol.Records.Record>(),
                ProducerId = 42,
                ProducerEpoch = 5
            },
            sources,
            completionSourcesCount: 1,
            recordCount: 1,
            dataSize: 100);
        batch.MarkPreSerialized();
        var leaderLost = new KafkaException(ErrorCode.LeaderNotAvailable, "No leader available for orders-0");

        batch.Fail(leaderLost);
        batch.Fail(new ObjectDisposedException("again"));

        await Assert.That(reports.Count).IsEqualTo(1);
        await Assert.That(reports[0].ProducerId).IsEqualTo(42L);
        await Assert.That(reports[0].Epoch).IsEqualTo((short)5);
        await Assert.That(reports[0].ErrorCode).IsEqualTo(ErrorCode.LeaderNotAvailable);
        await Assert.That(reports[0].Failure).IsSameReferenceAs(leaderLost);
        await Assert.That(reports[0].Completed).IsFalse();
        await Assert.That(async () => await completion).Throws<KafkaException>();
    }

    /// <summary>
    /// Records of an aborted transaction that the abort finds still buffered fail with it and are
    /// never sent; records already sent are answered first. Either way the next transaction sends
    /// only its own record, under the epoch the abort left, from sequence 0.
    /// </summary>
    [Test]
    [Arguments((short)1)]
    [Arguments((short)2)]
    [Timeout(60_000)]
    public async Task AbortAsync_WithUnsentRecords_NeverSendsThemInTheNextTransaction(
        short transactionVersion,
        CancellationToken cancellationToken)
    {
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion,
            produceError: static (_, _) => ErrorCode.None,
            // Keeps fire-and-forget records buffered until the abort.
            lingerMs: 60_000);

        ITransaction<string, string> aborted = harness.Producer.BeginTransaction();
        var abortedDeliveries = new TaskCompletionSource<Exception?>[3];
        for (int i = 0; i < abortedDeliveries.Length; i++)
        {
            var delivery = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            abortedDeliveries[i] = delivery;
            await harness.Producer.FireAsync(Message(partition: 0), (_, error) => delivery.TrySetResult(error));
        }

        await aborted.AbortAsync(cancellationToken);
        await aborted.DisposeAsync();

        // The abort settles every record of the aborted transaction before it completes.
        foreach (TaskCompletionSource<Exception?> delivery in abortedDeliveries)
        {
            await Assert.That(delivery.Task.IsCompleted).IsTrue();
            Exception? error = await delivery.Task;
            if (error is not null)
            {
                await Assert.That(error).IsTypeOf<ProduceException>();
                await Assert.That(((ProduceException)error).Kind).IsEqualTo(ProduceErrorKind.TransactionAborted);
            }
        }

        int sentBeforeNext = harness.Broker.ProducedBatches.Count;
        short epochAfterAbort = harness.Broker.CurrentEpoch;
        await harness.CommitOneRecordAsync(partition: 0, cancellationToken);

        ProducedBatch[] sentInNext = harness.Broker.ProducedBatches.Skip(sentBeforeNext).ToArray();
        await Assert.That(sentInNext.Length).IsEqualTo(1);
        await Assert.That(sentInNext[0].ProducerEpoch).IsEqualTo(epochAfterAbort);
        await Assert.That(sentInNext[0].RecordCount).IsEqualTo(1);
        await Assert.That(sentInNext[0].BaseSequence).IsEqualTo(0);
    }

    /// <summary>
    /// A batch in flight when the transaction aborts belongs to it: EndTxn(abort) waits for its
    /// answer (an abort marker ahead of the batch would leave its records outside the aborted
    /// transaction, TV1's hanging-transaction risk). The answer here rejects the epoch, which is
    /// abortable and changes nothing for a transaction already aborting; the abort completes and
    /// the next transaction starts under the new epoch at sequence 0.
    /// </summary>
    [Test]
    [Arguments((short)1, false)]
    [Arguments((short)2, false)]
    [Arguments((short)1, true)]
    [Arguments((short)2, true)]
    [Timeout(60_000)]
    public async Task AbortAsync_WithARequestInFlight_WaitsForItsAnswerAndLeavesTheNextTransactionUsable(
        short transactionVersion,
        bool withRetryPolicy,
        CancellationToken cancellationToken)
    {
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion,
            produceError: static (_, attempt) => attempt == 1 ? ErrorCode.InvalidProducerEpoch : ErrorCode.None,
            deliveryTimeoutMs: 120_000,
            retryPolicy: withRetryPolicy ? new ImmediateRetryPolicy() : null);
        harness.Broker.HoldProduceResponse = attempt => attempt == 1 ? releaseFirst.Task : null;

        ITransaction<string, string> aborted = harness.Producer.BeginTransaction();
        Task<RecordMetadata> inFlight = aborted.ProduceAsync(Message(partition: 0), cancellationToken).AsTask();
        await harness.Broker.WaitForProduceAttemptsAsync(1, cancellationToken);
        Task abort = aborted.AbortAsync(cancellationToken).AsTask();

        // Gives an abort that does not wait for the batch the time to send EndTxn.
        await Task.Delay(200, cancellationToken);
        await Assert.That(harness.Broker.AbortRequests).IsEqualTo(0);

        releaseFirst.SetResult();
        await abort;
        await aborted.DisposeAsync();
        await Assert.That(async () => await inFlight).Throws<AbortableTransactionException>();
        await Assert.That(harness.Broker.AbortRequests).IsEqualTo(1);

        short epochAfterAbort = harness.Broker.CurrentEpoch;
        await harness.CommitOneRecordAsync(partition: 0, cancellationToken);
        ProducedBatch last = harness.Broker.ProducedBatches[^1];
        await Assert.That(last.ProducerEpoch).IsEqualTo(epochAfterAbort);
        await Assert.That(last.BaseSequence).IsEqualTo(0);
    }

    /// <summary>
    /// A produce that passed its state check before the abort but is still awaiting its async
    /// serializer when the abort ends belongs to the aborted transaction. Once it resumes it must
    /// fail with <see cref="ProduceErrorKind.TransactionAborted"/>; it must not be appended after
    /// the abort reopens appends and then be sent outside the aborted transaction or in the next.
    /// </summary>
    [Test]
    [Arguments((short)1)]
    [Arguments((short)2)]
    [Timeout(60_000)]
    public async Task AbortAsync_ProduceStillSerializingWhenTheAbortEnds_FailsAndIsNeverSent(
        short transactionVersion,
        CancellationToken cancellationToken)
    {
        var serializer = new HeldAsyncStringSerializer(heldValue: "admitted-before-abort");
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion,
            produceError: static (_, _) => ErrorCode.None,
            asyncValueSerializer: serializer);

        ITransaction<string, string> aborted = harness.Producer.BeginTransaction();
        Task<RecordMetadata> stale = aborted.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = Topic,
            Key = "key",
            Value = "admitted-before-abort",
            Partition = 0
        }, cancellationToken).AsTask();
        await serializer.Entered.WaitAsync(cancellationToken);

        await aborted.AbortAsync(cancellationToken);
        await aborted.DisposeAsync();
        int sentBeforeRelease = harness.Broker.ProducedBatches.Count;

        serializer.Release();
        ProduceException? exception = await Assert.That(async () => await stale).Throws<ProduceException>();
        await Assert.That(exception!.Kind).IsEqualTo(ProduceErrorKind.TransactionAborted);

        await harness.CommitOneRecordAsync(partition: 0, cancellationToken);
        ProducedBatch[] sentAfterRelease = harness.Broker.ProducedBatches.Skip(sentBeforeRelease).ToArray();
        await Assert.That(sentAfterRelease.Length).IsEqualTo(1);
        await Assert.That(sentAfterRelease[0].RecordCount).IsEqualTo(1);
        await Assert.That(sentAfterRelease[0].BaseSequence).IsEqualTo(0);
    }

    /// <summary>
    /// The commit form of the test above. A produce admitted while the transaction was open but
    /// still awaiting its async serializer when the commit ends is not part of the commit. Once it
    /// resumes it must fail with <see cref="ProduceErrorKind.TransactionAborted"/>; it must not be
    /// appended after EndTxn and then be sent outside any transaction the producer tracks. A record
    /// that appended before the commit is sent and committed.
    /// </summary>
    [Test]
    [Arguments((short)1)]
    [Arguments((short)2)]
    [Timeout(60_000)]
    public async Task CommitAsync_ProduceStillSerializingWhenTheCommitEnds_FailsAndIsNeverSent(
        short transactionVersion,
        CancellationToken cancellationToken)
    {
        var serializer = new HeldAsyncStringSerializer(heldValue: "admitted-before-commit");
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion,
            produceError: static (_, _) => ErrorCode.None,
            asyncValueSerializer: serializer);

        ITransaction<string, string> committed = harness.Producer.BeginTransaction();
        await committed.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = Topic,
            Key = "key",
            Value = "committed",
            Partition = 0
        }, cancellationToken);
        Task<RecordMetadata> stale = committed.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = Topic,
            Key = "key",
            Value = "admitted-before-commit",
            Partition = 0
        }, cancellationToken).AsTask();
        await serializer.Entered.WaitAsync(cancellationToken);

        await committed.CommitAsync(cancellationToken);
        await committed.DisposeAsync();
        await Assert.That(harness.Broker.ProducedBatches.Sum(batch => batch.RecordCount)).IsEqualTo(1);
        int sentBeforeRelease = harness.Broker.ProducedBatches.Count;

        serializer.Release();
        ProduceException? exception = await Assert.That(async () => await stale).Throws<ProduceException>();
        await Assert.That(exception!.Kind).IsEqualTo(ProduceErrorKind.TransactionAborted);

        await harness.CommitOneRecordAsync(partition: 0, cancellationToken);
        ProducedBatch[] sentAfterRelease = harness.Broker.ProducedBatches.Skip(sentBeforeRelease).ToArray();
        await Assert.That(sentAfterRelease.Length).IsEqualTo(1);
        await Assert.That(sentAfterRelease[0].RecordCount).IsEqualTo(1);
    }

    /// <summary>
    /// The KIP-939 prepare form of the commit test above. A produce admitted while the transaction
    /// was open but still awaiting its async serializer when the prepare ends is not part of the
    /// prepared transaction, whose contents are fixed once PrepareAsync returns. Once it resumes it
    /// must fail with <see cref="ProduceErrorKind.TransactionAborted"/>; it must not be appended
    /// and then sent while the prepared transaction waits for completion, where it would join the
    /// transaction or race its EndTxn. A record that appended before the prepare is sent first.
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task PrepareAsync_ProduceStillSerializingWhenThePrepareEnds_FailsAndIsNeverSent(
        CancellationToken cancellationToken)
    {
        var serializer = new HeldAsyncStringSerializer(heldValue: "admitted-before-prepare");
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion: 3,
            produceError: static (_, _) => ErrorCode.None,
            asyncValueSerializer: serializer,
            enableTwoPhaseCommit: true);

        ITransaction<string, string> prepared = harness.Producer.BeginTransaction();
        await prepared.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = Topic,
            Key = "key",
            Value = "prepared",
            Partition = 0
        }, cancellationToken);
        Task<RecordMetadata> stale = prepared.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = Topic,
            Key = "key",
            Value = "admitted-before-prepare",
            Partition = 0
        }, cancellationToken).AsTask();
        await serializer.Entered.WaitAsync(cancellationToken);

        PreparedTransactionState preparedState = await prepared.PrepareAsync(cancellationToken);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.PreparedTransaction);
        await Assert.That(harness.Broker.ProducedBatches.Sum(batch => batch.RecordCount)).IsEqualTo(1);
        int sentBeforeRelease = harness.Broker.ProducedBatches.Count;

        serializer.Release();
        ProduceException? exception = await Assert.That(async () => await stale).Throws<ProduceException>();
        await Assert.That(exception!.Kind).IsEqualTo(ProduceErrorKind.TransactionAborted);
        await Assert.That(harness.Broker.ProducedBatches.Count).IsEqualTo(sentBeforeRelease);

        await harness.Producer.CompletePreparedTransactionAsync(preparedState, committed: true, cancellationToken);
        await prepared.DisposeAsync();
        await Assert.That(harness.Broker.CommitRequests).IsEqualTo(1);
        await Assert.That(harness.Broker.ProducedBatches.Count).IsEqualTo(sentBeforeRelease);
    }

    /// <summary>
    /// The prepare's second flush (after the fence) waits for a record that appended before the
    /// fence, so it is part of the prepared transaction, and only then publishes the prepared
    /// state. The prepare is driven in its two steps, and the record's produce response is held,
    /// so the record is still undelivered when the second flush starts.
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task PrepareFlush_RecordAppendedBeforeTheFence_IsSentBeforeThePreparedStateIsPublished(
        CancellationToken cancellationToken)
    {
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion: 3,
            produceError: static (_, _) => ErrorCode.None,
            enableTwoPhaseCommit: true);
        harness.Broker.HoldProduceResponse = attempt => attempt == 1 ? releaseFirst.Task : null;

        ITransaction<string, string> transaction = harness.Producer.BeginTransaction();
        int ownerToken = harness.Producer.TransactionOwnerToken;
        Task<RecordMetadata> appended = transaction.ProduceAsync(Message(partition: 0), cancellationToken).AsTask();
        await harness.Broker.WaitForProduceAttemptsAsync(1, cancellationToken);

        PreparedTransactionState preparedState = harness.Producer.PrepareCurrentTransaction(ownerToken);
        Task flush = harness.Producer.FlushPreparedTransactionAsync(preparedState, ownerToken, cancellationToken).AsTask();
        // The record's response is held, so a second flush that waits for it cannot have finished.
        await Assert.That(flush.IsCompleted).IsFalse();
        await Assert.That(harness.Producer._preparedTransactionState.HasTransaction).IsFalse();

        releaseFirst.SetResult();
        await flush;
        await Assert.That(appended.IsCompletedSuccessfully).IsTrue();
        await Assert.That(harness.Producer._preparedTransactionState).IsEqualTo(preparedState);
        await appended;

        await harness.Producer.CompletePreparedTransactionAsync(preparedState, committed: true, cancellationToken);
        await transaction.DisposeAsync();
        await Assert.That(harness.Broker.ProducedBatches.Sum(batch => batch.RecordCount)).IsEqualTo(1);
        await Assert.That(harness.Broker.CommitRequests).IsEqualTo(1);
    }

    /// <summary>
    /// A batch that fails during the prepare's second flush makes the transaction abortable: the
    /// prepare fails, the prepared state is never published, and the caller can abort. The
    /// produce response is held until the second flush runs, so the batch fails during it.
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task PrepareFlush_BatchFailsDuringTheSecondFlush_ThrowsAbortableAndPublishesNothing(
        CancellationToken cancellationToken)
    {
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion: 3,
            produceError: static (partition, _) => partition == 1 ? ErrorCode.MessageTooLarge : ErrorCode.None,
            enableTwoPhaseCommit: true);
        harness.Broker.HoldProduceResponse = attempt => attempt == 1 ? releaseFirst.Task : null;

        await using ITransaction<string, string> transaction = harness.Producer.BeginTransaction();
        int ownerToken = harness.Producer.TransactionOwnerToken;
        Task<RecordMetadata> failing = transaction.ProduceAsync(Message(partition: 1), cancellationToken).AsTask();
        await harness.Broker.WaitForProduceAttemptsAsync(1, cancellationToken);

        PreparedTransactionState preparedState = harness.Producer.PrepareCurrentTransaction(ownerToken);
        Task flush = harness.Producer.FlushPreparedTransactionAsync(preparedState, ownerToken, cancellationToken).AsTask();
        releaseFirst.SetResult();
        AbortableTransactionException? exception = await Assert.That(async () => await flush).Throws<AbortableTransactionException>();
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.MessageTooLarge);
        await Assert.That(async () => await failing).Throws<ProduceException>();
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.AbortableError);
        await Assert.That(harness.Producer._preparedTransactionState.HasTransaction).IsFalse();

        await transaction.AbortAsync(cancellationToken);
        await Assert.That(harness.Broker.CommitRequests).IsEqualTo(0);
        await Assert.That(harness.Broker.AbortRequests).IsEqualTo(1);
    }

    /// <summary>
    /// A second flush that is cancelled leaves records possibly unsent, so the transaction becomes
    /// abortable instead of staying prepared, and the prepared state is never published. The
    /// produce response is held, so the record is still undelivered when the flush is cancelled.
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task PrepareFlush_Cancelled_MakesTheTransactionAbortableAndPublishesNothing(
        CancellationToken cancellationToken)
    {
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion: 3,
            produceError: static (_, _) => ErrorCode.None,
            enableTwoPhaseCommit: true);
        harness.Broker.HoldProduceResponse = attempt => attempt == 1 ? releaseFirst.Task : null;

        await using ITransaction<string, string> transaction = harness.Producer.BeginTransaction();
        int ownerToken = harness.Producer.TransactionOwnerToken;
        Task<RecordMetadata> pending = transaction.ProduceAsync(Message(partition: 0), cancellationToken).AsTask();
        await harness.Broker.WaitForProduceAttemptsAsync(1, cancellationToken);

        PreparedTransactionState preparedState = harness.Producer.PrepareCurrentTransaction(ownerToken);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.That(async () =>
                await harness.Producer.FlushPreparedTransactionAsync(preparedState, ownerToken, cancelled.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.AbortableError);
        await Assert.That(harness.Producer._preparedTransactionState.HasTransaction).IsFalse();

        releaseFirst.SetResult();
        await pending;
        await transaction.AbortAsync(cancellationToken);
        await Assert.That(harness.Broker.CommitRequests).IsEqualTo(0);
        await Assert.That(harness.Broker.AbortRequests).IsEqualTo(1);
    }

    /// <summary>
    /// A prepare whose second flush resumes after its transaction was aborted and a later one was
    /// prepared fails without touching the later transaction: it must not overwrite the prepared
    /// state the later transaction completes with, nor make it abortable.
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task PrepareFlush_ResumingAfterALaterTransactionWasPrepared_LeavesThatTransactionAlone(
        CancellationToken cancellationToken)
    {
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion: 3,
            produceError: static (_, _) => ErrorCode.None,
            enableTwoPhaseCommit: true);

        ITransaction<string, string> first = harness.Producer.BeginTransaction();
        int firstOwnerToken = harness.Producer.TransactionOwnerToken;
        await first.ProduceAsync(Message(partition: 0), cancellationToken);
        PreparedTransactionState firstState = harness.Producer.PrepareCurrentTransaction(firstOwnerToken);
        await first.AbortAsync(cancellationToken);
        await first.DisposeAsync();

        ITransaction<string, string> second = harness.Producer.BeginTransaction();
        await second.ProduceAsync(Message(partition: 0), cancellationToken);
        PreparedTransactionState secondState = await second.PrepareAsync(cancellationToken);
        await Assert.That(secondState).IsNotEqualTo(firstState);

        await Assert.That(async () =>
                await harness.Producer.FlushPreparedTransactionAsync(firstState, firstOwnerToken, cancellationToken))
            .Throws<InvalidOperationException>();
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.PreparedTransaction);
        await Assert.That(harness.Producer._preparedTransactionState).IsEqualTo(secondState);

        await harness.Producer.CompletePreparedTransactionAsync(secondState, committed: true, cancellationToken);
        await second.DisposeAsync();
        await Assert.That(harness.Broker.CommitRequests).IsEqualTo(1);
    }

    /// <summary>
    /// The fire-and-forget form of the abort test above: a FireAsync admitted before the abort that is
    /// still awaiting its async serializer when the abort ends must not append after the abort
    /// reopens appends. With a delivery handler the handler receives
    /// <see cref="ProduceErrorKind.TransactionAborted"/>; either way the record is never sent.
    /// </summary>
    [Test]
    [Arguments((short)1, false)]
    [Arguments((short)1, true)]
    [Arguments((short)2, false)]
    [Arguments((short)2, true)]
    [Timeout(60_000)]
    public async Task AbortAsync_FireStillSerializingWhenTheAbortEnds_IsNeverSent(
        short transactionVersion,
        bool withDeliveryHandler,
        CancellationToken cancellationToken)
    {
        var serializer = new HeldAsyncStringSerializer(heldValue: "admitted-before-abort");
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion,
            produceError: static (_, _) => ErrorCode.None,
            asyncValueSerializer: serializer);

        ITransaction<string, string> aborted = harness.Producer.BeginTransaction();
        var message = new ProducerMessage<string, string>
        {
            Topic = Topic,
            Key = "key",
            Value = "admitted-before-abort",
            Partition = 0
        };
        var delivery = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task stale = (withDeliveryHandler
            ? harness.Producer.FireAsync(message, (_, error) => delivery.TrySetResult(error))
            : harness.Producer.FireAsync(message)).AsTask();
        await serializer.Entered.WaitAsync(cancellationToken);

        await aborted.AbortAsync(cancellationToken);
        await aborted.DisposeAsync();
        int sentBeforeRelease = harness.Broker.ProducedBatches.Count;

        serializer.Release();
        await stale.WaitAsync(cancellationToken);
        if (withDeliveryHandler)
        {
            Exception? error = await delivery.Task.WaitAsync(cancellationToken);
            await Assert.That(error).IsTypeOf<ProduceException>();
            await Assert.That(((ProduceException)error!).Kind).IsEqualTo(ProduceErrorKind.TransactionAborted);
        }

        await harness.CommitOneRecordAsync(partition: 0, cancellationToken);
        ProducedBatch[] sentAfterRelease = harness.Broker.ProducedBatches.Skip(sentBeforeRelease).ToArray();
        await Assert.That(sentAfterRelease.Length).IsEqualTo(1);
        await Assert.That(sentAfterRelease[0].RecordCount).IsEqualTo(1);
        await Assert.That(sentAfterRelease[0].BaseSequence).IsEqualTo(0);
    }

    /// <summary>
    /// A produce passes its admission check and then blocks in a synchronous serializer (or an
    /// interceptor) for the whole abort: close, purge, EndTxn and reopen. The generation read at
    /// admission reaches the accumulator's commit point, so the record is rejected with
    /// TransactionAborted instead of being appended after appends reopen and sent outside the
    /// aborted transaction. Covers the awaited ProduceAsync fast path and the FireAsync path, with
    /// the block in the serializer or in a serializer preparer (IAsyncSerializerPreparer) that
    /// completes synchronously.
    /// </summary>
    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    [Timeout(60_000)]
    public async Task AbortAsync_ProduceBlockedInASynchronousSerializerAcrossTheAbort_FailsAndIsNeverSent(
        bool fireAndForget,
        bool blockInPreparer,
        CancellationToken cancellationToken)
    {
        using BlockingStringSerializer serializer = blockInPreparer
            ? new BlockingPreparedStringSerializer(heldValue: "admitted-before-abort")
            : new BlockingStringSerializer(heldValue: "admitted-before-abort");
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion: 2,
            produceError: static (_, _) => ErrorCode.None,
            valueSerializer: serializer);

        ITransaction<string, string> aborted = harness.Producer.BeginTransaction();
        var stale = new ProducerMessage<string, string>
        {
            Topic = Topic,
            Key = "key",
            Value = "admitted-before-abort",
            Partition = 0
        };
        var delivery = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var produce = Task.Run(async () =>
        {
            if (fireAndForget)
            {
                await harness.Producer.FireAsync(stale, (_, error) => delivery.TrySetResult(error));
                return;
            }

            try
            {
                await aborted.ProduceAsync(stale, cancellationToken);
                delivery.TrySetResult(null);
            }
            catch (Exception ex)
            {
                delivery.TrySetResult(ex);
            }
        }, cancellationToken);
        await serializer.Entered.WaitAsync(cancellationToken);

        await aborted.AbortAsync(cancellationToken);
        await aborted.DisposeAsync();
        int sentBeforeRelease = harness.Broker.ProducedBatches.Count;

        serializer.Release();
        await produce.WaitAsync(cancellationToken);
        Exception? error = await delivery.Task.WaitAsync(cancellationToken);
        await Assert.That(error).IsTypeOf<ProduceException>();
        await Assert.That(((ProduceException)error!).Kind).IsEqualTo(ProduceErrorKind.TransactionAborted);

        await harness.CommitOneRecordAsync(partition: 0, cancellationToken);
        ProducedBatch[] sentAfterRelease = harness.Broker.ProducedBatches.Skip(sentBeforeRelease).ToArray();
        await Assert.That(sentAfterRelease.Length).IsEqualTo(1);
        await Assert.That(sentAfterRelease[0].RecordCount).IsEqualTo(1);
    }

    /// <summary>
    /// With a retry policy, a produce whose first attempt failed retriably is retried. If an abort
    /// ran before the retry, the retry must carry the generation of the first admission to the
    /// append commit point; admitting it afresh would read the next generation and let the record
    /// join whatever follows the abort. The abort here runs between the retry wrapper's own check
    /// and the attempt's admission.
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task ProduceAsync_RetryAfterAnAbortStartedBeforeTheAttempt_IsRejected(
        CancellationToken cancellationToken)
    {
        var serializer = new FailOnceStringSerializer(failingValue: "retried");
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion: 2,
            produceError: static (_, _) => ErrorCode.None,
            valueSerializer: serializer,
            retryPolicy: new ImmediateRetryPolicy());

        await using ITransaction<string, string> transaction = harness.Producer.BeginTransaction();
        RecordAccumulator accumulator = harness.Producer.RecordAccumulator;
        harness.Producer.BeforeProduceRetryAttemptForTest = () =>
        {
            harness.Producer.BeforeProduceRetryAttemptForTest = null;
            // A whole abort cycle's generation change, in the window before the attempt.
            accumulator.CloseTransactionalAppends();
            accumulator.ReopenTransactionalAppends();
        };

        ProduceException? exception = await Assert.That(async () => await transaction.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = Topic,
            Key = "key",
            Value = "retried",
            Partition = 0
        }, cancellationToken))
            .Throws<ProduceException>();
        await Assert.That(exception!.Kind).IsEqualTo(ProduceErrorKind.TransactionAborted);
        await Assert.That(serializer.Calls).IsEqualTo(2);
        await Assert.That(harness.Broker.ProducedBatches.Count).IsEqualTo(0);
    }

    /// <summary>
    /// A transaction handle is bound to the generation it was created in. A produce through the
    /// handle that passes the handle's own checks while an abort starts (here the abort's
    /// generation change lands between those checks and the producer's admission) carries the
    /// handle's generation and is rejected at the append commit point; reading the generation at
    /// the producer's admission would pick up the post-abort value and let the record through.
    /// </summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(60_000)]
    public async Task TransactionHandleProduce_AfterTheHandlesGenerationWasAborted_IsRejected(
        bool componentwise,
        CancellationToken cancellationToken)
    {
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion: 2,
            produceError: static (_, _) => ErrorCode.None);

        await using ITransaction<string, string> transaction = harness.Producer.BeginTransaction();
        RecordAccumulator accumulator = harness.Producer.RecordAccumulator;
        // An abort's generation change after the handle was created; the transaction state is
        // left as it was, as it is for a produce that already passed the handle's checks.
        accumulator.CloseTransactionalAppends();
        accumulator.ReopenTransactionalAppends();

        ProduceException? exception = await Assert.That(async () =>
            {
                if (componentwise)
                {
                    await transaction.ProduceAsync(Topic, "key", "value", cancellationToken);
                }
                else
                {
                    await transaction.ProduceAsync(Message(partition: 0), cancellationToken);
                }
            })
            .Throws<ProduceException>();
        await Assert.That(exception!.Kind).IsEqualTo(ProduceErrorKind.TransactionAborted);
        await Assert.That(harness.Broker.ProducedBatches.Count).IsEqualTo(0);
    }

    /// <summary>
    /// The componentwise FireAsync falls back to the message-based path when interceptors are
    /// configured. The fallback must forward the generation the componentwise entry point read,
    /// not read it again: here the abort's generation change lands during the interceptor, after
    /// the componentwise admission, and the record must be rejected at the append commit point.
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task FireAsync_ComponentwiseWithInterceptors_KeepsTheAdmissionGeneration(
        CancellationToken cancellationToken)
    {
        RecordAccumulator? accumulator = null;
        var interceptor = new CallbackInterceptor(() =>
        {
            accumulator!.CloseTransactionalAppends();
            accumulator.ReopenTransactionalAppends();
        });
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion: 2,
            produceError: static (_, _) => ErrorCode.None,
            interceptors: [interceptor]);
        accumulator = harness.Producer.RecordAccumulator;

        await using ITransaction<string, string> transaction = harness.Producer.BeginTransaction();
        try
        {
            // Fire-and-forget: the rejection is logged, not thrown.
            await harness.Producer.FireAsync(Topic, "key", "value");
        }
        catch (ProduceException)
        {
        }

        await harness.Producer.FlushAsync(cancellationToken);
        await Assert.That(interceptor.Calls).IsEqualTo(1);
        await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        await Assert.That(harness.Broker.ProducedBatches.Count).IsEqualTo(0);
    }

    private sealed class CallbackInterceptor(Action onSend) : IProducerInterceptor<string, string>
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public ProducerMessage<string, string> OnSend(ProducerMessage<string, string> message)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                onSend();
            }

            return message;
        }

        public void OnAcknowledgement(RecordMetadata metadata, Exception? exception)
        {
        }
    }

    /// <summary>
    /// A produce whose admission read the generation during an abort (after the abort advanced
    /// it) and whose state check then ran only after the next transaction began carries that
    /// value into the next transaction. BeginTransaction gives every transaction a generation of
    /// its own, so a value read during the abort can never match it: the record is rejected at
    /// the append commit point instead of joining the next transaction.
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task ProduceAsync_AdmittedDuringAnAbort_IsRejectedInTheNextTransaction(
        CancellationToken cancellationToken)
    {
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion: 2,
            produceError: static (_, _) => ErrorCode.None);
        RecordAccumulator accumulator = harness.Producer.RecordAccumulator;

        ITransaction<string, string> aborted = harness.Producer.BeginTransaction();
        await aborted.AbortAsync(cancellationToken);
        await aborted.DisposeAsync();
        // What an admission read during the abort sees: the abort has advanced the generation
        // and nothing has changed it since.
        int readDuringAbort = accumulator.TransactionalAppendGeneration;

        await using ITransaction<string, string> next = harness.Producer.BeginTransaction();
        int sentBefore = harness.Broker.ProducedBatches.Count;

        // The produce's state check runs now, in the next transaction, with the generation it
        // read during the abort.
        MethodInfo produce = typeof(KafkaProducer<string, string>)
            .GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(m => m.Name == "ProduceAsync"
                && m.GetParameters() is { Length: 4 } p
                && p[0].ParameterType == typeof(ProducerMessage<string, string>)
                && p[2].ParameterType == typeof(int));
        object mode = Enum.Parse(produce.GetParameters()[1].ParameterType, "Async");
        var result = (ValueTask<RecordMetadata>)produce.Invoke(
            harness.Producer, [Message(partition: 0), mode, readDuringAbort, cancellationToken])!;

        ProduceException? exception = await Assert.That(async () => await result).Throws<ProduceException>();
        await Assert.That(exception!.Kind).IsEqualTo(ProduceErrorKind.TransactionAborted);

        await next.ProduceAsync(Message(partition: 0), cancellationToken);
        await next.CommitAsync(cancellationToken);
        ProducedBatch[] sent = harness.Broker.ProducedBatches.Skip(sentBefore).ToArray();
        await Assert.That(sent.Length).IsEqualTo(1);
        await Assert.That(sent[0].RecordCount).IsEqualTo(1);
    }

    public enum ProduceEntryPoint
    {
        HandleMessage,
        HandleFields,
        Producer,
        Fire,
        FireFields,
        FireWithHandler
    }

    /// <summary>
    /// A record that fails before it is appended has no batch to report it, so the produce itself
    /// makes the transaction abortable, as Java's <c>KafkaProducer.doSend</c> does for an
    /// <c>ApiException</c>. The other record of the transaction was already delivered.
    /// </summary>
    [Test]
    [Arguments(ProduceEntryPoint.HandleMessage, false)]
    [Arguments(ProduceEntryPoint.HandleFields, false)]
    [Arguments(ProduceEntryPoint.Producer, false)]
    [Arguments(ProduceEntryPoint.Fire, false)]
    [Arguments(ProduceEntryPoint.FireFields, false)]
    [Arguments(ProduceEntryPoint.FireWithHandler, false)]
    [Arguments(ProduceEntryPoint.HandleMessage, true)]
    [Arguments(ProduceEntryPoint.Fire, true)]
    [Arguments(ProduceEntryPoint.FireWithHandler, true)]
    [Timeout(60_000)]
    public async Task CommitAsync_AfterARecordFailedBeforeAppend_ThrowsAbortableAndSendsNoCommit(
        ProduceEntryPoint entryPoint,
        bool asyncSerializer,
        CancellationToken cancellationToken)
    {
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion: 2,
            produceError: static (_, _) => ErrorCode.None,
            asyncValueSerializer: asyncSerializer ? new HeldAsyncStringSerializer("never held") : null);
        KafkaProducer<string, string> producer = harness.Producer;
        string tooLarge = new('x', 2 * 1024 * 1024);
        var message = new ProducerMessage<string, string> { Topic = Topic, Key = "key", Value = tooLarge, Partition = 1 };

        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.ProduceAsync(Message(partition: 0), cancellationToken);

        Exception? failure = null;
        try
        {
            switch (entryPoint)
            {
                case ProduceEntryPoint.HandleMessage:
                    await transaction.ProduceAsync(message, cancellationToken);
                    break;
                case ProduceEntryPoint.HandleFields:
                    await transaction.ProduceAsync(Topic, "key", tooLarge, cancellationToken);
                    break;
                case ProduceEntryPoint.Producer:
                    await producer.ProduceAsync(message, cancellationToken);
                    break;
                case ProduceEntryPoint.Fire:
                    await producer.FireAsync(message);
                    break;
                case ProduceEntryPoint.FireFields:
                    await producer.FireAsync(Topic, "key", tooLarge);
                    break;
                case ProduceEntryPoint.FireWithHandler:
                    await producer.FireAsync(message, (_, exception) => failure = exception);
                    break;
            }
        }
        catch (KafkaException exception)
        {
            failure = exception;
        }

        // Fire without a handler only logs the failure: the transaction is the one place that reports it.
        if (entryPoint is not (ProduceEntryPoint.Fire or ProduceEntryPoint.FireFields))
        {
            await Assert.That((failure as KafkaException)?.ErrorCode).IsEqualTo(ErrorCode.MessageTooLarge);
        }

        AbortableTransactionException? commitException = await Assert.That(async () => await transaction.CommitAsync(cancellationToken))
            .Throws<AbortableTransactionException>();
        await Assert.That(commitException!.ErrorCode).IsEqualTo(ErrorCode.MessageTooLarge);
        await Assert.That(commitException.InnerException).IsAssignableTo<KafkaException>();
        await Assert.That(harness.Broker.CommitRequests).IsEqualTo(0);

        await transaction.AbortAsync(cancellationToken);
        await harness.CommitOneRecordAsync(partition: 0, cancellationToken);
    }

    /// <summary>
    /// The reusable serialization buffers are not kept above 1 MB, so the append must read the
    /// buffer the serializer wrote to, not the kept one.
    /// </summary>
    [Test]
    [Arguments(true, false)]
    [Arguments(false, false)]
    [Arguments(true, true)]
    [Arguments(false, true)]
    [Timeout(60_000)]
    public async Task FireAsync_KeyOrValueLargerThanTheReusableBuffer_IsSent(
        bool largeKey,
        bool preparedSerializer,
        CancellationToken cancellationToken)
    {
        using BlockingPreparedStringSerializer? prepared = preparedSerializer ? new("never held") : null;
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion: 2,
            produceError: static (_, _) => ErrorCode.None,
            valueSerializer: prepared,
            maxRequestSize: 8 * 1024 * 1024);
        // Not one repeated character, so bytes from the wrong offset do not compare equal.
        string large = string.Create(2 * 1024 * 1024, 0, static (span, _) =>
        {
            for (int i = 0; i < span.Length; i++)
            {
                span[i] = (char)('!' + (i % 89));
            }
        });
        string key = largeKey ? large : "key";
        string value = largeKey ? "value" : large;
        var sent = new List<(string Key, string Value)>();
        harness.Broker.OnBatchProduced = batch =>
        {
            var buffer = new System.Buffers.ArrayBufferWriter<byte>();
            batch.Write(buffer);
            var reader = new KafkaProtocolReader(buffer.WrittenMemory);
            using var parsed = Dekaf.Protocol.Records.RecordBatch.Read(ref reader);
            foreach (Dekaf.Protocol.Records.Record record in parsed.Records)
            {
                sent.Add((
                    System.Text.Encoding.UTF8.GetString(record.Key.Span),
                    System.Text.Encoding.UTF8.GetString(record.Value.Span)));
            }
        };

        await using ITransaction<string, string> transaction = harness.Producer.BeginTransaction();
        await harness.Producer.FireAsync(Topic, key, value);
        await transaction.CommitAsync(cancellationToken);

        await Assert.That(sent.Count).IsEqualTo(1);
        // Compared as booleans: a failure message would otherwise contain the 2 MB field.
        await Assert.That(sent[0].Key == key).IsTrue();
        await Assert.That(sent[0].Value == value).IsTrue();
    }

    /// <summary>
    /// Java leaves a serialization error and an interrupted send to the caller; so does this
    /// producer for a serialization error and a cancelled produce.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    [Timeout(60_000)]
    public async Task CommitAsync_AfterASerializationErrorOrCancellation_CommitsTheOtherRecords(
        bool cancelled,
        CancellationToken cancellationToken)
    {
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion: 2,
            produceError: static (_, _) => ErrorCode.None,
            valueSerializer: new FailingStringSerializer("bad", new SerializationException("Cannot serialize.")));

        await using ITransaction<string, string> transaction = harness.Producer.BeginTransaction();
        await transaction.ProduceAsync(Message(partition: 0), cancellationToken);
        if (cancelled)
        {
            await Assert.That(async () => await transaction.ProduceAsync(Topic, "key", "value", new CancellationToken(canceled: true)))
                .Throws<OperationCanceledException>();
        }
        else
        {
            await Assert.That(async () => await transaction.ProduceAsync(Topic, "key", "bad", cancellationToken))
                .Throws<SerializationException>();
        }

        await transaction.CommitAsync(cancellationToken);
        await Assert.That(harness.Broker.CommitRequests).IsEqualTo(1);
    }

    /// <summary>With a retry policy, only the failure that the policy gives up on loses the record.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    [Timeout(60_000)]
    public async Task CommitAsync_AfterARetriedFailureBeforeAppend_FailsOnlyWhenTheRetriesGaveUp(
        bool retrySucceeds,
        CancellationToken cancellationToken)
    {
        ISerializer<string> serializer = retrySucceeds
            ? new FailOnceStringSerializer(failingValue: "retried")
            : new FailingStringSerializer("retried", new KafkaException(ErrorCode.NotEnoughReplicas, "Transient failure for the test."));
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion: 2,
            produceError: static (_, _) => ErrorCode.None,
            valueSerializer: serializer,
            retryPolicy: new ImmediateRetryPolicy());

        await using ITransaction<string, string> transaction = harness.Producer.BeginTransaction();
        await transaction.ProduceAsync(Message(partition: 0), cancellationToken);
        if (retrySucceeds)
        {
            await transaction.ProduceAsync(Topic, "key", "retried", cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            await Assert.That(harness.Broker.CommitRequests).IsEqualTo(1);
            return;
        }

        KafkaException? failure = await Assert.That(async () => await transaction.ProduceAsync(Topic, "key", "retried", cancellationToken))
            .Throws<KafkaException>();
        await Assert.That(failure!.ErrorCode).IsEqualTo(ErrorCode.NotEnoughReplicas);
        await Assert.That(async () => await transaction.CommitAsync(cancellationToken))
            .Throws<AbortableTransactionException>();
        await Assert.That(harness.Broker.CommitRequests).IsEqualTo(0);
    }

    /// <summary>
    /// A record handed to an append worker under buffer memory backpressure fails there, after
    /// ProduceAsync returned. The worker reports it before the record completes.
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task AppendWorkerFailure_MakesTheTransactionAbortableBeforeTheRecordCompletes(
        CancellationToken cancellationToken)
    {
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion: 2,
            produceError: static (_, _) => ErrorCode.None);
        KafkaProducer<string, string> producer = harness.Producer;
        RecordAccumulator accumulator = producer.RecordAccumulator;
        await using var sourcePool = new ValueTaskSourcePool<RecordMetadata>();
        PooledValueTaskSource<RecordMetadata> source = sourcePool.Rent();
        ValueTask<RecordMetadata> result = source.Task;
        accumulator.BeforeAppendWorkerAppendForTest = static () =>
            throw new KafkaTimeoutException("Buffer memory timeout for the test.");

        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        accumulator.EnqueueAppend(
            Topic, 0, 0, PooledMemory.Null, PooledMemory.Null, null, 0, source, cancellationToken,
            transactionalGeneration: accumulator.TransactionalAppendGeneration);

        await Assert.That(async () => await result).Throws<KafkaTimeoutException>();
        await Assert.That(producer._transactionState).IsEqualTo(TransactionState.AbortableError);
    }

    /// <summary>
    /// The failure of a produce admitted in an ended transaction says nothing about the next one,
    /// and a cluster authorization failure is fatal, as it is for a failed batch.
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task ProduceFailedBeforeAppend_AppliesToItsOwnTransactionAndClusterAuthorizationIsFatal(
        CancellationToken cancellationToken)
    {
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion: 2,
            produceError: static (_, _) => ErrorCode.None);
        KafkaProducer<string, string> producer = harness.Producer;
        int endedGeneration;
        await using (ITransaction<string, string> ended = producer.BeginTransaction())
        {
            endedGeneration = producer.TransactionHandleGeneration;
            await ended.ProduceAsync(Message(partition: 0), cancellationToken);
            await ended.CommitAsync(cancellationToken);
        }

        ITransaction<string, string> transaction = producer.BeginTransaction();
        var endedFailure = new ProduceException("Topic not found");
        producer.OnProduceFailedBeforeAppend(endedFailure, endedGeneration);
        await Assert.That(producer._transactionState).IsEqualTo(TransactionState.InTransaction);
        await Assert.That(endedFailure.IsFatal).IsFalse();

        // The caller rethrows the original exception, so it must tell them to recreate the producer.
        KafkaException clusterAuthorization = KafkaException.FromErrorCode(ErrorCode.ClusterAuthorizationFailed, "denied");
        producer.OnProduceFailedBeforeAppend(clusterAuthorization, producer.TransactionHandleGeneration);
        await Assert.That(clusterAuthorization.IsFatal).IsTrue();
        await Assert.That(async () => await transaction.CommitAsync(cancellationToken))
            .Throws<FatalTransactionException>();
    }

    /// <summary>
    /// The client state listener hears once, with the exception the caller sees, that the
    /// transactional producer became fatal; a later fatal failure is not reported again.
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task ProduceFailedBeforeAppend_ClusterAuthorization_ReportsTheFatalErrorToTheClientStateListener(
        CancellationToken cancellationToken)
    {
        var listener = new RecordingClientStateListener();
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion: 2,
            produceError: static (_, _) => ErrorCode.None,
            clientStateListener: listener);
        KafkaProducer<string, string> producer = harness.Producer;
        ITransaction<string, string> transaction = producer.BeginTransaction();

        var clusterAuthorization = KafkaException.FromErrorCode(ErrorCode.ClusterAuthorizationFailed, "denied");
        producer.OnProduceFailedBeforeAppend(clusterAuthorization, producer.TransactionHandleGeneration);
        await Assert.That(async () => await transaction.CommitAsync(cancellationToken))
            .Throws<FatalTransactionException>();

        await Assert.That(await listener.TakeAsync(1, cancellationToken)).IsEquivalentTo(["fatal"]);
        KafkaException reported = listener.FatalErrors.Single();
        await Assert.That(reported).IsSameReferenceAs(clusterAuthorization);
        await Assert.That(reported.IsFatal).IsTrue();
    }

    /// <summary>
    /// Two produces of one transaction fail before append. A fatal failure wins whichever is
    /// reported first, so the caller cannot abort and reuse a producer that must be closed.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    [Timeout(60_000)]
    public async Task ProduceFailedBeforeAppend_FatalAndAbortableInOneTransaction_FatalWins(
        bool fatalFirst,
        CancellationToken cancellationToken)
    {
        await using TransactionalProduceHarness harness = await TransactionalProduceHarness.CreateAsync(
            transactionVersion: 2,
            produceError: static (_, _) => ErrorCode.None);
        KafkaProducer<string, string> producer = harness.Producer;
        ITransaction<string, string> transaction = producer.BeginTransaction();
        int generation = producer.TransactionHandleGeneration;
        KafkaException fatal = KafkaException.FromErrorCode(ErrorCode.ClusterAuthorizationFailed, "denied");
        var abortable = new ProduceException("Topic not found");

        producer.OnProduceFailedBeforeAppend(fatalFirst ? fatal : abortable, generation);
        producer.OnProduceFailedBeforeAppend(fatalFirst ? abortable : fatal, generation);

        await Assert.That(producer._transactionState).IsEqualTo(TransactionState.FatalError);
        await Assert.That(fatal.IsFatal).IsTrue();
        await Assert.That(abortable.IsFatal).IsFalse();
        FatalTransactionException? exception = await Assert.That(async () => await transaction.AbortAsync(cancellationToken))
            .Throws<FatalTransactionException>();
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.ClusterAuthorizationFailed);
    }

    private sealed class FailingStringSerializer(string failingValue, Exception failure) : ISerializer<string>
    {
        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : System.Buffers.IBufferWriter<byte>
            , allows ref struct
        {
            if (value == failingValue)
            {
                throw failure;
            }

            Serializers.String.Serialize(value, ref destination, context);
        }
    }

    private sealed class ImmediateRetryPolicy : Dekaf.Retry.IRetryPolicy
    {
        public TimeSpan? GetNextDelay(int attemptNumber, Exception exception)
        {
            return attemptNumber <= 3 ? TimeSpan.Zero : null;
        }
    }

    /// <summary>Throws a retriable error the first time it serializes one value.</summary>
    private sealed class FailOnceStringSerializer(string failingValue) : ISerializer<string>
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : System.Buffers.IBufferWriter<byte>
            , allows ref struct
        {
            if (value == failingValue && Interlocked.Increment(ref _calls) == 1)
            {
                throw new KafkaException(ErrorCode.NotEnoughReplicas, "Transient failure for the test.");
            }

            Serializers.String.Serialize(value, ref destination, context);
        }
    }

    /// <summary>A synchronous UTF-8 string serializer that blocks on one value until released.</summary>
    private class BlockingStringSerializer(string heldValue) : ISerializer<string>, IDisposable
    {
        private readonly ManualResetEventSlim _release = new();
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        protected virtual bool BlocksInSerialize => true;

        public void Release()
        {
            _release.Set();
        }

        public void Dispose()
        {
            _release.Set();
            _release.Dispose();
        }

        protected void BlockIfHeld(string value)
        {
            if (value != heldValue)
            {
                return;
            }

            _entered.TrySetResult();
            _release.Wait(TimeSpan.FromSeconds(30));
        }

        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : System.Buffers.IBufferWriter<byte>
            , allows ref struct
        {
            if (BlocksInSerialize)
            {
                BlockIfHeld(value);
            }

            Serializers.String.Serialize(value, ref destination, context);
        }
    }

    /// <summary>
    /// A serializer preparer whose PrepareAsync blocks synchronously on one value until released
    /// (then returns a completed task), before the synchronous serialize runs.
    /// </summary>
    private sealed class BlockingPreparedStringSerializer(string heldValue)
        : BlockingStringSerializer(heldValue), IAsyncSerializerPreparer<string>
    {
        protected override bool BlocksInSerialize => false;

        public ValueTask PrepareAsync(
            string value,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            BlockIfHeld(value);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>A UTF-8 string serializer that holds one value until released.</summary>
    private sealed class HeldAsyncStringSerializer(string heldValue) : IAsyncSerializer<string>
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public void Release()
        {
            _release.TrySetResult();
        }

        public async ValueTask SerializeAsync(
            string value,
            System.Buffers.IBufferWriter<byte> destination,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            if (value == heldValue)
            {
                _entered.TrySetResult();
                await _release.Task.WaitAsync(cancellationToken);
            }

            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(value);
            bytes.CopyTo(destination.GetSpan(bytes.Length));
            destination.Advance(bytes.Length);
        }
    }

    private static ProducerMessage<string, string> Message(int partition)
    {
        return new()
        {
            Topic = Topic,
            Key = "key",
            Value = "value",
            Partition = partition
        };
    }

    private sealed class TransactionalProduceHarness : IAsyncDisposable
    {
        private readonly ConnectionPool _pool;
        private readonly MetadataManager _metadata;

        private TransactionalProduceHarness(
            ConnectionPool pool,
            MetadataManager metadata,
            ScriptedTransactionalBroker broker,
            KafkaProducer<string, string> producer)
        {
            _pool = pool;
            _metadata = metadata;
            Broker = broker;
            Producer = producer;
        }

        public ScriptedTransactionalBroker Broker
        {
            get;
        }

        public KafkaProducer<string, string> Producer
        {
            get;
        }

        public static async Task<TransactionalProduceHarness> CreateAsync(
            short transactionVersion,
            Func<int, int, ErrorCode> produceError,
            int deliveryTimeoutMs = 30_000,
            int lingerMs = 0,
            IAsyncSerializer<string>? asyncValueSerializer = null,
            ISerializer<string>? valueSerializer = null,
            Dekaf.Retry.IRetryPolicy? retryPolicy = null,
            IReadOnlyList<object>? interceptors = null,
            bool enableTwoPhaseCommit = false,
            int maxRequestSize = 1_048_576,
            IClientStateListener? clientStateListener = null)
        {
            var broker = new ScriptedTransactionalBroker(produceError, bumpsEpochAtEndTxn: transactionVersion >= 2);
            var pool = new ConnectionPool(
                "txn-produce-fault-test",
                new ConnectionOptions { ReconnectBackoff = TimeSpan.Zero },
                1,
                (_, _, _, _, _) => new ValueTask<IKafkaConnection>(broker));
            pool.RegisterBroker(1, "localhost", 9092);

            var metadata = new MetadataManager(pool, ["localhost:9092"]);
            metadata.Metadata.Update(new MetadataResponse
            {
                Brokers = [new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }],
                Topics =
                [
                    new TopicMetadata
                    {
                        ErrorCode = ErrorCode.None,
                        Name = Topic,
                        TopicId = Guid.NewGuid(),
                        Partitions =
                        [
                            Partition(0),
                            Partition(1)
                        ]
                    }
                ]
            });
            typeof(MetadataManager)
                .GetField("_initialized", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(metadata, true);
            metadata.SetApiVersion(ApiKey.Produce, ProduceRequest.LowestSupportedVersion,
                ProduceRequest.ImplicitTransactionPartitionEnrollmentVersion);
            metadata.SetApiVersion(ApiKey.FindCoordinator, FindCoordinatorRequest.LowestSupportedVersion,
                FindCoordinatorRequest.HighestSupportedVersion);
            metadata.SetApiVersion(ApiKey.InitProducerId, InitProducerIdRequest.LowestSupportedVersion,
                InitProducerIdRequest.HighestSupportedVersion);
            metadata.SetApiVersion(ApiKey.AddPartitionsToTxn, AddPartitionsToTxnRequest.LowestSupportedVersion,
                AddPartitionsToTxnRequest.HighestSupportedVersion);
            metadata.SetApiVersion(ApiKey.EndTxn, EndTxnRequest.LowestSupportedVersion,
                EndTxnRequest.HighestSupportedVersion);
            metadata.SetApiVersion(ApiKey.Metadata, MetadataRequest.LowestSupportedVersion,
                MetadataRequest.HighestSupportedVersion);
            metadata.ObserveClusterCapabilities(
                "cluster-a",
                KafkaConnectionCapabilities.Create(new ApiVersionsResponse
                {
                    ErrorCode = ErrorCode.None,
                    ApiKeys = [],
                    FinalizedFeaturesEpoch = 1,
                    FinalizedFeatures = [new FinalizedFeature("transaction.version", transactionVersion, transactionVersion)]
                }));

            var producer = new KafkaProducer<string, string>(
                new ProducerOptions
                {
                    BootstrapServers = ["localhost:9092"],
                    TransactionalId = "txn-produce-fault",
                    EnableTwoPhaseCommit = enableTwoPhaseCommit,
                    LingerMs = lingerMs,
                    DeliveryTimeoutMs = deliveryTimeoutMs,
                    RequestTimeoutMs = Math.Min(deliveryTimeoutMs, 30_000),
                    RetryBackoffMs = 10,
                    RetryBackoffMaxMs = 10,
                    MaxBlockMs = 10_000,
                    MaxRequestSize = maxRequestSize,
                    CloseTimeoutMs = 1_000,
                    RetryPolicy = retryPolicy,
                    Interceptors = interceptors,
                    ClientStateListener = clientStateListener
                },
                Serializers.String,
                valueSerializer ?? Serializers.String,
                pool,
                metadata,
                DekafMemoryBudget.Global,
                asyncValueSerializer: asyncValueSerializer);

            var harness = new TransactionalProduceHarness(pool, metadata, broker, producer);
            await producer.InitializeAsync();
            await producer.InitTransactionsAsync();
            return harness;
        }

        /// <summary>
        /// Commits a fresh transaction of one record: the producer is usable and its identity current.
        /// </summary>
        public async Task CommitOneRecordAsync(int partition, CancellationToken cancellationToken)
        {
            Func<int, int, ErrorCode> succeed = Broker.ProduceError;
            Broker.ProduceError = static (_, _) => ErrorCode.None;
            try
            {
                int commitsBefore = Broker.CommitRequests;
                await using ITransaction<string, string> transaction = Producer.BeginTransaction();
                await transaction.ProduceAsync(Message(partition), cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                await Assert.That(Broker.CommitRequests).IsEqualTo(commitsBefore + 1);
            }
            finally
            {
                Broker.ProduceError = succeed;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Producer.DisposeAsync();
            await _metadata.DisposeAsync();
            await _pool.DisposeAsync();
        }

        private static PartitionMetadata Partition(int index)
        {
            return new()
            {
                ErrorCode = ErrorCode.None,
                PartitionIndex = index,
                LeaderId = 1,
                LeaderEpoch = 0,
                ReplicaNodes = [1],
                IsrNodes = [1]
            };
        }
    }

    internal readonly record struct ProducedBatch(
        int Partition,
        long ProducerId,
        short ProducerEpoch,
        int BaseSequence,
        int RecordCount);

    /// <summary>
    /// One broker that is also the transaction coordinator. It fences the producer epoch the way
    /// Kafka does: EndTxn under transaction version 2 and InitProducerId both bump it.
    /// </summary>
    private sealed class ScriptedTransactionalBroker(Func<int, int, ErrorCode> produceError, bool bumpsEpochAtEndTxn) :
        IKafkaConnection,
        IRetirableKafkaConnection,
        IKafkaPipelinedWriteCompletionConnection,
        IKafkaRequestWriteObserverConnection
    {
        private const long ProducerIdValue = 4242;

        private readonly object _sync = new();
        private readonly List<ProducedBatch> _produced = [];
        private readonly Dictionary<int, int> _attemptsByPartition = [];
        private readonly TaskCompletionSource _abortReceived =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<(int Count, TaskCompletionSource Signal)> _produceWaiters = [];
        private int _produceRequests;
        private short _epoch = -1;
        private int _commitRequests;
        private int _abortRequests;
        private int _coordinatorRequests;

        public Func<int, int, ErrorCode> ProduceError
        {
            get; set;
        } = produceError;

        /// <summary>Delays the answer to the n-th produce request (1-based) until the task completes.</summary>
        public Func<int, Task?>? HoldProduceResponse
        {
            get; set;
        }

        /// <summary>Sees each batch while its records are readable: the sender reuses them after the write.</summary>
        public Action<Dekaf.Protocol.Records.RecordBatch>? OnBatchProduced
        {
            get; set;
        }

        public int BrokerId => 1;
        public string Host => "localhost";
        public int Port => 9092;
        public bool IsConnected => true;

        public int CommitRequests => Volatile.Read(ref _commitRequests);
        public int AbortRequests => Volatile.Read(ref _abortRequests);
        public int CoordinatorRequests => Volatile.Read(ref _coordinatorRequests);

        public short CurrentEpoch
        {
            get
            {
                lock (_sync)
                {
                    return _epoch;
                }
            }
        }

        public IReadOnlyList<ProducedBatch> ProducedBatches
        {
            get
            {
                lock (_sync)
                {
                    return [.. _produced];
                }
            }
        }

        public int ProduceAttempts(int partition)
        {
            lock (_sync)
            {
                return _attemptsByPartition.GetValueOrDefault(partition);
            }
        }

        public Task WaitForAbortAsync(CancellationToken cancellationToken)
        {
            return _abortReceived.Task.WaitAsync(cancellationToken);
        }

        public Task WaitForProduceAttemptsAsync(int count, CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                if (_produceRequests >= count)
                {
                    return Task.CompletedTask;
                }

                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _produceWaiters.Add((count, signal));
                return signal.Task.WaitAsync(cancellationToken);
            }
        }

        public ValueTask<TResponse> SendAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            if (request is not MetadataRequest)
            {
                Interlocked.Increment(ref _coordinatorRequests);
            }

            IKafkaResponse response = request switch
            {
                FindCoordinatorRequest find => new FindCoordinatorResponse
                {
                    Coordinators =
                    [
                        new Coordinator
                        {
                            Key = find.Key,
                            NodeId = 1,
                            Host = "localhost",
                            Port = 9092,
                            ErrorCode = ErrorCode.None
                        }
                    ]
                },
                InitProducerIdRequest => InitProducerId(),
                AddPartitionsToTxnRequest add => new AddPartitionsToTxnResponse
                {
                    Results = add.Topics.Select(topic => new AddPartitionsToTxnTopicResult
                    {
                        Name = topic.Name,
                        Partitions = topic.Partitions.Select(partition => new AddPartitionsToTxnPartitionResult
                        {
                            PartitionIndex = partition,
                            ErrorCode = ErrorCode.None
                        }).ToArray()
                    }).ToArray()
                },
                EndTxnRequest endTxn => EndTxn(endTxn),
                MetadataRequest => new MetadataResponse
                {
                    Brokers = [new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }],
                    Topics = []
                },
                _ => throw new NotSupportedException(typeof(TRequest).Name)
            };

            return ValueTask.FromResult((TResponse)response);
        }

        public ValueTask<TResponse> SendWithWriteObservationAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            Action requestWriteStarted,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            requestWriteStarted();
            return SendAsync<TRequest, TResponse>(request, apiVersion, cancellationToken);
        }

        public async ValueTask<PipelinedResponse<TResponse>> SendPipelinedAfterWriteAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            if (request is not ProduceRequest produce)
            {
                TResponse response = await SendAsync<TRequest, TResponse>(request, apiVersion, cancellationToken)
                    .ConfigureAwait(false);
                return new PipelinedResponse<TResponse>(Task.FromResult(response));
            }

            return new PipelinedResponse<TResponse>(AnswerProduceAsync<TResponse>(produce));
        }

        public ValueTask<PipelinedResponse<TResponse>> SendPipelinedWithWriteObservationAfterWriteAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            Action requestWriteStarted,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            requestWriteStarted();
            return SendPipelinedAfterWriteAsync<TRequest, TResponse>(request, apiVersion, cancellationToken);
        }

        public ValueTask<PipelinedResponse<TResponse>> SendPipelinedWithCallerTimeoutAfterWriteAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            return SendPipelinedAfterWriteAsync<TRequest, TResponse>(request, apiVersion, cancellationToken);
        }

        private async Task<TResponse> AnswerProduceAsync<TResponse>(ProduceRequest produce)
            where TResponse : IKafkaResponse
        {
            // Everything the answer needs is read before the first await: the sender reuses the
            // request's structures once the write completes.
            var partitions = new List<(int Partition, ErrorCode Error)>();
            int requestNumber;
            List<TaskCompletionSource>? ready = null;
            lock (_sync)
            {
                requestNumber = ++_produceRequests;
                for (int t = 0; t < produce.TopicEntryCount; t++)
                {
                    ProduceRequestTopicData topic = produce.GetTopicEntry(t);
                    for (int p = 0; p < topic.PartitionEntryCount; p++)
                    {
                        ProduceRequestPartitionData entry = topic.GetPartitionEntry(p);
                        _attemptsByPartition[entry.Index] = _attemptsByPartition.GetValueOrDefault(entry.Index) + 1;
                        foreach (Dekaf.Protocol.Records.RecordBatch batch in entry.Records)
                        {
                            _produced.Add(new ProducedBatch(
                                entry.Index,
                                batch.ProducerId,
                                batch.ProducerEpoch,
                                batch.BaseSequence,
                                batch.Records.Count));
                            OnBatchProduced?.Invoke(batch);
                        }

                        partitions.Add((entry.Index, ProduceError(entry.Index, requestNumber)));
                    }
                }

                for (int i = _produceWaiters.Count - 1; i >= 0; i--)
                {
                    if (_produceRequests < _produceWaiters[i].Count)
                    {
                        continue;
                    }

                    (ready ??= []).Add(_produceWaiters[i].Signal);
                    _produceWaiters.RemoveAt(i);
                }
            }

            if (ready is not null)
            {
                foreach (TaskCompletionSource signal in ready)
                {
                    signal.TrySetResult();
                }
            }

            if (HoldProduceResponse?.Invoke(requestNumber) is { } hold)
            {
                await hold.ConfigureAwait(false);
            }

            var response = new ProduceResponse
            {
                TopicCount = 1,
                Responses =
                [
                    new ProduceResponseTopicData
                    {
                        Name = Topic,
                        PartitionCount = partitions.Count,
                        PartitionResponses = partitions.Select(partition => new ProduceResponsePartitionData
                        {
                            Index = partition.Partition,
                            ErrorCode = partition.Error,
                            BaseOffset = partition.Error == ErrorCode.None ? 0 : -1
                        }).ToArray()
                    }
                ]
            };
            return (TResponse)(IKafkaResponse)response;
        }

        private InitProducerIdResponse InitProducerId()
        {
            lock (_sync)
            {
                _epoch++;
                return new InitProducerIdResponse
                {
                    ErrorCode = ErrorCode.None,
                    ProducerId = ProducerIdValue,
                    ProducerEpoch = _epoch
                };
            }
        }

        private EndTxnResponse EndTxn(EndTxnRequest request)
        {
            if (request.Committed)
            {
                Interlocked.Increment(ref _commitRequests);
            }
            else
            {
                Interlocked.Increment(ref _abortRequests);
                _abortReceived.TrySetResult();
            }

            lock (_sync)
            {
                // Transaction version 2 bumps the epoch at every transaction end and returns it.
                if (bumpsEpochAtEndTxn)
                {
                    _epoch++;
                }

                return new EndTxnResponse
                {
                    ErrorCode = ErrorCode.None,
                    ProducerId = ProducerIdValue,
                    ProducerEpoch = _epoch
                };
            }
        }

        public ValueTask SendFireAndForgetAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        public Task<TResponse> SendPipelinedAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        public ValueTask SendFireAndForgetWithCallerTimeoutAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        public Task<TResponse> SendPipelinedWithCallerTimeoutAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        public ValueTask ConnectAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }

        int IRetirableKafkaConnection.LeaseCount => 0;
        int IRetirableKafkaConnection.ActiveOperationCount => 0;
        bool IRetirableKafkaConnection.TryAcquireLease()
        {
            return true;
        }
        void IRetirableKafkaConnection.ReleaseLease()
        {
        }
        void IRetirableKafkaConnection.BeginRetirement()
        {
        }
        void IRetirableKafkaConnection.CompleteRetirement()
        {
        }
    }
}
