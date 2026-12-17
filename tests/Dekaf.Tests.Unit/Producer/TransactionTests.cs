using System.Globalization;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Internal;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using NSubstitute;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// Tests for transaction state validation in KafkaProducer.
/// These tests verify the state machine behavior without requiring a Kafka broker.
/// </summary>
public sealed class TransactionTests
{
    [Test]
    public async Task BeginTransaction_WithoutTransactionalId_Throws()
    {
        // Producer without TransactionalId cannot begin transactions
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .Build();

        Func<ITransaction<string, string>> act = () => producer.BeginTransaction();
        await Assert.That(act).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task BeginTransaction_BeforeInit_Throws()
    {
        // Producer with TransactionalId but without InitTransactionsAsync
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithTransactionalId("test-txn-id")
            .Build();

        Func<ITransaction<string, string>> act = () => producer.BeginTransaction();
        await Assert.That(act).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task BeginTransaction_InAbortableErrorState_Throws()
    {
        // A transaction that hit an abortable error must be aborted before a new one can start.
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithTransactionalId("test-txn-id")
            .Build();

        ((KafkaProducer<string, string>)producer)._transactionState = TransactionState.AbortableError;

        Func<ITransaction<string, string>> act = () => producer.BeginTransaction();
        await Assert.That(act).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task BeginTransaction_InFatalErrorState_Throws()
    {
        // A producer in a fatal error state cannot start any further transactions.
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithTransactionalId("test-txn-id")
            .Build();

        var kafkaProducer = (KafkaProducer<string, string>)producer;
        kafkaProducer._transactionState = TransactionState.FatalError;
        kafkaProducer._lastTransactionError = ErrorCode.ProducerFenced;

        Func<ITransaction<string, string>> act = () => producer.BeginTransaction();
        FatalTransactionException? exception = await Assert.That(act).Throws<FatalTransactionException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.ProducerFenced);
        await Assert.That(exception.TransactionalId).IsEqualTo("test-txn-id");
    }

    [Test]
    public async Task FatalErrorState_AllTransactionOperationsFailFast()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithTransactionalId("test-txn-id")
            .Build();

        var kafkaProducer = (KafkaProducer<string, string>)producer;
        SetInstanceField(kafkaProducer, "_initialized", true);
        kafkaProducer._transactionState = TransactionState.FatalError;
        kafkaProducer._lastTransactionError = ErrorCode.ProducerFenced;

        await using var transaction = new Transaction<string, string>(kafkaProducer);
        var message = new ProducerMessage<string, string>
        {
            Topic = "test-topic",
            Key = "key",
            Value = "value"
        };

        await Assert.That(() => transaction.ProduceAsync(message).AsTask())
            .Throws<FatalTransactionException>();
        await Assert.That(() => transaction.ProduceAsync("test-topic", "key", "value").AsTask())
            .Throws<FatalTransactionException>();
        await Assert.That(() => transaction.SendOffsetsToTransactionAsync(
                [new TopicPartitionOffset("test-topic", 0, 1)], "test-group").AsTask())
            .Throws<FatalTransactionException>();
        await Assert.That(() => transaction.PrepareAsync().AsTask())
            .Throws<FatalTransactionException>();
        await Assert.That(() => transaction.CommitAsync().AsTask())
            .Throws<FatalTransactionException>();
        await Assert.That(() => transaction.AbortAsync().AsTask())
            .Throws<FatalTransactionException>();
        await Assert.That(() => producer.InitTransactionsAsync().AsTask())
            .Throws<FatalTransactionException>();
        await Assert.That(() => producer.BeginTransaction())
            .Throws<FatalTransactionException>();
    }

    [Test]
    public async Task DisposeAsync_WhenAbortIsFenced_PreservesFatalError()
    {
        var preparedState = new PreparedTransactionState(42, 5);
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            preparedState,
            currentProducerId: preparedState.ProducerId,
            currentProducerEpoch: preparedState.ProducerEpoch,
            endTxnError: ErrorCode.ProducerFenced);

        harness.Producer._transactionState = TransactionState.InTransaction;
        var transaction = new Transaction<string, string>(harness.Producer);

        await transaction.DisposeAsync();

        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.FatalError);
        await Assert.That(harness.Producer._lastTransactionError).IsEqualTo(ErrorCode.ProducerFenced);

        FatalTransactionException? exception = await Assert.That(() => harness.Producer.BeginTransaction())
            .Throws<FatalTransactionException>();
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.ProducerFenced);
    }

    [Test]
    public async Task DisposeAsync_WhenAbortIsRejected_ReturnsProducerToReady()
    {
        var preparedState = new PreparedTransactionState(42, 5);
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            preparedState,
            currentProducerId: preparedState.ProducerId,
            currentProducerEpoch: preparedState.ProducerEpoch,
            endTxnError: ErrorCode.InvalidTxnState);

        harness.Producer._transactionState = TransactionState.InTransaction;
        var transaction = new Transaction<string, string>(harness.Producer);

        await transaction.DisposeAsync();

        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.Ready);
        await Assert.That(harness.Producer._lastTransactionError).IsEqualTo(ErrorCode.InvalidTxnState);
    }

    [Test]
    public async Task DisposeAsync_WhenAbortTimesOutBeforeWrite_PreservesAbortableError(
        CancellationToken cancellationToken)
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 42,
            currentProducerEpoch: 5,
            endTxnWaitsBeforeWriteForCancellation: true,
            maxBlockMs: 1000);
        harness.Producer._transactionState = TransactionState.InTransaction;
        var transaction = new Transaction<string, string>(harness.Producer);

        await transaction.DisposeAsync().AsTask().WaitAsync(cancellationToken);

        await Assert.That(harness.EndTxnRequests).IsEqualTo(1);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.AbortableError);
        await Assert.That(() => harness.Producer.BeginTransaction()).Throws<InvalidOperationException>();
    }

    private static KafkaProducer<string, string> BuildTransactionalProducer(
        TransactionState state,
        long producerId = 42,
        short producerEpoch = 5)
    {
        var producer = (KafkaProducer<string, string>)Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithTransactionalId("test-txn-id")
            .Build();
        SetInstanceField(producer, "_initialized", true);
        SetInstanceField(producer, "_producerId", producerId);
        SetInstanceField(producer, "_producerEpoch", producerEpoch);
        producer._transactionState = state;
        return producer;
    }

    [Test]
    [Arguments(ErrorCode.ProducerFenced, (int)TransactionState.InTransaction)]
    [Arguments(ErrorCode.ProducerFenced, (int)TransactionState.Ready)]
    [Arguments(ErrorCode.ProducerFenced, (int)TransactionState.AbortableError)]
    [Arguments(ErrorCode.TransactionalIdAuthorizationFailed, (int)TransactionState.InTransaction)]
    [Arguments(ErrorCode.ClusterAuthorizationFailed, (int)TransactionState.CommittingTransaction)]
    public async Task TransactionalBatchFailure_FatalErrorForCurrentProducer_MovesToFatalError(
        ErrorCode errorCode,
        int initialStateValue)
    {
        var initialState = (TransactionState)initialStateValue;
        await using KafkaProducer<string, string> producer = BuildTransactionalProducer(initialState);
        var transaction = new Transaction<string, string>(producer);
        var failure = KafkaException.FromErrorCode(errorCode, "Produce failed");

        producer.OnTransactionalBatchFailed(42, 5, errorCode, failure);

        await Assert.That(producer._transactionState).IsEqualTo(TransactionState.FatalError);
        await Assert.That(producer._lastTransactionError).IsEqualTo(errorCode);

        // The batch's records fail with this exception, so it must tell the caller to recreate
        // the producer, and so must a later batch's failure.
        await Assert.That(failure.IsFatal).IsTrue();
        var laterFailure = new ProduceException(ErrorCode.MessageTooLarge, "Produce failed");
        producer.OnTransactionalBatchFailed(42, 5, ErrorCode.MessageTooLarge, laterFailure);
        await Assert.That(laterFailure.IsFatal).IsTrue();
        FatalTransactionException? produceException = await Assert.That(
                () => transaction.ProduceAsync("test-topic", "key", "value").AsTask())
            .Throws<FatalTransactionException>();
        await Assert.That(produceException!.ErrorCode).IsEqualTo(errorCode);
        await Assert.That(() => transaction.CommitAsync().AsTask())
            .Throws<FatalTransactionException>();
    }

    [Test]
    [Arguments(ErrorCode.InvalidProducerEpoch, (int)TransactionState.InTransaction)]
    [Arguments(ErrorCode.OutOfOrderSequenceNumber, (int)TransactionState.InTransaction)]
    [Arguments(ErrorCode.UnknownProducerId, (int)TransactionState.InTransaction)]
    [Arguments(ErrorCode.MessageTooLarge, (int)TransactionState.InTransaction)]
    [Arguments(ErrorCode.RequestTimedOut, (int)TransactionState.InTransaction)]
    [Arguments(ErrorCode.OutOfOrderSequenceNumber, (int)TransactionState.CommittingTransaction)]
    public async Task TransactionalBatchFailure_OtherErrorInOpenTransaction_MovesToAbortableError(
        ErrorCode errorCode,
        int initialStateValue)
    {
        var initialState = (TransactionState)initialStateValue;
        await using KafkaProducer<string, string> producer = BuildTransactionalProducer(initialState);
        var failure = new ProduceException(errorCode, "Produce failed");

        producer.OnTransactionalBatchFailed(42, 5, errorCode, failure);

        await Assert.That(producer._transactionState).IsEqualTo(TransactionState.AbortableError);
        await Assert.That(producer._lastTransactionError).IsEqualTo(errorCode);
        await Assert.That(failure.IsFatal).IsFalse();

        // Produce and a later CommitAsync must refuse until the caller aborts.
        var transaction = new Transaction<string, string>(producer);
        AbortableTransactionException? produceException = await Assert.That(
                () => transaction.ProduceAsync("test-topic", "key", "value").AsTask())
            .Throws<AbortableTransactionException>();
        await Assert.That(produceException!.ErrorCode).IsEqualTo(errorCode);
        AbortableTransactionException? commitException = await Assert.That(() => transaction.CommitAsync().AsTask())
            .Throws<AbortableTransactionException>();
        await Assert.That(commitException!.ErrorCode).IsEqualTo(errorCode);
    }

    /// <summary>
    /// A send loop can fence the producer while the caller's thread makes the transaction
    /// abortable (a partition-enrollment error found by the pre-commit flush check, a flush
    /// timeout, an abortable control-plane response). The abortable transition must not
    /// downgrade FatalError: the caller could then abort and reuse a fenced producer.
    /// </summary>
    /// <summary>
    /// Once an abort starts, a produce would add records to a transaction that is being thrown
    /// away (Java refuses send in ABORTING_TRANSACTION too).
    /// </summary>
    [Test]
    public async Task ProduceAsync_WhileAborting_ThrowsInvalidTxnState()
    {
        await using KafkaProducer<string, string> producer = BuildTransactionalProducer(TransactionState.AbortingTransaction);
        var transaction = new Transaction<string, string>(producer);

        TransactionException? exception = await Assert.That(
                () => transaction.ProduceAsync("test-topic", "key", "value").AsTask())
            .Throws<TransactionException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.InvalidTxnState);
    }

    /// <summary>
    /// A transactional producer produces only inside an open transaction (#3748). Outside one,
    /// the broker would open a transaction the producer does not track: the record would join the
    /// next transaction, or be aborted at transaction.timeout.ms after its produce succeeded.
    /// Before InitTransactionsAsync it would go out as a plain non-idempotent write.
    /// </summary>
    [Test]
    [Arguments((int)TransactionState.Uninitialized)]
    [Arguments((int)TransactionState.Ready)]
    [Arguments((int)TransactionState.CommittingTransaction)]
    public async Task ProduceAsync_OutsideOpenTransaction_ThrowsInvalidTxnState(int state)
    {
        await using KafkaProducer<string, string> producer = BuildTransactionalProducer((TransactionState)state);

        TransactionException? componentwise = await Assert.That(
                () => producer.ProduceAsync("test-topic", "key", "value").AsTask())
            .Throws<TransactionException>();
        TransactionException? message = await Assert.That(
                () => producer.ProduceAsync(
                    new ProducerMessage<string, string> { Topic = "test-topic", Key = "key", Value = "value" }).AsTask())
            .Throws<TransactionException>();
        TransactionException? all = await Assert.That(
                async () => await producer.ProduceAllAsync("test-topic", [("key", "value")]))
            .Throws<TransactionException>();

        await Assert.That(componentwise!.ErrorCode).IsEqualTo(ErrorCode.InvalidTxnState);
        await Assert.That(message!.ErrorCode).IsEqualTo(ErrorCode.InvalidTxnState);
        await Assert.That(all!.ErrorCode).IsEqualTo(ErrorCode.InvalidTxnState);
        await Assert.That(componentwise.TransactionalId).IsEqualTo("test-txn-id");
    }

    [Test]
    public async Task ProduceAsync_BeforeInitTransactions_PointsAtInitTransactions()
    {
        await using KafkaProducer<string, string> producer = BuildTransactionalProducer(TransactionState.Uninitialized);

        TransactionException? exception = await Assert.That(
                () => producer.ProduceAsync("test-topic", "key", "value").AsTask())
            .Throws<TransactionException>();

        await Assert.That(exception!.Message).Contains("InitTransactionsAsync()");
    }

    [Test]
    public async Task ProduceAsync_AfterCommit_PointsAtBeginTransaction()
    {
        await using KafkaProducer<string, string> producer = BuildTransactionalProducer(TransactionState.Ready);

        TransactionException? exception = await Assert.That(
                () => producer.ProduceAsync("test-topic", "key", "value").AsTask())
            .Throws<TransactionException>();

        await Assert.That(exception!.Message).Contains("BeginTransaction()");
    }

    [Test]
    [Arguments((int)TransactionState.Uninitialized)]
    [Arguments((int)TransactionState.Ready)]
    [Arguments((int)TransactionState.CommittingTransaction)]
    [Arguments((int)TransactionState.PreparedTransaction)]
    [Arguments((int)TransactionState.AbortingTransaction)]
    public async Task FireAsync_OutsideOpenTransaction_ThrowsInvalidTxnState(int state)
    {
        await using KafkaProducer<string, string> producer = BuildTransactionalProducer((TransactionState)state);

        TransactionException? componentwise = await Assert.That(
                () => producer.FireAsync("test-topic", "key", "value").AsTask())
            .Throws<TransactionException>();
        TransactionException? message = await Assert.That(
                () => producer.FireAsync(
                    new ProducerMessage<string, string> { Topic = "test-topic", Key = "key", Value = "value" }).AsTask())
            .Throws<TransactionException>();

        TransactionException? fields = await Assert.That(
                () => producer.FireAsync("test-topic", "key", "value", null, 0, DateTimeOffset.UnixEpoch, null).AsTask())
            .Throws<TransactionException>();

        await Assert.That(componentwise!.ErrorCode).IsEqualTo(ErrorCode.InvalidTxnState);
        await Assert.That(message!.ErrorCode).IsEqualTo(ErrorCode.InvalidTxnState);
        await Assert.That(fields!.ErrorCode).IsEqualTo(ErrorCode.InvalidTxnState);
    }

    [Test]
    public async Task FireAsync_InAbortableErrorState_ThrowsAbortable()
    {
        await using KafkaProducer<string, string> producer = BuildTransactionalProducer(TransactionState.AbortableError);

        await Assert.That(() => producer.FireAsync("test-topic", "key", "value").AsTask())
            .Throws<AbortableTransactionException>();
    }

    /// <summary>
    /// FireAsync with a delivery handler reports a refused produce through the handler, like its
    /// other synchronous failures.
    /// </summary>
    [Test]
    public async Task FireAsync_WithDeliveryHandler_OutsideOpenTransaction_ReportsThroughHandler()
    {
        await using KafkaProducer<string, string> producer = BuildTransactionalProducer(TransactionState.Ready);
        Exception? reported = null;
        int calls = 0;

        await producer.FireAsync(
            new ProducerMessage<string, string> { Topic = "test-topic", Key = "key", Value = "value" },
            (_, error) =>
            {
                calls++;
                reported = error;
            });

        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(reported).IsTypeOf<TransactionException>();
        await Assert.That(((TransactionException)reported!).ErrorCode).IsEqualTo(ErrorCode.InvalidTxnState);
    }

    [Test]
    public async Task FireAsync_WithFieldsAndDeliveryHandler_OutsideOpenTransaction_ReportsThroughHandler()
    {
        await using KafkaProducer<string, string> producer = BuildTransactionalProducer(TransactionState.Ready);
        Exception? reported = null;
        int calls = 0;

        await producer.FireAsync(
            "test-topic",
            "key",
            "value",
            headers: null,
            partition: 0,
            DateTimeOffset.UnixEpoch,
            (_, error) =>
            {
                calls++;
                reported = error;
            });

        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(reported).IsTypeOf<TransactionException>();
        await Assert.That(((TransactionException)reported!).ErrorCode).IsEqualTo(ErrorCode.InvalidTxnState);
    }

    /// <summary>
    /// A produce admitted while the transaction was open can still be waiting (for topic metadata
    /// or a serializer) when the commit starts. The commit's flush does not see it, so if it
    /// appended later its record would be sent after EndTxn and open an untracked broker
    /// transaction. By the time EndTxn is written the commit has advanced the transactional
    /// generation, so such a produce is rejected at the append commit point, while a record that
    /// appended before the commit is sent and committed.
    /// </summary>
    [Test]
    public async Task CommitAsync_FencesProducesAdmittedBeforeTheCommitThatHaveNotAppended(
        CancellationToken cancellationToken)
    {
        var sent = new List<CapturedProduceBatch>();
        var leader = new TestKafkaConnection { BrokerId = 2, Port = 9093 };
        leader.SendProducePipelinedAfterWriteForRequest = request =>
        {
            lock (sent)
            {
                sent.AddRange(request.Batches);
            }

            return ValueTask.FromResult(Task.FromResult(CreateProduceSuccessResponse(request)));
        };
        await using PreparedCompletionHarness harness = BuildAbortDrainHarness(leader);
        KafkaProducer<string, string> producer = harness.Producer;

        ITransaction<string, string> transaction = producer.BeginTransaction();
        int admittedGeneration = producer.RecordAccumulator.TransactionalAppendGeneration;
        ValueTask<RecordMetadata> committedProduce = transaction.ProduceAsync(AbortDrainTopic, "key", "committed", cancellationToken);

        int generationAtEndTxn = admittedGeneration;
        await ((Transaction<string, string>)transaction).CommitAfterRequestWrittenAsync(
            () =>
            {
                generationAtEndTxn = producer.RecordAccumulator.TransactionalAppendGeneration;
                return ValueTask.CompletedTask;
            },
            cancellationToken);

        await committedProduce.AsTask().WaitAsync(cancellationToken);
        int sentRecords;
        lock (sent)
        {
            sentRecords = sent.Sum(batch => batch.RecordCount);
        }

        await Assert.That(sentRecords).IsEqualTo(1);
        await Assert.That(generationAtEndTxn).IsNotEqualTo(admittedGeneration);
        await Assert.That(producer._transactionState).IsEqualTo(TransactionState.Ready);
    }

    [Test]
    public async Task MarkTransactionAbortable_AfterConcurrentFatalBatch_KeepsFatalError()
    {
        await using KafkaProducer<string, string> producer = BuildTransactionalProducer(TransactionState.InTransaction);
        producer.OnTransactionalBatchFailed(42, 5, ErrorCode.ProducerFenced);

        bool marked = producer.MarkTransactionAbortable(ErrorCode.NetworkException);

        await Assert.That(marked).IsFalse();
        await Assert.That(producer._transactionState).IsEqualTo(TransactionState.FatalError);
        await Assert.That(producer._lastTransactionError).IsEqualTo(ErrorCode.ProducerFenced);
        await Assert.That(() => producer.ThrowIfTransactionFailedDuringFlush("Cannot commit transaction"))
            .Throws<FatalTransactionException>();
    }

    /// <summary>
    /// A send loop reports a producer-wide fatal failure while the abort's EndTxn is answered with
    /// an abortable error. The abortable transition is refused, and the caller must see the fatal
    /// failure with its own code, not an abortable exception that overwrites it. (A fence of the
    /// pre-abort identity during the abort is stale instead; see the next tests.)
    /// </summary>
    [Test]
    public async Task AbortAsync_AbortableEndTxnErrorAfterConcurrentFatalFailure_ThrowsFatalWithItsCode()
    {
        var preparedState = new PreparedTransactionState(42, 5);
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            preparedState,
            currentProducerId: preparedState.ProducerId,
            currentProducerEpoch: preparedState.ProducerEpoch,
            endTxnError: ErrorCode.TransactionAbortable);
        harness.Producer._transactionState = TransactionState.InTransaction;
        var transaction = new Transaction<string, string>(harness.Producer);
        harness.BeforeEndTxnResponse = () =>
            harness.Producer.OnTransactionalBatchFailed(42, 5, ErrorCode.ClusterAuthorizationFailed);

        FatalTransactionException? exception = await Assert.That(() => transaction.AbortAsync().AsTask())
            .Throws<FatalTransactionException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.ClusterAuthorizationFailed);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.FatalError);
        await Assert.That(harness.Producer._lastTransactionError).IsEqualTo(ErrorCode.ClusterAuthorizationFailed);
    }

    /// <summary>
    /// While an abort replaces the producer identity, the broker bumps the epoch before the producer
    /// installs the new one (TV2 at EndTxn, TV1 at the follow-up InitProducerId). A produce of the
    /// aborted transaction fenced under the identity the producer still holds is stale: the abort
    /// completes and the producer stays usable.
    /// </summary>
    [Test]
    [Arguments((short)3)]
    [Arguments((short)1)]
    public async Task AbortAsync_FenceOfThePreAbortIdentityWhileTheAbortReplacesIt_IsIgnored(
        short transactionFeatureVersion)
    {
        var preparedState = new PreparedTransactionState(42, 5);
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            preparedState,
            currentProducerId: preparedState.ProducerId,
            currentProducerEpoch: preparedState.ProducerEpoch,
            transactionFeatureVersion: transactionFeatureVersion,
            enableTwoPhaseCommit: transactionFeatureVersion >= 3);
        harness.Producer._transactionState = TransactionState.InTransaction;
        var transaction = new Transaction<string, string>(harness.Producer);
        bool reportTaken = true;

        void ReportFence()
        {
            reportTaken = harness.Producer.OnTransactionalBatchFailed(42, 5, ErrorCode.ProducerFenced);
        }

        if (transactionFeatureVersion >= 2)
        {
            harness.BeforeEndTxnResponse = ReportFence;
        }
        else
        {
            harness.BeforeInitProducerIdResponse = ReportFence;
        }

        await transaction.AbortAsync();

        await Assert.That(reportTaken).IsFalse();
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.Ready);
    }

    /// <summary>
    /// The abort window suppresses only fences of the identity being replaced. Once the abort has
    /// installed the new identity (the window is still open until the abort returns), a fence of a
    /// batch stamped with the new identity is a real fence by another instance and is fatal.
    /// </summary>
    [Test]
    public async Task AbortWindow_FenceOfTheNewlyInstalledIdentity_IsFatal()
    {
        await using KafkaProducer<string, string> producer = BuildTransactionalProducer(TransactionState.AbortingTransaction);
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(KafkaProducer<string, string>).GetMethod("SetAbortReplacingProducerIdentity", Flags)!
            .Invoke(producer, [true]);
        typeof(KafkaProducer<string, string>).GetMethod("ApplyTransactionalProducerIdentity", Flags)!
            .Invoke(producer, [42L, (short)6]);

        bool replacedIdentityReportTaken = producer.OnTransactionalBatchFailed(42, 5, ErrorCode.ProducerFenced);
        await Assert.That(replacedIdentityReportTaken).IsFalse();
        await Assert.That(producer._transactionState).IsEqualTo(TransactionState.AbortingTransaction);

        bool newIdentityReportTaken = producer.OnTransactionalBatchFailed(42, 6, ErrorCode.ProducerFenced);
        await Assert.That(newIdentityReportTaken).IsTrue();
        await Assert.That(producer._transactionState).IsEqualTo(TransactionState.FatalError);
        await Assert.That(producer._lastTransactionError).IsEqualTo(ErrorCode.ProducerFenced);
    }

    /// <summary>
    /// A producer-wide failure reported by a batch while InitTransactionsAsync waits for
    /// InitProducerId makes the producer fatal; the successful initialization must not overwrite
    /// that with Ready.
    /// </summary>
    [Test]
    public async Task InitTransactionsAsync_ProducerWideBatchFailureDuringInitProducerId_KeepsFatalError()
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 42,
            currentProducerEpoch: 5);
        harness.Producer._transactionState = TransactionState.Ready;
        harness.BeforeInitProducerIdResponse = () =>
            harness.Producer.OnTransactionalBatchFailed(42, 5, ErrorCode.ClusterAuthorizationFailed);

        FatalTransactionException? exception = await Assert.That(() => harness.Producer.InitTransactionsAsync().AsTask())
            .Throws<FatalTransactionException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.ClusterAuthorizationFailed);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.FatalError);
    }

    /// <summary>
    /// A fatal control-plane answer (here an EndTxn whose outcome is unknown) races a caller's
    /// abortable transition. Whatever the interleaving, the producer must end fatal: the abortable
    /// transition must never overwrite a fatal state written concurrently.
    /// </summary>
    [Test]
    public async Task FatalTransition_RacingAbortableTransition_AlwaysEndsFatal(CancellationToken cancellationToken)
    {
        await using KafkaProducer<string, string> producer = BuildTransactionalProducer(TransactionState.InTransaction);
        MethodInfo preserveTimeoutState = typeof(KafkaProducer<string, string>).GetMethod(
            "PreserveEndTransactionTimeoutState",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        Action<bool> markFatal = preserveTimeoutState.CreateDelegate<Action<bool>>(producer);

        int lost = RaceTransactionTransitions(
            reset: () =>
            {
                producer._lastTransactionError = ErrorCode.None;
                producer._transactionState = TransactionState.InTransaction;
            },
            first: () => producer.MarkTransactionAbortable(ErrorCode.NetworkException),
            second: () => markFatal(true),
            isValid: () => producer._transactionState == TransactionState.FatalError
                && producer._lastTransactionError == ErrorCode.RequestTimedOut,
            cancellationToken);

        await Assert.That(lost).IsEqualTo(0);
    }

    /// <summary>
    /// A successful abort finalizes the state while a send loop reports a fenced batch stamped with
    /// the transaction's identity. The finalizer must not read AbortingTransaction, lose the race to
    /// the fatal report, and then overwrite FatalError with Ready.
    /// </summary>
    [Test]
    public async Task FinalizeAfterAbort_RacingFencedBatchReport_AlwaysEndsFatal(CancellationToken cancellationToken)
    {
        await using KafkaProducer<string, string> producer = BuildTransactionalProducer(TransactionState.AbortingTransaction);

        int lost = RaceTransactionTransitions(
            reset: () =>
            {
                producer._lastTransactionError = ErrorCode.None;
                producer._transactionState = TransactionState.AbortingTransaction;
            },
            first: () => producer.FinalizeCompletedTransactionState(preserveAbortableError: false),
            second: () => producer.OnTransactionalBatchFailed(42, 5, ErrorCode.ProducerFenced),
            isValid: () => producer._transactionState == TransactionState.FatalError,
            cancellationToken);

        await Assert.That(lost).IsEqualTo(0);
    }

    /// <summary>
    /// Runs <paramref name="first"/> and <paramref name="second"/> on two threads released together,
    /// many times, with a varying spin offset so the two sweep across each other's check-then-write
    /// windows. Returns the number of rounds that ended in a state <paramref name="isValid"/> rejects.
    /// </summary>
    private static int RaceTransactionTransitions(
        Action reset,
        Action first,
        Action second,
        Func<bool> isValid,
        CancellationToken cancellationToken)
    {
        const int Rounds = 20_000;
        int lost = 0;
        int round = 0;
        int secondDone = 0;

        var secondThread = new Thread(() =>
        {
            for (int i = 1; i <= Rounds; i++)
            {
                GcSafeSpin.UntilAtLeast(ref round, i);
                Thread.SpinWait((i / 16) % 16);
                second();
                Volatile.Write(ref secondDone, i);
            }
        })
        {
            IsBackground = true
        };
        secondThread.Start();

        for (int i = 1; i <= Rounds && !cancellationToken.IsCancellationRequested; i++)
        {
            reset();
            Volatile.Write(ref round, i);
            Thread.SpinWait(i % 16);
            first();
            GcSafeSpin.UntilAtLeast(ref secondDone, i);
            if (!isValid())
            {
                lost++;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        secondThread.Join();
        return lost;
    }

    /// <summary>
    /// The flush that precedes EndTxn(commit) runs in CommittingTransaction: a batch failed during
    /// it must stop the commit instead of committing the transaction without its records.
    /// </summary>
    [Test]
    public async Task TransactionalBatchFailure_DuringCommitFlush_CommitThrowsAbortable()
    {
        await using KafkaProducer<string, string> producer = BuildTransactionalProducer(TransactionState.CommittingTransaction);

        producer.OnTransactionalBatchFailed(42, 5, ErrorCode.OutOfOrderSequenceNumber);

        AbortableTransactionException? exception = await Assert.That(
                () => producer.ThrowIfTransactionFailedDuringFlush("Cannot commit transaction"))
            .Throws<AbortableTransactionException>();
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.OutOfOrderSequenceNumber);
    }

    /// <summary>
    /// A batch stamped with an earlier producer identity belongs to a transaction that was already
    /// aborted (abort bumps the epoch under both TV1 and TV2): its rejection says nothing about the
    /// current transaction or the current epoch.
    /// </summary>
    [Test]
    [Arguments(ErrorCode.ProducerFenced, 42L, (short)4)]
    [Arguments(ErrorCode.InvalidProducerEpoch, 42L, (short)4)]
    [Arguments(ErrorCode.OutOfOrderSequenceNumber, 41L, (short)5)]
    public async Task TransactionalBatchFailure_FromEarlierProducerIdentity_IsIgnored(
        ErrorCode errorCode,
        long batchProducerId,
        short batchEpoch)
    {
        await using KafkaProducer<string, string> producer = BuildTransactionalProducer(TransactionState.InTransaction);

        bool reportTaken = producer.OnTransactionalBatchFailed(batchProducerId, batchEpoch, errorCode);

        await Assert.That(reportTaken).IsFalse();
        await Assert.That(producer._transactionState).IsEqualTo(TransactionState.InTransaction);
        await Assert.That(producer._lastTransactionError).IsEqualTo(ErrorCode.None);
    }

    /// <summary>
    /// Authorization and producer-ID-mapping failures are producer-wide, not scoped to the batch's
    /// epoch: a batch of an earlier identity that fails with one still makes the producer fatal.
    /// </summary>
    [Test]
    [Arguments(ErrorCode.TransactionalIdAuthorizationFailed)]
    [Arguments(ErrorCode.ClusterAuthorizationFailed)]
    [Arguments(ErrorCode.InvalidProducerIdMapping)]
    public async Task TransactionalBatchFailure_ProducerWideFatalErrorFromEarlierIdentity_MovesToFatalError(
        ErrorCode errorCode)
    {
        await using KafkaProducer<string, string> producer = BuildTransactionalProducer(TransactionState.InTransaction);

        bool reportTaken = producer.OnTransactionalBatchFailed(42, 4, errorCode);

        await Assert.That(reportTaken).IsTrue();
        await Assert.That(producer._transactionState).IsEqualTo(TransactionState.FatalError);
        await Assert.That(producer._lastTransactionError).IsEqualTo(errorCode);
    }

    /// <summary>
    /// The abortable error that refuses produce and commit carries the first failed batch as its
    /// inner exception; its error code must describe that same failure, even after a later
    /// abortable transition recorded another code.
    /// </summary>
    [Test]
    public async Task AbortableTransactionError_AfterALaterAbortableTransition_KeepsTheRetainedFailuresCode()
    {
        await using KafkaProducer<string, string> producer = BuildTransactionalProducer(TransactionState.InTransaction);
        var transaction = new Transaction<string, string>(producer);
        var tooLarge = new ProduceException(ErrorCode.MessageTooLarge, "Produce failed: MessageTooLarge");

        producer.OnTransactionalBatchFailed(42, 5, ErrorCode.MessageTooLarge, tooLarge);
        producer.MarkTransactionAbortable(ErrorCode.RequestTimedOut);

        AbortableTransactionException? exception = await Assert.That(() => transaction.CommitAsync().AsTask())
            .Throws<AbortableTransactionException>();
        await Assert.That(exception!.InnerException).IsSameReferenceAs(tooLarge);
        await Assert.That(exception.ErrorCode).IsEqualTo(ErrorCode.MessageTooLarge);
    }

    /// <summary>
    /// The sender picked the fatal exception while the batch's stamp was still current, then an
    /// abort replaced the producer identity before the batch reported its failure. The producer
    /// ignores the stale report, and that same decision picks what the records fail with: the
    /// caller must not be told to close a producer that is still usable.
    /// </summary>
    [Test]
    public async Task TransactionalBatchFailure_FatalPickedBeforeAnAbortReplacedTheIdentity_FailsRecordsAsAbortable()
    {
        await using KafkaProducer<string, string> producer = BuildTransactionalProducer(TransactionState.InTransaction);
        await using var sourcePool = new ValueTaskSourcePool<RecordMetadata>();
        PooledValueTaskSource<RecordMetadata>[] sources = System.Buffers.ArrayPool<PooledValueTaskSource<RecordMetadata>>.Shared.Rent(1);
        sources[0] = sourcePool.Rent();
        ValueTask<RecordMetadata> completion = sources[0].Task;
        var batch = new ReadyBatch(producer.RecordAccumulator);
        batch.Initialize(
            new TopicPartition("test-topic", 0),
            new RecordBatch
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
        var fenced = new FatalTransactionException(ErrorCode.ProducerFenced, "fenced")
        {
            TransactionalId = "test-txn-id"
        };

        // The abort completes and installs the bumped epoch after the sender chose the exception.
        SetInstanceField(producer, "_producerEpoch", (short)6);
        producer._transactionState = TransactionState.Ready;
        batch.Fail(fenced);

        AbortableTransactionException? exception = await Assert.That(async () => await completion)
            .Throws<AbortableTransactionException>();
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.ProducerFenced);
        await Assert.That(exception.TransactionalId).IsEqualTo("test-txn-id");
        await Assert.That(producer._transactionState).IsEqualTo(TransactionState.Ready);
    }

    /// <summary>
    /// Outside an open transaction there is nothing to abort; a late abortable failure must not
    /// block the next BeginTransaction, and it must not replace a fatal error.
    /// </summary>
    [Test]
    [Arguments((int)TransactionState.Ready)]
    [Arguments((int)TransactionState.AbortingTransaction)]
    [Arguments((int)TransactionState.FatalError)]
    public async Task TransactionalBatchFailure_AbortableErrorOutsideOpenTransaction_LeavesStateAlone(
        int initialStateValue)
    {
        var initialState = (TransactionState)initialStateValue;
        await using KafkaProducer<string, string> producer = BuildTransactionalProducer(initialState);

        producer.OnTransactionalBatchFailed(42, 5, ErrorCode.OutOfOrderSequenceNumber);

        await Assert.That(producer._transactionState).IsEqualTo(initialState);
    }

    /// <summary>
    /// A send loop can report a failed batch just as the abort starts (it read InTransaction before
    /// the abort moved the state on). The completed abort resolves that error too; keeping it would
    /// refuse the next BeginTransaction with nothing left to abort.
    /// </summary>
    [Test]
    public async Task AbortAsync_BatchFailureReportedWhileAborting_IsResolvedByTheAbort()
    {
        var preparedState = new PreparedTransactionState(42, 5);
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            preparedState,
            currentProducerId: preparedState.ProducerId,
            currentProducerEpoch: preparedState.ProducerEpoch);
        harness.Producer._transactionState = TransactionState.InTransaction;
        var transaction = new Transaction<string, string>(harness.Producer);
        harness.BeforeEndTxnResponse = () =>
        {
            harness.Producer._lastTransactionError = ErrorCode.OutOfOrderSequenceNumber;
            harness.Producer._transactionState = TransactionState.AbortableError;
        };

        await transaction.AbortAsync();

        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.Ready);
        await using ITransaction<string, string> next = harness.Producer.BeginTransaction();
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.InTransaction);
        harness.Producer._transactionState = TransactionState.Ready;
    }

    private const string AbortDrainTopic = "orders";

    /// <summary>
    /// A record still in an open batch when the transaction aborts belongs to the aborted
    /// transaction. It must fail with <see cref="ProduceErrorKind.TransactionAborted"/> and never be
    /// sent: left in the accumulator, it kept the aborted epoch's stamp, took the next transaction's
    /// records into the same batch, and used up the sequence numbers that the new epoch restarts at 0
    /// (Java <c>abortUndrainedBatches</c>).
    /// </summary>
    [Test]
    public async Task AbortAsync_OpenBatch_FailsItsRecordsAndTheNextTransactionStartsAtSequenceZero(
        CancellationToken cancellationToken)
    {
        var sent = new List<CapturedProduceBatch>();
        var leader = new TestKafkaConnection { BrokerId = 2, Port = 9093 };
        leader.SendProducePipelinedAfterWriteForRequest = request =>
        {
            lock (sent)
            {
                sent.AddRange(request.Batches);
            }

            return ValueTask.FromResult(Task.FromResult(CreateProduceSuccessResponse(request)));
        };
        await using PreparedCompletionHarness harness = BuildAbortDrainHarness(leader);
        KafkaProducer<string, string> producer = harness.Producer;
        RecordAccumulator accumulator = producer.RecordAccumulator;

        ITransaction<string, string> transaction = producer.BeginTransaction();
        // Enrolls the partition, so the abort ends a transaction the broker knows and bumps the epoch.
        await transaction.ProduceAsync(AbortDrainTopic, "key", "sent", cancellationToken);
        // A fire-and-forget record keeps its batch open for the whole linger (an awaited produce
        // lingers at most 2 ms), so the batch is still open when the transaction aborts.
        var abortedDelivery = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await producer.FireAsync(
            new ProducerMessage<string, string> { Topic = AbortDrainTopic, Key = "key", Value = "aborted" },
            (_, error) => abortedDelivery.TrySetResult(error));
        while (accumulator.UnsealedBatchCount == 0 && !abortedDelivery.Task.IsCompleted)
        {
            await Task.Delay(5, cancellationToken);
        }

        await Assert.That(accumulator.UnsealedBatchCount).IsEqualTo(1);

        await transaction.AbortAsync(cancellationToken);

        await using ITransaction<string, string> next = producer.BeginTransaction();
        ValueTask<RecordMetadata> nextProduce = next.ProduceAsync(AbortDrainTopic, "key", "next", cancellationToken);
        await producer.FlushAsync(cancellationToken);
        await nextProduce.AsTask().WaitAsync(cancellationToken);

        CapturedProduceBatch[] sentBatches;
        lock (sent)
        {
            sentBatches = [.. sent];
        }
        // Producer ID / epoch / base sequence / record count of every batch on the wire: the sent
        // record, then only the next transaction's record, under the bumped epoch, starting the
        // partition at sequence 0.
        string wire = string.Join(
            "; ",
            sentBatches.Select(batch =>
                $"{batch.ProducerId}/{batch.ProducerEpoch}/{batch.BaseSequence}/{batch.RecordCount}"));
        await Assert.That(wire).IsEqualTo("42/5/0/1; 42/6/0/1");

        Exception? error = await abortedDelivery.Task.WaitAsync(cancellationToken);
        await Assert.That(error).IsTypeOf<ProduceException>();
        await Assert.That(((ProduceException)error!).Kind).IsEqualTo(ProduceErrorKind.TransactionAborted);
    }

    /// <summary>
    /// A batch already sent when the transaction aborts is part of it. EndTxn(abort) must wait for
    /// its answer: an abort marker written ahead of the batch would leave the batch's records
    /// outside the aborted transaction, and under TV2 the sequence reset that follows EndTxn would
    /// race the batch.
    /// </summary>
    [Test]
    public async Task AbortAsync_InFlightBatch_IsAnsweredBeforeEndTxn(CancellationToken cancellationToken)
    {
        var heldResponse = new TaskCompletionSource<ProduceResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var produceSent = new TaskCompletionSource<CapturedProduceRequest>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var leader = new TestKafkaConnection { BrokerId = 2, Port = 9093 };
        leader.SendProducePipelinedAfterWriteForRequest = request =>
        {
            produceSent.TrySetResult(request);
            return ValueTask.FromResult(heldResponse.Task);
        };
        await using PreparedCompletionHarness harness = BuildAbortDrainHarness(leader);
        KafkaProducer<string, string> producer = harness.Producer;
        long inFlightBatchesAtEndTxn = -1L;
        harness.BeforeEndTxnResponse = () =>
            inFlightBatchesAtEndTxn = producer.RecordAccumulator.InFlightBatchCount;

        ITransaction<string, string> transaction = producer.BeginTransaction();
        // A sole awaited produce is sealed and sent at once.
        ValueTask<RecordMetadata> inFlightProduce = transaction.ProduceAsync(AbortDrainTopic, "key", "in-flight", cancellationToken);
        CapturedProduceRequest request = await produceSent.Task.WaitAsync(cancellationToken);

        Task abort = transaction.AbortAsync(cancellationToken).AsTask();
        // Gives an abort that does not wait for the batch the time to send EndTxn.
        await Task.Delay(300, cancellationToken);
        int endTxnRequestsBeforeAnswer = harness.EndTxnRequests;
        heldResponse.SetResult(CreateProduceSuccessResponse(request));
        await abort.WaitAsync(cancellationToken);

        await Assert.That(endTxnRequestsBeforeAnswer).IsEqualTo(0);
        await Assert.That(harness.EndTxnRequests).IsEqualTo(1);
        await Assert.That(inFlightBatchesAtEndTxn).IsEqualTo(0L);
        await Assert.That(inFlightProduce.IsCompletedSuccessfully).IsTrue();
        await Assert.That(producer._transactionState).IsEqualTo(TransactionState.Ready);
    }

    /// <summary>
    /// The wait for in-flight batches shares the abort's max.block.ms budget. When the budget runs
    /// out first, EndTxn is never sent, so the transaction stays abortable and the caller aborts again.
    /// </summary>
    [Test]
    public async Task AbortAsync_InFlightBatchOutlastsTheBudget_TimesOutWithoutSendingEndTxn(
        CancellationToken cancellationToken)
    {
        var heldResponse = new TaskCompletionSource<ProduceResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var produceSent = new TaskCompletionSource<CapturedProduceRequest>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var leader = new TestKafkaConnection { BrokerId = 2, Port = 9093 };
        leader.SendProducePipelinedAfterWriteForRequest = request =>
        {
            produceSent.TrySetResult(request);
            return ValueTask.FromResult(heldResponse.Task);
        };
        await using PreparedCompletionHarness harness = BuildAbortDrainHarness(leader, maxBlockMs: 300);
        KafkaProducer<string, string> producer = harness.Producer;

        ITransaction<string, string> transaction = producer.BeginTransaction();
        ValueTask<RecordMetadata> inFlightProduce = transaction.ProduceAsync(AbortDrainTopic, "key", "in-flight", cancellationToken);
        CapturedProduceRequest request = await produceSent.Task.WaitAsync(cancellationToken);

        try
        {
            await Assert.That(async () => await transaction.AbortAsync(cancellationToken))
                .Throws<KafkaTimeoutException>();
            await Assert.That(harness.EndTxnRequests).IsEqualTo(0);
            await Assert.That(producer._transactionState).IsEqualTo(TransactionState.AbortableError);
        }
        finally
        {
            heldResponse.TrySetResult(CreateProduceSuccessResponse(request));
            await inFlightProduce.AsTask().WaitAsync(cancellationToken);
            // CompleteSend resolves delivery before CleanupBatch removes the batch from the
            // pipeline. Wait for that terminal bookkeeping outside the 300 ms abort budget;
            // under suite load the sender can be descheduled after completing delivery.
            await producer.RecordAccumulator.WaitForInFlightBatchesAsync(cancellationToken);
        }

        await Assert.That(producer.RecordAccumulator.InFlightBatchCount).IsEqualTo(0L);
        // Once the batch has left the pipeline, aborting again completes the transaction.
        await transaction.AbortAsync(cancellationToken);
        await Assert.That(harness.EndTxnRequests).IsEqualTo(1);
        await Assert.That(producer._transactionState).IsEqualTo(TransactionState.Ready);
    }

    /// <summary>
    /// A TV2 producer (42, epoch 5) whose coordinator is broker 1 and whose partition
    /// <c>orders-0</c> is led by <paramref name="leader"/> (broker 2). A long linger keeps a batch
    /// open until the test seals it.
    /// </summary>
    private static PreparedCompletionHarness BuildAbortDrainHarness(
        TestKafkaConnection leader,
        int maxBlockMs = 5_000)
    {
        PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            new PreparedTransactionState(42, 5),
            currentProducerId: 42,
            currentProducerEpoch: 5,
            maxBlockMs: maxBlockMs,
            brokerCount: 2,
            brokerConnection: brokerId => brokerId == leader.BrokerId ? leader : null,
            topics: [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = AbortDrainTopic,
                    Partitions =
                    [
                        new PartitionMetadata
                        {
                            ErrorCode = ErrorCode.None,
                            PartitionIndex = 0,
                            LeaderId = leader.BrokerId,
                            ReplicaNodes = [leader.BrokerId],
                            IsrNodes = [leader.BrokerId]
                        }
                    ]
                }
            ],
            lingerMs: 60_000);
        // The identity InitTransactionsAsync publishes to the accumulator, which stamps new batches.
        harness.Producer.RecordAccumulator.ProducerId = 42;
        harness.Producer.RecordAccumulator.ProducerEpoch = 5;
        harness.Producer.RecordAccumulator.IsTransactional = true;
        harness.Producer._transactionState = TransactionState.Ready;
        return harness;
    }

    private static ProduceResponse CreateProduceSuccessResponse(CapturedProduceRequest request)
    {
        long offset = 0L;
        return new ProduceResponse
        {
            TopicCount = 1,
            Responses =
            [
                new ProduceResponseTopicData
                {
                    Name = AbortDrainTopic,
                    PartitionCount = request.Batches.Count,
                    PartitionResponses = request.Batches
                        .Select(batch => new ProduceResponsePartitionData
                        {
                            Index = batch.Partition,
                            ErrorCode = ErrorCode.None,
                            BaseOffset = offset++
                        })
                        .ToArray()
                }
            ]
        };
    }

    [Test]
    public async Task InitTransactionsAsync_WithoutTransactionalId_Throws()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .Build();

        Func<Task> act = () => producer.InitTransactionsAsync().AsTask();
        await Assert.That(act).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task PurgeAsync_InTransaction_ThrowsInvalidOperationException()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithTransactionalId("test-txn-id")
            .Build();

        var kafkaProducer = (KafkaProducer<string, string>)producer;
        SetInstanceField(kafkaProducer, "_initialized", true);
        kafkaProducer._transactionState = TransactionState.InTransaction;

        await Assert.That(async () => await producer.PurgeAsync(PurgeOptions.All)).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task TransactionState_Enum_HasExpectedValues()
    {
        // Verify enum values exist and are distinct
        TransactionState[] values = Enum.GetValues<TransactionState>();
        await Assert.That(values).Count().IsEqualTo(8);
        await Assert.That(values).Contains(TransactionState.Uninitialized);
        await Assert.That(values).Contains(TransactionState.Ready);
        await Assert.That(values).Contains(TransactionState.InTransaction);
        await Assert.That(values).Contains(TransactionState.PreparedTransaction);
        await Assert.That(values).Contains(TransactionState.CommittingTransaction);
        await Assert.That(values).Contains(TransactionState.AbortingTransaction);
        await Assert.That(values).Contains(TransactionState.AbortableError);
        await Assert.That(values).Contains(TransactionState.FatalError);
    }

    [Test]
    public async Task TransactionState_ValuesAreDistinct()
    {
        TransactionState[] values = Enum.GetValues<TransactionState>();
        TransactionState[] distinctValues = values.Distinct().ToArray();
        await Assert.That(distinctValues).Count().IsEqualTo(values.Length);
    }

    [Test]
    public async Task ProducerOptions_TransactionalId_DefaultsToNull()
    {
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"] };
        await Assert.That(options.TransactionalId).IsNull();
    }

    [Test]
    public async Task ProducerOptions_EnableTwoPhaseCommit_DefaultsToFalse()
    {
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"] };
        await Assert.That(options.EnableTwoPhaseCommit).IsFalse();
    }

    [Test]
    public async Task ProducerOptions_TransactionTimeoutMs_DefaultsTo60000()
    {
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"] };
        await Assert.That(options.TransactionTimeoutMs).IsEqualTo(60000);
    }

    [Test]
    public async Task ProducerOptions_TransactionalId_CanBeSet()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            TransactionalId = "my-txn-id"
        };
        await Assert.That(options.TransactionalId).IsEqualTo("my-txn-id");
    }

    [Test]
    public async Task ProducerOptions_EnableTwoPhaseCommit_CanBeSet()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            EnableTwoPhaseCommit = true
        };
        await Assert.That(options.EnableTwoPhaseCommit).IsTrue();
    }

    [Test]
    public async Task ProducerOptions_TransactionTimeoutMs_CanBeSet()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            TransactionTimeoutMs = 30000
        };
        await Assert.That(options.TransactionTimeoutMs).IsEqualTo(30000);
    }

    [Test]
    public async Task WithTransactionalId_ReturnsBuilderForChaining()
    {
        ProducerBuilder<string, string> originalBuilder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092");

        ProducerBuilder<string, string> returnedBuilder = originalBuilder.WithTransactionalId("test-txn-id");

        await Assert.That(returnedBuilder).IsSameReferenceAs(originalBuilder);
    }

    [Test]
    public async Task WithTransactionalId_BuildsProducer()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithTransactionalId("test-txn-id")
            .Build();

        await Assert.That(producer).IsNotNull();
    }

    [Test]
    public async Task WithTwoPhaseCommit_ReturnsBuilderForChaining()
    {
        ProducerBuilder<string, string> originalBuilder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithTransactionalId("test-txn-id");

        ProducerBuilder<string, string> returnedBuilder = originalBuilder.WithTwoPhaseCommit();

        await Assert.That(returnedBuilder).IsSameReferenceAs(originalBuilder);
    }

    [Test]
    public async Task Build_WithTwoPhaseCommitWithoutTransactionalId_ThrowsInvalidOperationException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithTwoPhaseCommit();

        await Assert.That(() => builder.Build()).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task WithTransactionalId_CanChainWithAcks()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithTransactionalId("test-txn-id")
            .WithAcks(Acks.All)
            .Build();

        await Assert.That(producer).IsNotNull();
    }

    [Test]
    public async Task ITransaction_Interface_HasExpectedMethods()
    {
        // Verify the interface shape at compile time by checking method existence
        MethodInfo[] methods = typeof(ITransaction<string, string>).GetMethods();
        string[] methodNames = methods.Select(m => m.Name).ToArray();

        await Assert.That(methodNames).Contains("ProduceAsync");
        await Assert.That(methodNames).Contains("CommitAsync");
        await Assert.That(methodNames).Contains("PrepareAsync");
        await Assert.That(methodNames).Contains("AbortAsync");
        await Assert.That(methodNames).Contains("SendOffsetsToTransactionAsync");
    }

    [Test]
    public async Task IKafkaProducer_Interface_HasExpectedTransactionMethods()
    {
        MethodInfo[] methods = typeof(IKafkaProducer<string, string>).GetMethods();
        string[] methodNames = methods.Select(m => m.Name).ToArray();

        await Assert.That(methodNames).Contains("BeginTransaction");
        await Assert.That(methodNames).Contains("InitTransactionsAsync");
        await Assert.That(methodNames).Contains("CompletePreparedTransactionAsync");

        MethodInfo completePreparedMethod = methods.Single(m => m.Name == "CompletePreparedTransactionAsync");
        await Assert.That(completePreparedMethod.GetParameters().Any(p =>
            p.Name == "committed" && p.ParameterType == typeof(bool))).IsTrue();
    }

    [Test]
    [Arguments(0L, (short)0, "0:0")]
    [Arguments(42L, (short)7, "42:7")]
    [Arguments(long.MaxValue, short.MaxValue, "9223372036854775807:32767")]
    public async Task PreparedTransactionState_ToStringAndParse_RoundTrips(long producerId, short producerEpoch, string checkpoint)
    {
        var state = new PreparedTransactionState(producerId, producerEpoch);

        await Assert.That(state.ToString()).IsEqualTo(checkpoint);
        var parsed = PreparedTransactionState.Parse(checkpoint);
        await Assert.That(parsed).IsEqualTo(state);
        await Assert.That(parsed.HasTransaction).IsTrue();
        await Assert.That(PreparedTransactionState.TryParse(checkpoint, out PreparedTransactionState result)).IsTrue();
        await Assert.That(result).IsEqualTo(state);
    }

    [Test]
    [Arguments("42")]
    [Arguments(":7")]
    [Arguments("42:")]
    [Arguments(":")]
    [Arguments("42:7:1")]
    [Arguments("-1:7")]
    [Arguments("42:-1")]
    [Arguments("9223372036854775808:7")]
    [Arguments("42:32768")]
    public async Task PreparedTransactionState_InvalidCheckpoint_RejectsInput(string checkpoint)
    {
        await Assert.That(PreparedTransactionState.TryParse(checkpoint, out _)).IsFalse();
        await Assert.That(() => PreparedTransactionState.Parse(checkpoint)).Throws<FormatException>();
    }

    [Test]
    public async Task PreparedTransactionState_IgnoresCurrentCulture()
    {
        // The culture flows with this test's execution context only.
        CultureInfo.CurrentCulture = CreateCultureWithCustomSigns();
        var state = new PreparedTransactionState(9_000_000_000, 7);

        string text = state.ToString();

        await Assert.That(text).IsEqualTo("9000000000:7");
        await Assert.That(PreparedTransactionState.Parse(text)).IsEqualTo(state);
        await Assert.That(PreparedTransactionState.TryParse("+42:+7", out PreparedTransactionState signed)).IsTrue();
        await Assert.That(signed).IsEqualTo(new PreparedTransactionState(42, 7));
        await Assert.That(PreparedTransactionState.TryParse("#42:7", out _)).IsFalse();
        await Assert.That(PreparedTransactionState.TryParse("42:#7", out _)).IsFalse();
    }

    private static CultureInfo CreateCultureWithCustomSigns()
    {
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.PositiveSign = "#";
        culture.NumberFormat.NegativeSign = "~";
        return culture;
    }

    [Test]
    public async Task PreparedTransactionState_Empty_HasNoTransaction()
    {
        PreparedTransactionState state = PreparedTransactionState.Empty;

        await Assert.That(state.HasTransaction).IsFalse();
        await Assert.That(state.ToString()).IsEqualTo(string.Empty);
        await Assert.That(PreparedTransactionState.Parse(string.Empty)).IsEqualTo(state);
    }

    [Test]
    public async Task PrepareAsync_WithTwoPhaseCommit_SetsPreparedState()
    {
        await using KafkaProducer<string, string> producer = BuildInitializedTransactionalProducer(enableTwoPhaseCommit: true);
        await using ITransaction<string, string> transaction = producer.BeginTransaction();

        PreparedTransactionState state = await transaction.PrepareAsync();

        await Assert.That(state).IsEqualTo(new PreparedTransactionState(42, 5));
        await Assert.That(producer._transactionState).IsEqualTo(TransactionState.PreparedTransaction);
        await Assert.That(producer._preparedTransactionState).IsEqualTo(state);
    }

    [Test]
    public async Task PrepareAsync_WithoutTwoPhaseCommit_ThrowsTransactionException()
    {
        await using KafkaProducer<string, string> producer = BuildInitializedTransactionalProducer(enableTwoPhaseCommit: false);
        ITransaction<string, string> transaction = producer.BeginTransaction();

        try
        {
            await Assert.That(async () =>
            {
                await transaction.PrepareAsync();
            }).Throws<TransactionException>();
        }
        finally
        {
            producer._transactionState = TransactionState.Ready;
            await transaction.DisposeAsync();
        }
    }

    [Test]
    public async Task BeginTransaction_WithPreparedTransaction_ThrowsInvalidOperationException()
    {
        await using KafkaProducer<string, string> producer = BuildInitializedTransactionalProducer(enableTwoPhaseCommit: true);
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.PrepareAsync();

        await Assert.That(() => producer.BeginTransaction()).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task ProduceAsync_AfterPrepare_ThrowsInvalidOperationException()
    {
        await using KafkaProducer<string, string> producer = BuildInitializedTransactionalProducer(enableTwoPhaseCommit: true);
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.PrepareAsync();

        await Assert.That(async () =>
        {
            await transaction.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = "orders",
                Value = "value"
            });
        }).Throws<InvalidOperationException>();
        await Assert.That(async () =>
        {
            await transaction.ProduceAsync("orders", key: null, "value");
        }).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task SendOffsetsToTransactionAsync_AfterPrepare_ThrowsInvalidOperationException()
    {
        await using KafkaProducer<string, string> producer = BuildInitializedTransactionalProducer(enableTwoPhaseCommit: true);
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.PrepareAsync();

        await Assert.That(async () =>
        {
            await transaction.SendOffsetsToTransactionAsync(
                [new TopicPartitionOffset("orders", 0, 10)],
                "group-1");
        }).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task CompletePreparedTransactionAsync_WithEmptyState_ThrowsArgumentException()
    {
        await using KafkaProducer<string, string> producer = BuildInitializedTransactionalProducer(enableTwoPhaseCommit: true);

        await Assert.That(async () => await producer.CompletePreparedTransactionAsync(PreparedTransactionState.Empty, committed: true)).Throws<ArgumentException>();
    }

    [Test]
    public async Task CompletePreparedTransactionAsync_Commit_UsesPreparedTransactionProducerIdentity()
    {
        var preparedState = new PreparedTransactionState(1001, 4);
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            preparedState,
            currentProducerId: 2002,
            currentProducerEpoch: 9);

        await harness.Producer.CompletePreparedTransactionAsync(preparedState, committed: true);

        EndTxnRequest request = harness.CapturedRequest;
        await Assert.That(request.ProducerId).IsEqualTo(preparedState.ProducerId);
        await Assert.That(request.ProducerEpoch).IsEqualTo(preparedState.ProducerEpoch);
        await Assert.That(request.Committed).IsTrue();
        await Assert.That(GetInstanceField<long>(harness.Producer, "_producerId")).IsEqualTo(2002);
        await Assert.That(GetInstanceField<short>(harness.Producer, "_producerEpoch")).IsEqualTo((short)9);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.Ready);
        await Assert.That(harness.Producer._preparedTransactionState).IsEqualTo(PreparedTransactionState.Empty);
    }

    [Test]
    public async Task CompletePreparedTransactionAsync_HoldsConnectionLeaseDuringRequest()
    {
        var preparedState = new PreparedTransactionState(1001, 4);
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            preparedState,
            currentProducerId: 2002,
            currentProducerEpoch: 9);

        await harness.Producer.CompletePreparedTransactionAsync(preparedState, committed: true);

        await Assert.That(harness.LeaseCountDuringRequest).IsEqualTo(1);
        await Assert.That(harness.LeaseCount).IsEqualTo(0);
    }

    [Test]
    public async Task CommitAsync_FeatureDriftPreservesFatalState()
    {
        var preparedState = new PreparedTransactionState(42, 5);
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            preparedState,
            currentProducerId: preparedState.ProducerId,
            currentProducerEpoch: preparedState.ProducerEpoch);
        harness.Producer._preparedTransactionState = PreparedTransactionState.Empty;
        harness.Producer._transactionState = TransactionState.InTransaction;
        await using var transaction = new Transaction<string, string>(harness.Producer);
        SetFinalizedTransactionVersion(harness.Producer, 2);

        FatalTransactionException? exception = await Assert.That(() => transaction.CommitAsync().AsTask())
            .Throws<FatalTransactionException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnsupportedVersion);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.FatalError);
        await Assert.That(() => harness.Producer.BeginTransaction()).Throws<FatalTransactionException>();
    }

    [Test]
    public async Task CommitAfterRequestWrittenAsync_CallbackFailure_AbandonsResponse()
    {
        var preparedState = new PreparedTransactionState(1001, 4);
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            preparedState,
            currentProducerId: 2002,
            currentProducerEpoch: 9);
        harness.Producer._transactionState = TransactionState.InTransaction;
        await using var transaction = new Transaction<string, string>(harness.Producer);
        var callbackFailure = new InvalidOperationException("callback failed");

        InvalidOperationException? exception = await Assert.That(() => transaction.CommitAfterRequestWrittenAsync(
                () => ValueTask.FromException(callbackFailure)).AsTask())
            .Throws<InvalidOperationException>();

        await Assert.That(exception).IsSameReferenceAs(callbackFailure);
        await Assert.That(harness.PipelinedResponseAbandonCalls).IsEqualTo(1);
    }

    [Test]
    public async Task ReinitializeProducerIdAsync_HoldsConnectionLeaseDuringRequest()
    {
        var preparedState = new PreparedTransactionState(1001, 4);
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            preparedState,
            currentProducerId: 2002,
            currentProducerEpoch: 9);

        await harness.Producer.ReinitializeProducerIdAsync(CancellationToken.None);

        await Assert.That(harness.LeaseCountDuringRequest).IsEqualTo(1);
        await Assert.That(harness.LeaseCount).IsEqualTo(0);
    }

    [Test]
    public async Task InitTransactionsAsync_RetriesBeyondPreviousAttemptLimits()
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            coordinatorRetriableFailuresBeforeSuccess: 5,
            initProducerIdRetriableFailuresBeforeSuccess: 10,
            maxBlockMs: 60_000);
        harness.Producer._transactionState = TransactionState.Uninitialized;

        await harness.Producer.InitTransactionsAsync();

        await Assert.That(harness.FindCoordinatorRequests).IsEqualTo(6);
        await Assert.That(harness.InitProducerIdRequests).IsEqualTo(11);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.Ready);
    }

    [Test]
    public async Task InitTransactionsAsync_EmptyCoordinatorResponse_RetriesWithinDeadline()
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            emptyCoordinatorResponsesBeforeSuccess: 1,
            maxBlockMs: 60_000);
        harness.Producer._transactionState = TransactionState.Uninitialized;

        await harness.Producer.InitTransactionsAsync();

        await Assert.That(harness.FindCoordinatorRequests).IsEqualTo(2);
        await Assert.That(harness.InitProducerIdRequests).IsEqualTo(1);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.Ready);
    }

    [Test]
    public async Task InitTransactionsAsync_SharedDeadlineSpansCoordinatorAndProducerId(
        CancellationToken cancellationToken)
    {
        var transactionClock = new FakeTransactionClock();
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            initProducerIdRetriableFailuresBeforeSuccess: 1,
            transactionClock: transactionClock,
            findCoordinatorAdvanceMs: 20_000,
            initProducerIdAdvanceMs: 40_000,
            maxBlockMs: 60_000);
        harness.Producer._transactionState = TransactionState.Uninitialized;

        KafkaTimeoutException? exception = await Assert.That(() => harness.Producer.InitTransactionsAsync(
                cancellationToken).AsTask())
            .Throws<KafkaTimeoutException>();

        await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Transaction);
        await Assert.That(exception.Elapsed).IsEqualTo(TimeSpan.FromSeconds(60));
        await Assert.That(harness.FindCoordinatorRequests).IsEqualTo(1);
        await Assert.That(harness.InitProducerIdRequests).IsEqualTo(1);
    }

    [Test]
    public async Task InitTransactionsAsync_MaxBlockDeadline_IncludesLockAcquisition(
        CancellationToken cancellationToken)
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            maxBlockMs: 1000);
        harness.Producer._transactionState = TransactionState.Uninitialized;
        SemaphoreSlim transactionLock = GetInstanceField<SemaphoreSlim>(harness.Producer, "_transactionLock");
        await transactionLock.WaitAsync(cancellationToken);

        try
        {
            KafkaTimeoutException? exception = await Assert.That(() => harness.Producer.InitTransactionsAsync(
                    cancellationToken).AsTask())
                .Throws<KafkaTimeoutException>();

            await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Transaction);
            await Assert.That(harness.FindCoordinatorRequests).IsEqualTo(0);
        }
        finally
        {
            transactionLock.Release();
        }
    }

    [Test]
    public async Task CommitAsync_MaxBlockDeadline_IncludesFlush(
        CancellationToken cancellationToken)
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            maxBlockMs: 1000);
        harness.Producer._transactionState = TransactionState.InTransaction;
        RecordAccumulator accumulator = GetInstanceField<RecordAccumulator>(harness.Producer, "_accumulator");
        // A flush waits for the batches at its checkpoint (#3386), so fake one tracked in-flight batch.
        SetInstanceField(accumulator, "_inFlightBatchCount", 1L);
        SetInstanceField(accumulator, "_inFlightEntrySequence", 1L);
        SetInstanceField<ReadyBatch?>(accumulator, "_inFlightBatchHead", new ReadyBatch { InFlightEntrySequence = 1 });
        await using var transaction = new Transaction<string, string>(harness.Producer);

        try
        {
            KafkaTimeoutException? exception = await Assert.That(() => transaction.CommitAsync(cancellationToken).AsTask())
                .Throws<KafkaTimeoutException>();

            await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Transaction);
            await Assert.That(exception.Configured).IsEqualTo(TimeSpan.FromMilliseconds(1000));
            await Assert.That(exception.IsFatal).IsFalse();
            await Assert.That(harness.EndTxnRequests).IsEqualTo(0);
            await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.AbortableError);
        }
        finally
        {
            SetInstanceField(accumulator, "_inFlightBatchCount", 0L);
            SetInstanceField<ReadyBatch?>(accumulator, "_inFlightBatchHead", null);
            GetInstanceField<TaskCompletionSource<bool>?>(accumulator, "_flushTcs")?.TrySetResult(true);
        }
    }

    [Test]
    public async Task ReinitializeProducerIdAsync_MaxBlockDeadline_ThrowsTransactionTimeout()
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            initProducerIdRetriableFailuresBeforeSuccess: int.MaxValue,
            retryBackoffMs: 10,
            maxBlockMs: 1000);

        KafkaTimeoutException? exception = await Assert.That(() => harness.Producer.ReinitializeProducerIdAsync(
                CancellationToken.None).AsTask())
            .Throws<KafkaTimeoutException>();

        await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Transaction);
        await Assert.That(exception.Configured).IsEqualTo(TimeSpan.FromMilliseconds(1000));
        await Assert.That(exception.Message).Contains("max.block.ms (1000ms)");
    }

    [Test]
    public async Task ReinitializeProducerIdAsync_MaxBlockDeadline_CancelsInFlightRequest(
        CancellationToken cancellationToken)
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            initProducerIdWaitsForCancellation: true,
            maxBlockMs: 1000);

        KafkaTimeoutException? exception = await Assert.That(() => harness.Producer.ReinitializeProducerIdAsync(
                cancellationToken).AsTask())
            .Throws<KafkaTimeoutException>();

        await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Transaction);
        await Assert.That(harness.InitProducerIdRequests).IsEqualTo(1);
    }

    [Test]
    public async Task InitTransactionsAsync_ReadyProducerInFlightInitTimeout_PreservesFatalState(
        CancellationToken cancellationToken)
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            initProducerIdWaitsForCancellation: true,
            maxBlockMs: 1000);
        harness.Producer._transactionState = TransactionState.Ready;

        KafkaTimeoutException? exception = await Assert.That(() => harness.Producer.InitTransactionsAsync(
                cancellationToken).AsTask())
            .Throws<KafkaTimeoutException>();

        await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Transaction);
        await Assert.That(exception.IsFatal).IsTrue();
        await Assert.That(harness.InitProducerIdRequests).IsEqualTo(1);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.FatalError);
        await Assert.That(() => harness.Producer.BeginTransaction()).Throws<FatalTransactionException>();
    }

    [Test]
    public async Task InitTransactionsAsync_CallerCancellationInFlight_PreservesFatalState(
        CancellationToken cancellationToken)
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            initProducerIdWaitsForCancellation: true,
            maxBlockMs: 60_000);
        harness.Producer._transactionState = TransactionState.Ready;
        using var callerCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task initializationTask = harness.Producer.InitTransactionsAsync(callerCancellation.Token).AsTask();

        await harness.InitProducerIdStarted.WaitAsync(cancellationToken);
        callerCancellation.Cancel();

        await Assert.That(() => initializationTask).Throws<OperationCanceledException>();
        await Assert.That(harness.InitProducerIdRequests).IsEqualTo(1);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.FatalError);
        await Assert.That(() => harness.Producer.BeginTransaction()).Throws<FatalTransactionException>();
    }

    [Test]
    public async Task InitTransactionsAsync_CancellationBeforeWrite_DoesNotPoisonProducer(
        CancellationToken cancellationToken)
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            initProducerIdWaitsBeforeWriteForCancellation: true,
            maxBlockMs: 60_000);
        harness.Producer._transactionState = TransactionState.Ready;
        using var callerCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task initializationTask = harness.Producer.InitTransactionsAsync(callerCancellation.Token).AsTask();

        await harness.InitProducerIdStarted.WaitAsync(cancellationToken);
        callerCancellation.Cancel();

        await Assert.That(() => initializationTask).Throws<OperationCanceledException>();
        await Assert.That(harness.InitProducerIdRequests).IsEqualTo(1);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.Ready);
    }

    [Test]
    public async Task EndTransactionAsync_RetriesBeyondPreviousAttemptLimit()
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            endTxnRetriableFailuresBeforeSuccess: 5,
            maxBlockMs: 60_000);

        await harness.Producer.EndTransactionAsync(committed: true, CancellationToken.None);

        await Assert.That(harness.EndTxnRequests).IsEqualTo(6);
    }

    [Test]
    public async Task AddPartitionsToTransactionAsync_RetriesBeyondPreviousAttemptLimit()
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            addPartitionsRetriableFailuresBeforeSuccess: 5,
            maxBlockMs: 60_000);

        await harness.Producer.AddPartitionsToTransactionAsync(
            [new TopicPartition("orders", 0)],
            CancellationToken.None);

        await Assert.That(harness.AddPartitionsRequests).IsEqualTo(6);
    }

    [Test]
    public async Task AddPartitionsToTransactionAsync_MultipleNotCoordinatorErrors_RediscoversOnce()
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            addPartitionsRetriableFailuresBeforeSuccess: 1,
            addPartitionsRetriableError: ErrorCode.NotCoordinator,
            maxBlockMs: 60_000);

        await harness.Producer.AddPartitionsToTransactionAsync(
            [new TopicPartition("orders", 0), new TopicPartition("orders", 1)],
            CancellationToken.None);

        await Assert.That(harness.AddPartitionsRequests).IsEqualTo(2);
        await Assert.That(harness.FindCoordinatorRequests).IsEqualTo(1);
    }

    [Test]
    [Arguments(ErrorCode.UnknownTopicOrPartition)]
    [Arguments(ErrorCode.UnknownTopicId)]
    public async Task AddPartitionsToTransactionAsync_UnknownTopicError_RetriesInsteadOfEnrolling(
        ErrorCode errorCode)
    {
        // The coordinator's metadata has not caught up with a new topic or partition yet. The
        // partitions are not in the transaction, so the call must retry rather than report success.
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            addPartitionsRetriableFailuresBeforeSuccess: 1,
            addPartitionsRetriableError: errorCode,
            maxBlockMs: 60_000);

        await harness.Producer.AddPartitionsToTransactionAsync(
            [new TopicPartition("orders", 0)],
            CancellationToken.None);

        await Assert.That(harness.AddPartitionsRequests).IsEqualTo(2);
    }

    [Test]
    public async Task TransactionPartitionEnrollment_UnknownTopicError_HoldsBatchesUntilCoordinatorAddsPartition(
        CancellationToken cancellationToken)
    {
        // Drives the delivery path's enrollment rather than the request method: the held batches
        // are released only when the enrollment waiter fires, so it must not fire until the
        // coordinator has actually added the partition.
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            transactionFeatureVersion: 1,
            enableTwoPhaseCommit: false);
        ReadyBatch batch = CreateEnrollmentBatch("new-topic", 0);
        var enrollmentCompleted = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        bool releasedBeforeRetry = false;
        harness.AddPartitionsError = (requestNumber, _) =>
        {
            if (requestNumber == 1)
            {
                return ErrorCode.UnknownTopicOrPartition;
            }

            releasedBeforeRetry |= enrollmentCompleted.Task.IsCompleted;
            return ErrorCode.None;
        };

        TransactionPartitionEnrollmentResult pending = harness.Producer.TryEnsurePartitionsInTransaction(
            [batch],
            1,
            enrollmentCompleted.SetResult,
            [],
            []);
        await Assert.That(pending.IsEnrolled).IsFalse();
        await Assert.That(await enrollmentCompleted.Task.WaitAsync(cancellationToken)).IsNull();

        await Assert.That(releasedBeforeRetry).IsFalse();
        await Assert.That(harness.AddPartitionsRequests).IsEqualTo(2);
        await Assert.That(harness.Producer._partitionsInTransaction).Contains(batch.TopicPartition);
        await Assert.That(harness.Producer.TryEnsurePartitionsInTransaction(
            [batch],
            1,
            static _ =>
            {
            },
            [],
            []).IsEnrolled).IsTrue();
    }

    [Test]
    public async Task AddPartitionsToTransactionAsync_BrokerAdvertisingV5_SendsClientVersion3()
    {
        // v4+ is the broker-to-broker verification version: brokers authorize it with
        // CLUSTER_ACTION, so a client principal holding only transactional-ID ACLs is rejected.
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            maxBlockMs: 60_000);

        await harness.Producer.AddPartitionsToTransactionAsync(
            [new TopicPartition("orders", 0)],
            CancellationToken.None);

        await Assert.That(harness.AddPartitionsApiVersion).IsEqualTo((short)3);
    }

    [Test]
    public async Task AddPartitionsToTransactionAsync_TopLevelErrorWithoutResults_FailsEnrollment()
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            maxBlockMs: 60_000);
        harness.AddPartitionsTopLevelError = _ => ErrorCode.ClusterAuthorizationFailed;

        Func<Task> act = async () => await harness.Producer.AddPartitionsToTransactionAsync(
            [new TopicPartition("orders", 0)],
            CancellationToken.None);

        TransactionException? exception = await Assert.That(act).Throws<TransactionException>();
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.ClusterAuthorizationFailed);
        await Assert.That(exception.Message).Contains("test-txn-id");
        await Assert.That(harness.AddPartitionsRequests).IsEqualTo(1);
    }

    [Test]
    public async Task AddPartitionsToTransactionAsync_RetriableTopLevelErrorWithoutResults_Retries()
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            maxBlockMs: 60_000);
        harness.AddPartitionsTopLevelError = requestNumber => requestNumber == 1
            ? ErrorCode.CoordinatorLoadInProgress
            : ErrorCode.None;

        await harness.Producer.AddPartitionsToTransactionAsync(
            [new TopicPartition("orders", 0)],
            CancellationToken.None);

        await Assert.That(harness.AddPartitionsRequests).IsEqualTo(2);
    }

    [Test]
    public async Task AddPartitionsToTransactionAsync_RetriableErrorBesideOperationNotAttempted_Retries()
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            maxBlockMs: 60_000);
        // The coordinator rejects the whole request for one unknown partition and reports the
        // others as not attempted.
        harness.AddPartitionsError = (requestNumber, partition) => requestNumber > 1
            ? ErrorCode.None
            : partition == 1 ? ErrorCode.UnknownTopicOrPartition : ErrorCode.OperationNotAttempted;

        await harness.Producer.AddPartitionsToTransactionAsync(
            [new TopicPartition("orders", 0), new TopicPartition("orders", 1), new TopicPartition("orders", 2)],
            CancellationToken.None);

        await Assert.That(harness.AddPartitionsRequests).IsEqualTo(2);
    }

    [Test]
    public async Task AddPartitionsToTransactionAsync_ReportsRealCauseOverOperationNotAttempted()
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            maxBlockMs: 60_000);
        harness.AddPartitionsError = (_, partition) => partition == 0
            ? ErrorCode.TopicAuthorizationFailed
            : ErrorCode.OperationNotAttempted;

        Func<Task> act = async () => await harness.Producer.AddPartitionsToTransactionAsync(
            [new TopicPartition("orders", 0), new TopicPartition("orders", 1)],
            CancellationToken.None);

        AbortableTransactionException? exception = await Assert.That(act).Throws<AbortableTransactionException>();
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.TopicAuthorizationFailed);
        await Assert.That(exception.Message).Contains("orders-0");
        await Assert.That(harness.AddPartitionsRequests).IsEqualTo(1);
    }

    [Test]
    public async Task AddPartitionsToTransactionAsync_OnlyOperationNotAttempted_IsAbortable()
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            maxBlockMs: 60_000);
        harness.AddPartitionsError = (_, _) => ErrorCode.OperationNotAttempted;

        Func<Task> act = async () => await harness.Producer.AddPartitionsToTransactionAsync(
            [new TopicPartition("orders", 0)],
            CancellationToken.None);

        AbortableTransactionException? exception = await Assert.That(act).Throws<AbortableTransactionException>();
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.OperationNotAttempted);
    }

    // Transport failures (a broker that resets or refuses connections, a DNS miss, a connection
    // retired by pool churn) used to escape every transaction control-plane loop on the first
    // attempt because their catch filters only matched OperationCanceledException.

    [Test]
    [Arguments(TransportFailureKind.ConnectionReset)]
    [Arguments(TransportFailureKind.ConnectionRefused)]
    [Arguments(TransportFailureKind.IoFailure)]
    [Arguments(TransportFailureKind.DnsFailure)]
    [Arguments(TransportFailureKind.SetupTimeout)]
    [Arguments(TransportFailureKind.RetiredConnection)]
    public async Task InitTransactionsAsync_CoordinatorLookupConnectionFailure_RetriesAndSucceeds(
        TransportFailureKind failureKind)
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            connectionFailures: new Queue<Exception>([CreateTransportFailure(failureKind)]),
            maxBlockMs: 60_000);
        harness.Producer._transactionState = TransactionState.Uninitialized;

        await harness.Producer.InitTransactionsAsync();

        await Assert.That(harness.ConnectionAttempts).IsGreaterThanOrEqualTo(2);
        await Assert.That(harness.FindCoordinatorRequests).IsEqualTo(1);
        await Assert.That(harness.InitProducerIdRequests).IsEqualTo(1);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.Ready);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InitTransactionsAsync_CoordinatorLookupSendFailure_RetriesAndSucceeds(bool closedBeforeSend)
    {
        Exception failure = closedBeforeSend
            ? new ConnectionClosedBeforeSendException()
            : new IOException("Connection reset by peer");
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            findCoordinatorFailures: new Queue<Exception>([failure]),
            maxBlockMs: 60_000);
        harness.Producer._transactionState = TransactionState.Uninitialized;

        await harness.Producer.InitTransactionsAsync();

        await Assert.That(harness.FindCoordinatorRequests).IsEqualTo(2);
        await Assert.That(harness.InitProducerIdRequests).IsEqualTo(1);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.Ready);
    }

    [Test]
    public async Task InitTransactionsAsync_InitProducerIdTransportFailure_RediscoversCoordinatorAndRetries()
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            initProducerIdFailures: new Queue<Exception>([new IOException("Connection reset by peer")]),
            maxBlockMs: 60_000);
        harness.Producer._transactionState = TransactionState.Uninitialized;

        await harness.Producer.InitTransactionsAsync();

        await Assert.That(harness.FindCoordinatorRequests).IsEqualTo(2);
        await Assert.That(harness.InitProducerIdRequests).IsEqualTo(2);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.Ready);
    }

    [Test]
    public async Task InitTransactionsAsync_PersistentCoordinatorTransportFailure_TimesOutWithTransportCause(
        CancellationToken cancellationToken)
    {
        var transactionClock = new FakeTransactionClock();
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            findCoordinatorFailures: RepeatedFailures(
                static () => new SocketException((int)SocketError.ConnectionReset)),
            transportFailureAdvanceMs: 20_000,
            transactionClock: transactionClock,
            maxBlockMs: 60_000);
        harness.Producer._transactionState = TransactionState.Uninitialized;

        KafkaTimeoutException? exception = await Assert.That(() => harness.Producer.InitTransactionsAsync(
                cancellationToken).AsTask())
            .Throws<KafkaTimeoutException>();

        await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Transaction);
        await Assert.That(exception.InnerException).IsTypeOf<SocketException>();
        await Assert.That(harness.FindCoordinatorRequests).IsEqualTo(3);
        await Assert.That(harness.InitProducerIdRequests).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InitTransactionsAsync_TemporaryCredentialServiceFailure_Retries(bool awsCredentials)
    {
        AuthenticationException failure = awsCredentials
            ? AuthenticationException.FromTemporaryAwsCredentialsFailure("status 503", new HttpRequestException("status 503"))
            : AuthenticationException.FromTemporaryTokenEndpointFailure("status ServiceUnavailable");
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            connectionFailures: new Queue<Exception>([failure]),
            maxBlockMs: 60_000);
        harness.Producer._transactionState = TransactionState.Uninitialized;

        await harness.Producer.InitTransactionsAsync();

        await Assert.That(harness.ConnectionAttempts).IsGreaterThan(1);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.Ready);
    }

    [Test]
    public async Task InitTransactionsAsync_TlsHandshakeFailure_PropagatesWithoutRetry()
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            connectionFailures: new Queue<Exception>([new AuthenticationException("TLS handshake failed")]),
            maxBlockMs: 60_000);
        harness.Producer._transactionState = TransactionState.Uninitialized;

        await Assert.That(() => harness.Producer.InitTransactionsAsync().AsTask())
            .Throws<AuthenticationException>();

        await Assert.That(harness.ConnectionAttempts).IsEqualTo(1);
        await Assert.That(harness.FindCoordinatorRequests).IsEqualTo(0);
    }

    [Test]
    public async Task AddPartitionsToTransactionAsync_TransportFailure_RediscoversCoordinatorAndRetries()
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            addPartitionsFailures: new Queue<Exception>([new SocketException((int)SocketError.ConnectionReset)]),
            maxBlockMs: 60_000);

        await harness.Producer.AddPartitionsToTransactionAsync(
            [new TopicPartition("orders", 0)],
            CancellationToken.None);

        await Assert.That(harness.AddPartitionsRequests).IsEqualTo(2);
        await Assert.That(harness.FindCoordinatorRequests).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task EndTransactionAsync_TransportFailure_RediscoversCoordinatorAndRetries(bool failsAfterWrite)
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            endTxnFailures: new Queue<Exception>([new IOException("Connection reset by peer")]),
            endTxnFailsAfterWrite: failsAfterWrite,
            maxBlockMs: 60_000);

        await harness.Producer.EndTransactionAsync(committed: true, CancellationToken.None);

        await Assert.That(harness.EndTxnRequests).IsEqualTo(2);
        await Assert.That(harness.FindCoordinatorRequests).IsEqualTo(1);
    }

    [Test]
    public async Task CommitAsync_PersistentTransportFailureAfterWrite_PreservesFatalState(
        CancellationToken cancellationToken)
    {
        // The EndTxn request was written before the connection dropped, so whether the broker
        // committed is unknown. Once the budget is exhausted the producer must not return to
        // Ready and let a new transaction start under a possibly bumped epoch.
        var transactionClock = new FakeTransactionClock();
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            endTxnFailures: RepeatedFailures(static () => new IOException("Connection reset by peer")),
            endTxnFailsAfterWrite: true,
            transportFailureAdvanceMs: 30_000,
            transactionClock: transactionClock,
            maxBlockMs: 60_000);
        harness.Producer._transactionState = TransactionState.InTransaction;
        await using var transaction = new Transaction<string, string>(harness.Producer);

        KafkaTimeoutException? exception = await Assert.That(() => transaction.CommitAsync(cancellationToken).AsTask())
            .Throws<KafkaTimeoutException>();

        await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Transaction);
        await Assert.That(exception.InnerException).IsTypeOf<IOException>();
        await Assert.That(harness.EndTxnRequests).IsEqualTo(2);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.FatalError);
        await Assert.That(harness.Producer._lastTransactionError).IsEqualTo(ErrorCode.RequestTimedOut);
        await Assert.That(() => harness.Producer.BeginTransaction()).Throws<FatalTransactionException>();
    }

    [Test]
    public async Task CommitAsync_PersistentTransportFailureBeforeWrite_PreservesAbortableState(
        CancellationToken cancellationToken)
    {
        var transactionClock = new FakeTransactionClock();
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            endTxnFailures: RepeatedFailures(
                static () => new SocketException((int)SocketError.ConnectionRefused)),
            transportFailureAdvanceMs: 30_000,
            transactionClock: transactionClock,
            maxBlockMs: 60_000);
        harness.Producer._transactionState = TransactionState.InTransaction;
        await using var transaction = new Transaction<string, string>(harness.Producer);

        KafkaTimeoutException? exception = await Assert.That(() => transaction.CommitAsync(cancellationToken).AsTask())
            .Throws<KafkaTimeoutException>();

        await Assert.That(exception!.InnerException).IsTypeOf<SocketException>();
        await Assert.That(harness.EndTxnRequests).IsEqualTo(2);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.AbortableError);
        await Assert.That(() => harness.Producer.BeginTransaction()).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task CommitAsync_InAbortableErrorState_ThrowsWithoutEndTxn_AndAbortRecovers(
        CancellationToken cancellationToken)
    {
        // Records that failed (enrollment, produce error) are not part of the transaction. A
        // caller that ignored those failures must not be able to commit the rest.
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9);
        harness.Producer._transactionState = TransactionState.AbortableError;
        harness.Producer._lastTransactionError = ErrorCode.NetworkException;
        await using var transaction = new Transaction<string, string>(harness.Producer);

        AbortableTransactionException? exception = await Assert.That(() => transaction.CommitAsync(cancellationToken).AsTask())
            .Throws<AbortableTransactionException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.NetworkException);
        await Assert.That(harness.EndTxnRequests).IsEqualTo(0);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.AbortableError);

        await transaction.AbortAsync(cancellationToken);

        await Assert.That(harness.EndTxnRequests).IsEqualTo(1);
        await Assert.That(harness.CapturedRequest.Committed).IsFalse();
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.Ready);
    }

    [Test]
    public async Task PrepareAsync_InAbortableErrorState_ThrowsAbortableTransactionException(
        CancellationToken cancellationToken)
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9);
        harness.Producer._transactionState = TransactionState.AbortableError;
        harness.Producer._lastTransactionError = ErrorCode.NetworkException;
        var transaction = new Transaction<string, string>(harness.Producer);

        await Assert.That(() => transaction.PrepareAsync(cancellationToken).AsTask())
            .Throws<AbortableTransactionException>();

        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.AbortableError);
        harness.Producer._transactionState = TransactionState.Ready;
    }

    [Test]
    public async Task CommitAsync_EnrollmentFailedDuringCommitFlush_ThrowsWithoutEndTxn(
        CancellationToken cancellationToken)
    {
        // An unawaited produce can still be enrolling its partition when CommitAsync starts.
        // If that enrollment fails while the commit flushes, the partition's batches are failed
        // and EndTxn(commit) would commit the transaction without them.
        ValueTask AddPartitions(IReadOnlyList<TopicPartition> partitions, CancellationToken token)
        {
            return ValueTask.FromException(new AuthenticationException("Invalid credentials."));
        }

        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            transactionFeatureVersion: 1,
            enableTwoPhaseCommit: false,
            addPartitionsToTransaction: AddPartitions);
        harness.Producer._transactionState = TransactionState.CommittingTransaction;
        ReadyBatch batch = CreateEnrollmentBatch("topic-a", 0);
        var enrollmentCompleted = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        TransactionPartitionEnrollmentResult pending = harness.Producer.TryEnsurePartitionsInTransaction(
            [batch],
            1,
            enrollmentCompleted.SetResult,
            [],
            []);
        await Assert.That(pending.IsEnrolled).IsFalse();
        await enrollmentCompleted.Task.WaitAsync(cancellationToken);

        AbortableTransactionException? exception = await Assert.That(
                () => harness.Producer.CommitTransactionAsync(null, cancellationToken).AsTask())
            .Throws<AbortableTransactionException>();

        await Assert.That(exception!.InnerException).IsTypeOf<AuthenticationException>();
        await Assert.That(harness.EndTxnRequests).IsEqualTo(0);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.AbortableError);
        harness.Producer._transactionState = TransactionState.Ready;
    }

    [Test]
    public async Task CommitAsync_RetriableResponseAfterUnansweredWrite_BudgetExpiry_PreservesFatalState(
        CancellationToken cancellationToken)
    {
        // Attempt 1 is written and the connection drops: the coordinator may have committed.
        // Attempt 2 is answered with a retriable code, which says nothing about attempt 1, so
        // an exhausted budget must still report the ambiguous outcome as fatal.
        var transactionClock = new FakeTransactionClock();
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            endTxnFailures: new Queue<Exception>([new IOException("Connection reset by peer")]),
            endTxnFailsAfterWrite: true,
            endTxnRetriableFailuresBeforeSuccess: 64,
            transportFailureAdvanceMs: 30_000,
            endTxnAdvanceMs: 30_000,
            transactionClock: transactionClock,
            maxBlockMs: 60_000);
        harness.Producer._transactionState = TransactionState.InTransaction;
        await using var transaction = new Transaction<string, string>(harness.Producer);

        KafkaTimeoutException? exception = await Assert.That(() => transaction.CommitAsync(cancellationToken).AsTask())
            .Throws<KafkaTimeoutException>();

        await Assert.That(exception!.InnerException).IsTypeOf<IOException>();
        await Assert.That(harness.EndTxnRequests).IsEqualTo(2);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.FatalError);
        await Assert.That(() => harness.Producer.BeginTransaction()).Throws<FatalTransactionException>();
    }

    [Test]
    public async Task CommitAsync_RetriableResponseWithoutUnansweredWrite_BudgetExpiry_StaysAbortable(
        CancellationToken cancellationToken)
    {
        // Control for the test above: every attempt was answered, so nothing is ambiguous.
        var transactionClock = new FakeTransactionClock();
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            endTxnRetriableFailuresBeforeSuccess: 64,
            endTxnAdvanceMs: 30_000,
            transactionClock: transactionClock,
            maxBlockMs: 60_000);
        harness.Producer._transactionState = TransactionState.InTransaction;
        await using var transaction = new Transaction<string, string>(harness.Producer);

        await Assert.That(() => transaction.CommitAsync(cancellationToken).AsTask())
            .Throws<KafkaTimeoutException>();

        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.AbortableError);
    }

    [Test]
    public async Task ReinitializeProducerIdAsync_RetriableResponseAfterUnansweredWrite_BudgetExpiry_PreservesFatalState(
        CancellationToken cancellationToken)
    {
        var transactionClock = new FakeTransactionClock();
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            initProducerIdFailures: new Queue<Exception>([new IOException("Connection reset by peer")]),
            initProducerIdFailsAfterWrite: true,
            initProducerIdRetriableFailuresBeforeSuccess: 64,
            transportFailureAdvanceMs: 30_000,
            initProducerIdAdvanceMs: 30_000,
            transactionClock: transactionClock,
            maxBlockMs: 60_000);
        harness.Producer._transactionState = TransactionState.Ready;

        await Assert.That(() => harness.Producer.ReinitializeProducerIdAsync(cancellationToken).AsTask())
            .Throws<KafkaTimeoutException>();

        await Assert.That(harness.InitProducerIdRequests).IsEqualTo(2);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.FatalError);
    }

    [Test]
    public async Task CommitAsync_UnansweredWriteThenRediscoveryFailure_PreservesFatalState(
        CancellationToken cancellationToken)
    {
        // The exit is neither a timeout nor a cancellation: re-discovery after the dropped
        // EndTxn answers with a non-retriable error. The written request is still unanswered,
        // so the producer must not return to Ready.
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            endTxnFailures: new Queue<Exception>([new IOException("Connection reset by peer")]),
            endTxnFailsAfterWrite: true,
            findCoordinatorError: ErrorCode.TransactionalIdAuthorizationFailed,
            maxBlockMs: 60_000);
        harness.Producer._transactionState = TransactionState.InTransaction;
        await using var transaction = new Transaction<string, string>(harness.Producer);

        TransactionException? exception = await Assert.That(() => transaction.CommitAsync(cancellationToken).AsTask())
            .Throws<TransactionException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.TransactionalIdAuthorizationFailed);
        await Assert.That(harness.EndTxnRequests).IsEqualTo(1);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.FatalError);
        await Assert.That(() => harness.Producer.BeginTransaction()).Throws<FatalTransactionException>();
    }

    [Test]
    public async Task CommitAsync_TransportFailureAfterBudgetTokenFired_TimesOutWithTransportCause(
        CancellationToken cancellationToken)
    {
        // The budget runs out on its cancellation token (real time), not on the fake clock: the
        // socket reports its failure after the token fired. The caller must still see the
        // timeout with the transport cause, not a raw SocketException.
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            endTxnFailsAfterCancellation: true,
            maxBlockMs: 300);
        harness.Producer._transactionState = TransactionState.InTransaction;
        await using var transaction = new Transaction<string, string>(harness.Producer);

        KafkaTimeoutException? exception = await Assert.That(() => transaction.CommitAsync(cancellationToken).AsTask())
            .Throws<KafkaTimeoutException>();

        await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Transaction);
        await Assert.That(exception.InnerException).IsTypeOf<SocketException>();
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.AbortableError);
    }

    [Test]
    public async Task InitTransactionsAsync_TransportFailureAfterBudgetTokenFired_TimesOutWithTransportCause(
        CancellationToken cancellationToken)
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            findCoordinatorFailsAfterCancellation: true,
            maxBlockMs: 300);
        harness.Producer._transactionState = TransactionState.Uninitialized;

        KafkaTimeoutException? exception = await Assert.That(() => harness.Producer.InitTransactionsAsync(cancellationToken).AsTask())
            .Throws<KafkaTimeoutException>();

        await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Transaction);
        await Assert.That(exception.InnerException).IsTypeOf<SocketException>();
    }

    [Test]
    public async Task CommitAsync_TransportFailureAfterCallerCancellation_ThrowsOperationCanceled(
        CancellationToken cancellationToken)
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            endTxnFailsAfterCancellation: true,
            maxBlockMs: 60_000);
        harness.Producer._transactionState = TransactionState.InTransaction;
        // Not disposed: the best-effort abort would wait out the whole budget on the same fake.
        var transaction = new Transaction<string, string>(harness.Producer);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        Task commit = transaction.CommitAsync(caller.Token).AsTask();
        await harness.EndTxnStarted.WaitAsync(cancellationToken);
        caller.Cancel();

        await Assert.That(() => commit).Throws<OperationCanceledException>();
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.AbortableError);
        harness.Producer._transactionState = TransactionState.Ready;
    }

    [Test]
    public async Task InitTransactionsAsync_SecondCoordinatorLookup_DoesNotRestartAtTheDeadBroker(
        CancellationToken cancellationToken)
    {
        // Every re-discovery used to restart the rotation at the first known broker, so a
        // black-holed first broker cost each retry of every operation a connection setup.
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            brokerCount: 3,
            maxBlockMs: 60_000);
        IReadOnlyList<BrokerNode> brokers = harness.Brokers;
        int deadBrokerId = brokers[0].NodeId;
        harness.KillBroker(deadBrokerId);
        harness.CoordinatorNodeId = brokers[1].NodeId;
        harness.Producer._transactionState = TransactionState.Uninitialized;

        await harness.Producer.InitTransactionsAsync(cancellationToken);
        await Assert.That(harness.ConnectionAttemptsTo(deadBrokerId)).IsEqualTo(1);

        await harness.Producer.InitTransactionsAsync(cancellationToken);

        await Assert.That(harness.ConnectionAttemptsTo(deadBrokerId)).IsEqualTo(1);
        await Assert.That(harness.FindCoordinatorRequests).IsEqualTo(2);
    }

    [Test]
    public async Task DisposeAsync_WhileCommitIsRetrying_EndsTheCommitPromptly(
        CancellationToken cancellationToken)
    {
        // The retry budget is a minute; disposal must not leave CommitAsync retrying against
        // a producer that is gone for the rest of it.
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            endTxnFailures: RepeatedFailures(
                static () => new SocketException((int)SocketError.ConnectionRefused)),
            retryBackoffMs: 200,
            maxBlockMs: 60_000);
        harness.Producer._transactionState = TransactionState.InTransaction;
        var transaction = new Transaction<string, string>(harness.Producer);

        Task commit = transaction.CommitAsync(cancellationToken).AsTask();
        await harness.EndTxnStarted.WaitAsync(cancellationToken);
        await harness.Producer.DisposeAsync();

        // Still retrying, the commit would only end when the budget expires, as a timeout.
        Exception? exception = await Assert.That(() => commit).Throws<Exception>();
        await Assert.That(exception).IsNotTypeOf<KafkaTimeoutException>();
    }

    [Test]
    public async Task DisposeAsync_WhenAbortFailsUnexpectedly_KeepsTransactionAbortableWithoutThrowing()
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 42,
            currentProducerEpoch: 5,
            endTxnFailures: new Queue<Exception>([new InvalidOperationException("unexpected abort failure")]));
        harness.Producer._transactionState = TransactionState.InTransaction;
        var transaction = new Transaction<string, string>(harness.Producer);

        await transaction.DisposeAsync();

        await Assert.That(harness.EndTxnRequests).IsEqualTo(1);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.AbortableError);
        await Assert.That(() => harness.Producer.BeginTransaction()).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task AbortAsync_TV1ProducerIdReinitializationTimeout_PreservesFatalState(
        CancellationToken cancellationToken)
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            transactionFeatureVersion: 1,
            enableTwoPhaseCommit: false,
            initProducerIdWaitsForCancellation: true,
            maxBlockMs: 1000);
        harness.Producer._transactionState = TransactionState.InTransaction;
        await using var transaction = new Transaction<string, string>(harness.Producer);

        KafkaTimeoutException? exception = await Assert.That(() => transaction.AbortAsync(cancellationToken).AsTask())
            .Throws<KafkaTimeoutException>();

        await Assert.That(exception!.IsFatal).IsTrue();
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.FatalError);
        await Assert.That(() => harness.Producer.BeginTransaction()).Throws<FatalTransactionException>();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task EndTransactionAsync_InFlightDeadline_PreservesFatalState(
        bool committed,
        CancellationToken cancellationToken)
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            endTxnWaitsForCancellation: true,
            maxBlockMs: 1000);
        harness.Producer._transactionState = TransactionState.InTransaction;
        await using var transaction = new Transaction<string, string>(harness.Producer);

        KafkaTimeoutException? exception = committed
            ? await Assert.That(() => transaction.CommitAsync(cancellationToken).AsTask())
                .Throws<KafkaTimeoutException>()
            : await Assert.That(() => transaction.AbortAsync(cancellationToken).AsTask())
                .Throws<KafkaTimeoutException>();

        await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Transaction);
        await Assert.That(exception.Configured).IsEqualTo(TimeSpan.FromMilliseconds(1000));
        await Assert.That(exception.IsFatal).IsTrue();
        await Assert.That(harness.EndTxnRequests).IsEqualTo(1);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.FatalError);
        await Assert.That(() => harness.Producer.BeginTransaction()).Throws<FatalTransactionException>();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task EndTransactionAsync_CallerCancellationInFlight_PreservesFatalState(
        bool committed,
        CancellationToken cancellationToken)
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            endTxnWaitsForCancellation: true,
            maxBlockMs: 60_000);
        harness.Producer._transactionState = TransactionState.InTransaction;
        await using var transaction = new Transaction<string, string>(harness.Producer);
        using var callerCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task completionTask = committed
            ? transaction.CommitAsync(callerCancellation.Token).AsTask()
            : transaction.AbortAsync(callerCancellation.Token).AsTask();

        await harness.EndTxnStarted.WaitAsync(cancellationToken);
        callerCancellation.Cancel();

        await Assert.That(() => completionTask).Throws<OperationCanceledException>();
        await Assert.That(harness.EndTxnRequests).IsEqualTo(1);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.FatalError);
        await Assert.That(() => harness.Producer.BeginTransaction()).Throws<FatalTransactionException>();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task EndTransactionAsync_CancellationBeforeWrite_PreservesAbortableState(
        bool committed,
        CancellationToken cancellationToken)
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            endTxnWaitsBeforeWriteForCancellation: true,
            maxBlockMs: 60_000);
        harness.Producer._transactionState = TransactionState.InTransaction;
        var transaction = new Transaction<string, string>(harness.Producer);
        using var callerCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task completionTask = committed
            ? transaction.CommitAsync(callerCancellation.Token).AsTask()
            : transaction.AbortAsync(callerCancellation.Token).AsTask();

        await harness.EndTxnStarted.WaitAsync(cancellationToken);
        callerCancellation.Cancel();

        await Assert.That(() => completionTask).Throws<OperationCanceledException>();
        await Assert.That(harness.EndTxnRequests).IsEqualTo(1);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.AbortableError);
        await Assert.That(() => harness.Producer.BeginTransaction()).Throws<InvalidOperationException>();

        harness.Producer._transactionState = TransactionState.Ready;
        await transaction.DisposeAsync();
    }

    [Test]
    public async Task AbortAsync_TV1CallerCancellationAfterEndTxn_PreservesFatalState(
        CancellationToken cancellationToken)
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            PreparedTransactionState.Empty,
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            transactionFeatureVersion: 1,
            enableTwoPhaseCommit: false,
            initProducerIdWaitsForCancellation: true,
            maxBlockMs: 60_000);
        harness.Producer._transactionState = TransactionState.InTransaction;
        await using var transaction = new Transaction<string, string>(harness.Producer);
        using var callerCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task abortTask = transaction.AbortAsync(callerCancellation.Token).AsTask();

        await harness.InitProducerIdStarted.WaitAsync(cancellationToken);
        callerCancellation.Cancel();

        await Assert.That(() => abortTask).Throws<OperationCanceledException>();
        await Assert.That(harness.EndTxnRequests).IsEqualTo(1);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.FatalError);
        await Assert.That(() => harness.Producer.BeginTransaction()).Throws<FatalTransactionException>();
    }

    [Test]
    public async Task CompletePreparedTransactionAsync_Abort_UsesPreparedTransactionProducerIdentity()
    {
        var preparedState = new PreparedTransactionState(1001, 4);
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            preparedState,
            currentProducerId: 2002,
            currentProducerEpoch: 9);

        await harness.Producer.CompletePreparedTransactionAsync(preparedState, committed: false);

        EndTxnRequest request = harness.CapturedRequest;
        await Assert.That(request.ProducerId).IsEqualTo(preparedState.ProducerId);
        await Assert.That(request.ProducerEpoch).IsEqualTo(preparedState.ProducerEpoch);
        await Assert.That(request.Committed).IsFalse();
        await Assert.That(GetInstanceField<long>(harness.Producer, "_producerId")).IsEqualTo(2002);
        await Assert.That(GetInstanceField<short>(harness.Producer, "_producerEpoch")).IsEqualTo((short)9);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.Ready);
        await Assert.That(harness.Producer._preparedTransactionState).IsEqualTo(PreparedTransactionState.Empty);
    }

    [Test]
    public async Task CompletePreparedTransactionAsync_MismatchedState_ThrowsTransactionException()
    {
        var preparedState = new PreparedTransactionState(1001, 4);
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            preparedState,
            currentProducerId: 2002,
            currentProducerEpoch: 9);

        await Assert.That(async () =>
        {
            await harness.Producer.CompletePreparedTransactionAsync(
                new PreparedTransactionState(9999, 1),
                committed: false);
        }).Throws<TransactionException>();

        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.PreparedTransaction);
        await Assert.That(harness.Producer._preparedTransactionState).IsEqualTo(preparedState);
    }

    /// <summary>
    /// Builds a harness whose producer is Ready, then prepares transaction A through its own handle
    /// and completes it through the producer (issue #3830). The returned handle never committed or
    /// aborted itself, so only its ownership marks it as completed.
    /// </summary>
    private static async Task<(PreparedCompletionHarness Harness, ITransaction<string, string> Completed)>
        CompleteThroughProducerAsync()
    {
        var preparedState = new PreparedTransactionState(42, 5);
        PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            preparedState,
            currentProducerId: preparedState.ProducerId,
            currentProducerEpoch: preparedState.ProducerEpoch);
        harness.Producer._preparedTransactionState = PreparedTransactionState.Empty;
        harness.Producer._transactionState = TransactionState.Ready;

        ITransaction<string, string> completed = harness.Producer.BeginTransaction();
        harness.Producer._transactionHasNoBrokerState = false; // As if a record had been sent.
        PreparedTransactionState prepared = await completed.PrepareAsync();
        await harness.Producer.CompletePreparedTransactionAsync(prepared, committed: true);
        await Assert.That(harness.EndTxnRequests).IsEqualTo(1);
        return (harness, completed);
    }

    [Test]
    public async Task CompletedThroughProducer_StaleHandle_CannotTouchTheNextTransaction()
    {
        (PreparedCompletionHarness harness, ITransaction<string, string> completed) = await CompleteThroughProducerAsync();
        await using PreparedCompletionHarness _ = harness;
        await using ITransaction<string, string> next = harness.Producer.BeginTransaction();
        harness.Producer._transactionHasNoBrokerState = false; // As if a record had been sent.
        int findCoordinatorRequests = harness.FindCoordinatorRequests;

        await Assert.That(() => completed.CommitAsync().AsTask()).Throws<InvalidOperationException>();
        await Assert.That(() => completed.AbortAsync().AsTask()).Throws<InvalidOperationException>();
        await Assert.That(() => completed.PrepareAsync().AsTask()).Throws<InvalidOperationException>();
        await Assert.That(() => completed.SendOffsetsToTransactionAsync(
                [new TopicPartitionOffset("orders", 0, 10)],
                "group-1").AsTask())
            .Throws<InvalidOperationException>();
        await Assert.That(() => completed.SendOffsetsToTransactionAsync(
                [new TopicPartitionOffset("orders", 0, 10)],
                new Dekaf.Consumer.ConsumerGroupMetadata { GroupId = "group-1", GenerationId = 1, MemberId = "member-1" }).AsTask())
            .Throws<InvalidOperationException>();
        await completed.DisposeAsync();

        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.InTransaction);
        await Assert.That(harness.EndTxnRequests).IsEqualTo(1);
        await Assert.That(harness.FindCoordinatorRequests).IsEqualTo(findCoordinatorRequests);

        await next.CommitAsync();

        await Assert.That(harness.EndTxnRequests).IsEqualTo(2);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.Ready);
    }

    [Test]
    public async Task CompletedThroughProducer_DeferredDisposal_LeavesTheNextTransactionOpen()
    {
        var preparedState = new PreparedTransactionState(42, 5);
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            preparedState,
            currentProducerId: preparedState.ProducerId,
            currentProducerEpoch: preparedState.ProducerEpoch);
        harness.Producer._preparedTransactionState = PreparedTransactionState.Empty;
        harness.Producer._transactionState = TransactionState.Ready;
        ITransaction<string, string> next;

        await using (ITransaction<string, string> first = harness.Producer.BeginTransaction())
        {
            harness.Producer._transactionHasNoBrokerState = false; // As if a record had been sent.
            PreparedTransactionState prepared = await first.PrepareAsync();
            await harness.Producer.CompletePreparedTransactionAsync(prepared, committed: true);
            next = harness.Producer.BeginTransaction();
            harness.Producer._transactionHasNoBrokerState = false; // As if a record had been sent.
        }

        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.InTransaction);
        await Assert.That(harness.EndTxnRequests).IsEqualTo(1);

        await next.CommitAsync();

        await Assert.That(harness.EndTxnRequests).IsEqualTo(2);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.Ready);
    }

    [Test]
    public async Task CompletedThroughProducer_StaleHandleBeforeNextTransaction_CannotEndOrPrepare()
    {
        (PreparedCompletionHarness harness, ITransaction<string, string> completed) = await CompleteThroughProducerAsync();
        await using PreparedCompletionHarness _ = harness;

        await Assert.That(() => completed.CommitAsync().AsTask()).Throws<InvalidOperationException>();
        await Assert.That(() => completed.AbortAsync().AsTask()).Throws<InvalidOperationException>();
        await Assert.That(() => completed.PrepareAsync().AsTask()).Throws<InvalidOperationException>();
        await completed.DisposeAsync();

        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.Ready);
        await Assert.That(harness.EndTxnRequests).IsEqualTo(1);
    }

    [Test]
    public async Task CompletedThroughProducer_FailedBeforeCoordinator_HandleCanStillAbort()
    {
        var preparedState = new PreparedTransactionState(42, 5);
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            preparedState,
            currentProducerId: preparedState.ProducerId,
            currentProducerEpoch: preparedState.ProducerEpoch);
        harness.Producer._preparedTransactionState = PreparedTransactionState.Empty;
        harness.Producer._transactionState = TransactionState.Ready;

        await using ITransaction<string, string> transaction = harness.Producer.BeginTransaction();
        harness.Producer._transactionHasNoBrokerState = false; // As if a record had been sent.
        PreparedTransactionState prepared = await transaction.PrepareAsync();
        await Assert.That(() => harness.Producer.CompletePreparedTransactionAsync(
                prepared,
                committed: true,
                new CancellationToken(canceled: true)).AsTask())
            .Throws<OperationCanceledException>();
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.AbortableError);

        await transaction.AbortAsync();

        await Assert.That(harness.EndTxnRequests).IsEqualTo(1);
        await Assert.That(harness.CapturedRequest.Committed).IsFalse();
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.Ready);
    }

    [Test]
    public async Task CompletedThroughProducer_FailedBeforeCoordinator_HandleDisposalAborts()
    {
        var preparedState = new PreparedTransactionState(42, 5);
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            preparedState,
            currentProducerId: preparedState.ProducerId,
            currentProducerEpoch: preparedState.ProducerEpoch);
        harness.Producer._preparedTransactionState = PreparedTransactionState.Empty;
        harness.Producer._transactionState = TransactionState.Ready;

        await using (ITransaction<string, string> transaction = harness.Producer.BeginTransaction())
        {
            harness.Producer._transactionHasNoBrokerState = false; // As if a record had been sent.
            PreparedTransactionState prepared = await transaction.PrepareAsync();
            await Assert.That(() => harness.Producer.CompletePreparedTransactionAsync(
                    prepared,
                    committed: true,
                    new CancellationToken(canceled: true)).AsTask())
                .Throws<OperationCanceledException>();
        }

        await Assert.That(harness.EndTxnRequests).IsEqualTo(1);
        await Assert.That(harness.CapturedRequest.Committed).IsFalse();
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.Ready);
    }

    /// <summary>
    /// The coordinator answers InvalidTxnState for a transaction that no partition or offsets
    /// joined, so the producer must not send EndTxn (or the TV1 epoch refresh) for one (#4663).
    /// </summary>
    [Test]
    [Arguments((short)1, true)]
    [Arguments((short)1, false)]
    [Arguments((short)2, true)]
    [Arguments((short)2, false)]
    public async Task EmptyTransaction_CompletesWithoutCoordinatorRequests(short transactionVersion, bool committed)
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            new PreparedTransactionState(42, 5),
            currentProducerId: 42,
            currentProducerEpoch: 5,
            endTxnError: ErrorCode.InvalidTxnState,
            transactionFeatureVersion: transactionVersion,
            enableTwoPhaseCommit: false);
        harness.Producer._transactionState = TransactionState.Ready;

        for (int i = 0; i < 2; i++)
        {
            await using ITransaction<string, string> transaction = harness.Producer.BeginTransaction();
            // No offsets is nothing to enroll either.
            await transaction.SendOffsetsToTransactionAsync([], "group-1");
            await (committed ? transaction.CommitAsync() : transaction.AbortAsync());

            await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.Ready);
        }

        await Assert.That(harness.EndTxnRequests).IsEqualTo(0);
        await Assert.That(harness.InitProducerIdRequests).IsEqualTo(0);
        await Assert.That(harness.FindCoordinatorRequests).IsEqualTo(0);
    }

    /// <summary>
    /// A saved prepared state is only the producer ID and epoch. Completing an empty prepared
    /// transaction must change that identity, or its state would equal the next transaction's and a
    /// replayed decision would end that one. The coordinator refuses a commit without a transaction,
    /// so the request is always an abort.
    /// </summary>
    [Test]
    [Arguments(true, true)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(false, false)]
    public async Task EmptyPreparedTransaction_StaleStateDoesNotMatchTheNextTransaction(bool committed, bool throughHandle)
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            new PreparedTransactionState(42, 5),
            currentProducerId: 42,
            currentProducerEpoch: 5);
        KafkaProducer<string, string> producer = harness.Producer;
        producer._preparedTransactionState = PreparedTransactionState.Empty;
        producer._transactionState = TransactionState.Ready;

        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        PreparedTransactionState stale = await transaction.PrepareAsync();
        if (throughHandle)
        {
            await (committed ? transaction.CommitAsync() : transaction.AbortAsync());
        }
        else
        {
            await producer.CompletePreparedTransactionAsync(stale, committed);
        }

        await Assert.That(harness.EndTxnRequests).IsEqualTo(1);
        await Assert.That(harness.CapturedRequest.Committed).IsFalse();
        await Assert.That(producer._transactionState).IsEqualTo(TransactionState.Ready);

        await using ITransaction<string, string> next = producer.BeginTransaction();
        PreparedTransactionState prepared = await next.PrepareAsync();
        await Assert.That(prepared).IsNotEqualTo(stale);
        await Assert.That(() => producer.CompletePreparedTransactionAsync(stale, committed: true).AsTask())
            .Throws<TransactionException>();
        await Assert.That(harness.EndTxnRequests).IsEqualTo(1);
        await Assert.That(producer._transactionState).IsEqualTo(TransactionState.PreparedTransaction);
    }

    /// <summary>
    /// A completion cancelled before its EndTxn was written leaves the transaction abortable. The abort
    /// that follows must still change the identity the caller saved.
    /// </summary>
    [Test]
    [Arguments(true, true)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(false, false)]
    public async Task EmptyPreparedTransaction_AbortAfterCancelledCompletion_ChangesTheIdentity(
        bool committed,
        bool throughHandle)
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            new PreparedTransactionState(42, 5),
            currentProducerId: 42,
            currentProducerEpoch: 5);
        KafkaProducer<string, string> producer = harness.Producer;
        producer._preparedTransactionState = PreparedTransactionState.Empty;
        producer._transactionState = TransactionState.Ready;
        var cancelled = new CancellationToken(canceled: true);

        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        PreparedTransactionState stale = await transaction.PrepareAsync();
        await Assert.That(() => (throughHandle
                ? committed ? transaction.CommitAsync(cancelled) : transaction.AbortAsync(cancelled)
                : producer.CompletePreparedTransactionAsync(stale, committed, cancelled)).AsTask())
            .Throws<OperationCanceledException>();
        await Assert.That(harness.EndTxnRequests).IsEqualTo(0);
        await Assert.That(producer._transactionState).IsEqualTo(TransactionState.AbortableError);

        await transaction.AbortAsync();
        await Assert.That(harness.EndTxnRequests).IsEqualTo(1);
        await Assert.That(harness.CapturedRequest.Committed).IsFalse();

        await using ITransaction<string, string> next = producer.BeginTransaction();
        await Assert.That(await next.PrepareAsync()).IsNotEqualTo(stale);
    }

    /// <summary>
    /// A produce can pass its state check, stall, and record its attempt after another thread ended
    /// its transaction and began the next. It must neither mark the next transaction nor erase its mark.
    /// </summary>
    [Test]
    public async Task CommitAsync_WorkAttemptedInAnEarlierTransaction_DoesNotCount()
    {
        var leader = new TestKafkaConnection { BrokerId = 2, Port = 9093 };
        await using PreparedCompletionHarness harness = BuildAbortDrainHarness(leader);
        KafkaProducer<string, string> producer = harness.Producer;

        ITransaction<string, string> first = producer.BeginTransaction();
        int staleGeneration = producer.RecordAccumulator.TransactionalAppendGeneration;
        await first.AbortAsync();

        ITransaction<string, string> empty = producer.BeginTransaction();
        producer.MarkTransactionWorkAttempted(staleGeneration);
        await empty.CommitAsync();

        ITransaction<string, string> failed = producer.BeginTransaction();
        await Assert.That(() => failed.ProduceAsync(
                AbortDrainTopic, "key", "value", new CancellationToken(canceled: true)).AsTask())
            .Throws<OperationCanceledException>();
        producer.MarkTransactionWorkAttempted(staleGeneration);
        await Assert.That(() => failed.CommitAsync().AsTask()).Throws<AbortableTransactionException>();
    }

    /// <summary>
    /// A record rejected for an empty topic was attempted and lost, so the transaction is not empty:
    /// committing it must fail like any other produce that failed before it was sent (#4819).
    /// </summary>
    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    [Arguments(4)]
    [Arguments(5)]
    [Arguments(6)]
    [Arguments(7)]
    [Arguments(8)]
    public async Task CommitAsync_AfterProduceRejectedForEmptyTopic_Throws(int entryPoint)
    {
        var leader = new TestKafkaConnection { BrokerId = 2, Port = 9093 };
        await using PreparedCompletionHarness harness = BuildAbortDrainHarness(leader);
        KafkaProducer<string, string> producer = harness.Producer;
        IProducerFastPath<string, string> fastPath = producer;
        var message = new ProducerMessage<string, string> { Topic = "", Key = "key", Value = "value" };

        ITransaction<string, string> transaction = producer.BeginTransaction();
        Func<Task> produce = entryPoint switch
        {
            0 => () => transaction.ProduceAsync("", "key", "value").AsTask(),
            1 => () => transaction.ProduceAsync(message).AsTask(),
            2 => () => producer.ProduceAsync("", "key", "value").AsTask(),
            3 => () => producer.ProduceAsync(message).AsTask(),
            4 => () => producer.FireAsync("", "key", "value").AsTask(),
            5 => () => producer.FireAsync(message).AsTask(),
            6 => () => producer.FireAsync(message, IgnoreDelivery).AsTask(),
            7 => async () => await producer.ProduceAllAsync("", [("key", "value")]),
            _ => async () => await fastPath.ProduceAllAsync(
                "", [new TopicProducerMessage<string, string> { Key = "key", Value = "value" }], CancellationToken.None),
        };

        await Assert.That(produce).Throws<ArgumentException>();
        await Assert.That(() => transaction.CommitAsync().AsTask()).Throws<AbortableTransactionException>();
        await Assert.That(harness.EndTxnRequests).IsEqualTo(0);

        static void IgnoreDelivery(RecordMetadata metadata, Exception? exception)
        {
        }
    }

    /// <summary>Offsets whose enumeration failed were lost, so the transaction is not empty.</summary>
    [Test]
    [Arguments(0)]
    [Arguments(1)]
    public async Task CommitAsync_AfterOffsetsEnumerationFailed_Throws(int offsetsBeforeFailure)
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            new PreparedTransactionState(42, 5),
            currentProducerId: 42,
            currentProducerEpoch: 5);
        harness.Producer._transactionState = TransactionState.Ready;

        await using ITransaction<string, string> transaction = harness.Producer.BeginTransaction();
        await Assert.That(() => transaction.SendOffsetsToTransactionAsync(FailingOffsets(), "group-1").AsTask())
            .Throws<FormatException>();

        await Assert.That(() => transaction.CommitAsync().AsTask()).Throws<AbortableTransactionException>();
        await Assert.That(harness.EndTxnRequests).IsEqualTo(0);

        IEnumerable<TopicPartitionOffset> FailingOffsets()
        {
            for (int i = 0; i < offsetsBeforeFailure; i++)
            {
                yield return new TopicPartitionOffset("orders", i, 10);
            }

            throw new FormatException("Offsets could not be read.");
        }
    }

    /// <summary>
    /// A broker accepts a negative offset and the commit then removes the group's committed offset, so the
    /// producer sends none of the offsets (#4747).
    /// </summary>
    [Test]
    [Arguments(false, false, false)]
    [Arguments(false, true, true)]
    [Arguments(true, false, true)]
    [Arguments(true, true, false)]
    public async Task SendOffsetsToTransactionAsync_NegativeOffset_ThrowsWithoutSending(
        bool withMetadata,
        bool mixed,
        bool commit)
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            new PreparedTransactionState(42, 5),
            currentProducerId: 42,
            currentProducerEpoch: 5);
        harness.Producer._transactionState = TransactionState.Ready;
        TopicPartitionOffset[] offsets = mixed
            ? [new TopicPartitionOffset("orders", 0, 10), new TopicPartitionOffset("orders", 1, -1)]
            : [new TopicPartitionOffset("orders", 0, -1)];

        await using ITransaction<string, string> transaction = harness.Producer.BeginTransaction();
        await Assert.That(() => (withMetadata
                ? transaction.SendOffsetsToTransactionAsync(
                    offsets,
                    new ConsumerGroupMetadata { GroupId = "group-1", GenerationId = 1, MemberId = "member-1" })
                : transaction.SendOffsetsToTransactionAsync(offsets, "group-1")).AsTask())
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(harness.FindCoordinatorRequests).IsEqualTo(0);

        if (commit)
        {
            await Assert.That(() => transaction.CommitAsync().AsTask()).Throws<AbortableTransactionException>();
            await Assert.That(harness.EndTxnRequests).IsEqualTo(0);
        }

        await transaction.AbortAsync();
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.Ready);
    }

    /// <summary>Records whose enumeration failed were lost, so the transaction is not empty.</summary>
    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task CommitAsync_AfterProduceAllEnumerationFailed_Throws(int overload)
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            new PreparedTransactionState(42, 5),
            currentProducerId: 42,
            currentProducerEpoch: 5);
        KafkaProducer<string, string> producer = harness.Producer;
        producer._preparedTransactionState = PreparedTransactionState.Empty;
        producer._transactionState = TransactionState.Ready;

        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await Assert.That(() => overload switch
        {
            0 => producer.ProduceAllAsync(Failing<ProducerMessage<string, string>>()),
            1 => producer.ProduceAllAsync("orders", Failing<(string? Key, string Value)>()),
            _ => ((IProducerFastPath<string, string>)producer).ProduceAllAsync(
                "orders", Failing<TopicProducerMessage<string, string>>(), CancellationToken.None)
        }).Throws<FormatException>();

        await Assert.That(() => transaction.CommitAsync().AsTask()).Throws<AbortableTransactionException>();
        await Assert.That(harness.EndTxnRequests).IsEqualTo(0);

        static IEnumerable<T> Failing<T>()
        {
            foreach (int _ in Enumerable.Range(0, 1))
            {
                throw new FormatException("Messages could not be read.");
            }

            yield break;
        }
    }

    /// <summary>
    /// Offsets refused by a token that is already cancelled were lost, so the transaction is not empty.
    /// An empty list loses nothing.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task CommitAsync_AfterSendOffsetsWithCancelledToken_ThrowsOnlyIfOffsetsWereLost(bool hasOffsets)
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            new PreparedTransactionState(42, 5),
            currentProducerId: 42,
            currentProducerEpoch: 5);
        harness.Producer._preparedTransactionState = PreparedTransactionState.Empty;
        harness.Producer._transactionState = TransactionState.Ready;
        TopicPartitionOffset[] offsets = hasOffsets ? [new TopicPartitionOffset("orders", 0, 10)] : [];

        await using ITransaction<string, string> transaction = harness.Producer.BeginTransaction();
        await Assert.That(() => transaction.SendOffsetsToTransactionAsync(
                offsets, "group-1", new CancellationToken(canceled: true)).AsTask())
            .Throws<OperationCanceledException>();

        if (hasOffsets)
        {
            await Assert.That(() => transaction.CommitAsync().AsTask()).Throws<AbortableTransactionException>();
            await transaction.AbortAsync();
        }
        else
        {
            await transaction.CommitAsync();
        }

        await Assert.That(harness.EndTxnRequests).IsEqualTo(0);
    }

    /// <summary>
    /// A transaction whose only produce failed before its record was appended sent nothing, but it
    /// is not empty: completing it would hide the lost record. The abort has nothing to end.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task CompleteTransaction_AfterProduceFailedBeforeAppend_ThrowsUntilAborted(bool prepare)
    {
        var leader = new TestKafkaConnection { BrokerId = 2, Port = 9093 };
        await using PreparedCompletionHarness harness = BuildAbortDrainHarness(leader);
        KafkaProducer<string, string> producer = harness.Producer;

        ITransaction<string, string> transaction = producer.BeginTransaction();
        await Assert.That(() => transaction.ProduceAsync(
                AbortDrainTopic, "key", "value", new CancellationToken(canceled: true)).AsTask())
            .Throws<OperationCanceledException>();

        AbortableTransactionException? exception = await Assert.That(
                () => prepare ? transaction.PrepareAsync().AsTask() : transaction.CommitAsync().AsTask())
            .Throws<AbortableTransactionException>();
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.InvalidTxnState);
        await Assert.That(producer._transactionState).IsEqualTo(TransactionState.AbortableError);

        await transaction.AbortAsync();
        await Assert.That(producer._transactionState).IsEqualTo(TransactionState.Ready);

        await using ITransaction<string, string> next = producer.BeginTransaction();
        await next.CommitAsync();
        await Assert.That(harness.EndTxnRequests).IsEqualTo(0);
    }

    /// <summary>
    /// Offsets that failed during the group coordinator lookup never reached the broker (TV2 enrolls
    /// them with the offset commit), so the commit must not treat the transaction as empty.
    /// </summary>
    [Test]
    public async Task CommitAsync_AfterSendOffsetsFailedBeforeItsCommit_Throws()
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            new PreparedTransactionState(42, 5),
            currentProducerId: 42,
            currentProducerEpoch: 5,
            findCoordinatorError: ErrorCode.CoordinatorNotAvailable,
            retryBackoffMs: 10,
            maxBlockMs: 200);
        harness.Producer._transactionState = TransactionState.Ready;

        await using ITransaction<string, string> transaction = harness.Producer.BeginTransaction();
        await Assert.That(() => transaction.SendOffsetsToTransactionAsync(
                [new TopicPartitionOffset("orders", 0, 10)],
                "group-1").AsTask())
            .Throws<KafkaTimeoutException>();
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.InTransaction);

        await Assert.That(() => transaction.CommitAsync().AsTask()).Throws<AbortableTransactionException>();
        await Assert.That(harness.EndTxnRequests).IsEqualTo(0);
    }

    /// <summary>
    /// A commit with a token that is already cancelled sends no EndTxn, so the broker still has the
    /// transaction. Returning to Ready would let its records join the next transaction.
    /// </summary>
    [Test]
    public async Task CommitAsync_WithCancelledToken_LeavesTheTransactionAbortable(CancellationToken cancellationToken)
    {
        var leader = new TestKafkaConnection { BrokerId = 2, Port = 9093 };
        leader.SendProducePipelinedAfterWriteForRequest = request =>
            ValueTask.FromResult(Task.FromResult(CreateProduceSuccessResponse(request)));
        await using PreparedCompletionHarness harness = BuildAbortDrainHarness(leader);

        ITransaction<string, string> transaction = harness.Producer.BeginTransaction();
        await transaction.ProduceAsync(AbortDrainTopic, "key", "value", cancellationToken);
        await Assert.That(() => transaction.CommitAsync(new CancellationToken(canceled: true)).AsTask())
            .Throws<OperationCanceledException>();
        await Assert.That(harness.EndTxnRequests).IsEqualTo(0);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.AbortableError);

        await transaction.AbortAsync(cancellationToken);

        await Assert.That(harness.EndTxnRequests).IsEqualTo(1);
        await Assert.That(harness.CapturedRequest.Committed).IsFalse();
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.Ready);
    }

    /// <summary>
    /// The same for an abort that still has to wait for an unanswered produce request.
    /// </summary>
    [Test]
    public async Task AbortAsync_WithCancelledTokenAndProduceInFlight_LeavesTheTransactionAbortable(
        CancellationToken cancellationToken)
    {
        var leader = new TestKafkaConnection { BrokerId = 2, Port = 9093 };
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        leader.SendProducePipelinedAfterWriteForRequest = request =>
        {
            // Built now: the request is pooled and may be reused once it is written.
            ProduceResponse response = CreateProduceSuccessResponse(request);
            written.TrySetResult();
            return ValueTask.FromResult(AnswerAsync(response));
        };
        await using PreparedCompletionHarness harness = BuildAbortDrainHarness(leader);

        ITransaction<string, string> transaction = harness.Producer.BeginTransaction();
        Task<RecordMetadata> produce = transaction.ProduceAsync(
            AbortDrainTopic, "key", "value", cancellationToken).AsTask();
        await written.Task.WaitAsync(cancellationToken);
        await Assert.That(() => transaction.AbortAsync(new CancellationToken(canceled: true)).AsTask())
            .Throws<OperationCanceledException>();
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.AbortableError);

        answer.SetResult();
        await produce.WaitAsync(cancellationToken);
        await transaction.AbortAsync(cancellationToken);

        await Assert.That(harness.EndTxnRequests).IsEqualTo(1);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.Ready);

        async Task<ProduceResponse> AnswerAsync(ProduceResponse response)
        {
            await answer.Task;
            return response;
        }
    }

    /// <summary>
    /// An abort that fails clears the partition set, but the broker still has the transaction: the
    /// repeated abort must send EndTxn.
    /// </summary>
    [Test]
    public async Task AbortAsync_RepeatedAfterFailure_StillSendsEndTxn(CancellationToken cancellationToken)
    {
        var leader = new TestKafkaConnection { BrokerId = 2, Port = 9093 };
        leader.SendProducePipelinedAfterWriteForRequest = request =>
            ValueTask.FromResult(Task.FromResult(CreateProduceSuccessResponse(request)));
        await using PreparedCompletionHarness harness = BuildAbortDrainHarness(leader);

        ITransaction<string, string> transaction = harness.Producer.BeginTransaction();
        await transaction.ProduceAsync(AbortDrainTopic, "key", "value", cancellationToken);
        await Assert.That(() => transaction.AbortAsync(new CancellationToken(canceled: true)).AsTask())
            .Throws<OperationCanceledException>();
        await Assert.That(harness.EndTxnRequests).IsEqualTo(0);

        await transaction.AbortAsync(cancellationToken);

        await Assert.That(harness.EndTxnRequests).IsEqualTo(1);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.Ready);
    }

    [Test]
    public async Task InitTransactionsAsync_WithKeepPreparedAndUnsupportedFeature_ThrowsBrokerVersionException()
    {
        await using PreparedCompletionHarness harness = BuildPreparedCompletionHarness(
            new PreparedTransactionState(1001, 4),
            currentProducerId: 2002,
            currentProducerEpoch: 9,
            transactionFeatureVersion: 2);

        await Assert.That(async () =>
        {
            await harness.Producer.ReinitializeProducerIdAsync(
                CancellationToken.None,
                keepPreparedTransaction: true);
        }).Throws<BrokerVersionException>();
    }

    [Test]
    public async Task TopicPartitionOffset_RecordStruct_HasExpectedProperties()
    {
        var tpo = new TopicPartitionOffset("test-topic", 0, 42);

        await Assert.That(tpo.Topic).IsEqualTo("test-topic");
        await Assert.That(tpo.Partition).IsEqualTo(0);
        await Assert.That(tpo.Offset).IsEqualTo(42L);
    }

    [Test]
    public async Task TopicPartitionOffset_Equality()
    {
        var tpo1 = new TopicPartitionOffset("topic", 1, 100);
        var tpo2 = new TopicPartitionOffset("topic", 1, 100);
        var tpo3 = new TopicPartitionOffset("topic", 2, 100);

        await Assert.That(tpo1).IsEqualTo(tpo2);
        await Assert.That(tpo1).IsNotEqualTo(tpo3);
    }

    [Test]
    public async Task TransactionPartitionEnrollment_BatchesCoalescedPartitions(
        CancellationToken cancellationToken)
    {
        var firstRequestStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var failFirstRequest = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var retryRequestStarted = new TaskCompletionSource<IReadOnlyList<TopicPartition>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var completeRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int requestCount = 0;
        int failNextEnrollment = 0;

        async ValueTask AddPartitions(
            IReadOnlyList<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref requestCount) == 1)
            {
                firstRequestStarted.TrySetResult();
                await failFirstRequest.Task.WaitAsync(cancellationToken);
                throw new IOException("Transient connection failure");
            }

            if (Interlocked.Exchange(ref failNextEnrollment, 0) == 1)
            {
                throw new TransactionException("Partition enrollment failed.");
            }

            retryRequestStarted.TrySetResult([.. partitions]);
            await completeRequest.Task.WaitAsync(cancellationToken);
        }

        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            TransactionalId = "test-txn-id",
            CloseTimeoutMs = 100,
            RetryBackoffMs = 0,
            RetryBackoffMaxMs = 0
        };
        await using var connectionPool = new ConnectionPool(
            options.ClientId,
            connectionOptions: null,
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) =>
                throw new InvalidOperationException("Enrollment test must use the injected request callback."));
        await using var metadataManager = new MetadataManager(connectionPool, options.BootstrapServers);
        await using var producer = new KafkaProducer<string, string>(
            options,
            Serializers.String,
            Serializers.String,
            connectionPool,
            metadataManager,
            DekafMemoryBudget.Global,
            addPartitionsToTransaction: AddPartitions);
        producer._currentTransactionUsesTV2 = true;
        ReadyBatch implicitBatch = CreateEnrollmentBatch("implicit-topic", 0);
        TransactionPartitionEnrollmentResult implicitResult = producer.TryEnsurePartitionsInTransaction(
            [implicitBatch],
            1,
            static _ =>
            {
            },
            [],
            []);
        await Assert.That(implicitResult.IsEnrolled).IsTrue();
        await Assert.That(requestCount).IsEqualTo(0);
        await Assert.That(producer._partitionsInTransaction)
            .Contains(implicitBatch.TopicPartition);

        producer._currentTransactionUsesTV2 = false;
        ReadyBatch[] batches = new[]
        {
            CreateEnrollmentBatch("topic-a", 0),
            CreateEnrollmentBatch("topic-a", 1),
            CreateEnrollmentBatch("topic-b", 0)
        };
        var enrollmentCompleted = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingPartitions = new HashSet<TopicPartition>();

        TransactionPartitionEnrollmentResult enrolled = producer.TryEnsurePartitionsInTransaction(
            batches,
            batches.Length,
            enrollmentCompleted.SetResult,
            pendingPartitions,
            []);

        await Assert.That(enrolled.IsEnrolled).IsFalse();
        await Assert.That(enrolled.Error).IsNull();
        await Assert.That(pendingPartitions).IsEquivalentTo(batches.Select(batch => batch.TopicPartition));
        await firstRequestStarted.Task.WaitAsync(cancellationToken);
        failFirstRequest.SetResult();
        IReadOnlyList<TopicPartition> requestedPartitions = await retryRequestStarted.Task.WaitAsync(cancellationToken);
        await Assert.That(requestCount).IsEqualTo(2);
        await Assert.That(requestedPartitions).IsEquivalentTo(new[]
        {
            new TopicPartition("topic-a", 0),
            new TopicPartition("topic-a", 1),
            new TopicPartition("topic-b", 0)
        });

        completeRequest.SetResult();
        await Assert.That(await enrollmentCompleted.Task.WaitAsync(cancellationToken)).IsNull();
        await Assert.That(producer.TryEnsurePartitionsInTransaction(
            batches,
            batches.Length,
            static _ =>
            {
            },
            [],
            []).IsEnrolled).IsTrue();

        ReadyBatch[] mixedBatches = new[] { batches[0], CreateEnrollmentBatch("topic-c", 2) };
        var mixedPendingPartitions = new HashSet<TopicPartition>();
        var mixedEnrollmentCompleted = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        TransactionPartitionEnrollmentResult mixedResult = producer.TryEnsurePartitionsInTransaction(
            mixedBatches,
            mixedBatches.Length,
            mixedEnrollmentCompleted.SetResult,
            mixedPendingPartitions,
            []);

        await Assert.That(mixedResult.IsEnrolled).IsFalse();
        await Assert.That(mixedPendingPartitions).IsEquivalentTo(
            [new TopicPartition("topic-c", 2)]);
        await Assert.That(await mixedEnrollmentCompleted.Task.WaitAsync(cancellationToken)).IsNull();

        Interlocked.Exchange(ref failNextEnrollment, 1);
        ReadyBatch failedBatch = CreateEnrollmentBatch("failed-topic", 0);
        var failedEnrollmentCompleted = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var failedPendingPartitions = new HashSet<TopicPartition>();
        TransactionPartitionEnrollmentResult pendingFailure = producer.TryEnsurePartitionsInTransaction(
            [failedBatch],
            1,
            failedEnrollmentCompleted.SetResult,
            failedPendingPartitions,
            []);
        await Assert.That(pendingFailure.IsEnrolled).IsFalse();
        await Assert.That(await failedEnrollmentCompleted.Task.WaitAsync(cancellationToken)).IsNull();

        failedPendingPartitions.Clear();
        TransactionPartitionEnrollmentResult failedResult = producer.TryEnsurePartitionsInTransaction(
            [failedBatch],
            1,
            static _ =>
            {
            },
            [],
            failedPendingPartitions);
        await Assert.That(failedResult.Error).IsTypeOf<TransactionException>();
        await Assert.That(failedPendingPartitions).IsEquivalentTo([failedBatch.TopicPartition]);

        ReadyBatch unrelatedBatch = CreateEnrollmentBatch("unrelated-topic", 0);
        var unrelatedEnrollmentCompleted = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        TransactionPartitionEnrollmentResult unrelatedResult = producer.TryEnsurePartitionsInTransaction(
            [unrelatedBatch],
            1,
            unrelatedEnrollmentCompleted.SetResult,
            [],
            []);
        await Assert.That(unrelatedResult.Error).IsNull();
        await Assert.That(await unrelatedEnrollmentCompleted.Task.WaitAsync(cancellationToken)).IsNull();
        await Assert.That(producer.TryEnsurePartitionsInTransaction(
            [unrelatedBatch],
            1,
            static _ =>
            {
            },
            [],
            []).IsEnrolled).IsTrue();
    }

    [Test]
    public async Task TransactionPartitionEnrollment_ResetWakesWaitersAndIgnoresStaleCompletion()
    {
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completeRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async ValueTask AddPartitions(
            IReadOnlyList<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            requestStarted.TrySetResult();
            await completeRequest.Task.WaitAsync(cancellationToken);
            requestReturned.TrySetResult();
        }

        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            TransactionalId = "test-txn-id",
            CloseTimeoutMs = 100
        };
        await using var connectionPool = new ConnectionPool(
            options.ClientId,
            connectionOptions: null,
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) =>
                throw new InvalidOperationException("Enrollment test must use the injected request callback."));
        await using var metadataManager = new MetadataManager(connectionPool, options.BootstrapServers);
        await using var producer = new KafkaProducer<string, string>(
            options,
            Serializers.String,
            Serializers.String,
            connectionPool,
            metadataManager,
            DekafMemoryBudget.Global,
            addPartitionsToTransaction: AddPartitions);
        ReadyBatch batch = CreateEnrollmentBatch("topic-a", 0);
        var enrollmentReset = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        producer.TryEnsurePartitionsInTransaction(
            [batch],
            1,
            enrollmentReset.SetResult,
            [],
            []);
        await requestStarted.Task;

        producer.FinalizeCompletedTransactionState();
        await Assert.That(await enrollmentReset.Task)
            .IsTypeOf<TransactionException>();
        completeRequest.SetResult();
        await requestReturned.Task;

        await Assert.That(producer._partitionsInTransaction).IsEmpty();
    }

    [Test]
    public async Task TransactionPartitionEnrollment_AuthenticationFailure_DoesNotRetry()
    {
        int requestCount = 0;

        ValueTask AddPartitions(
            IReadOnlyList<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref requestCount);
            throw new AuthenticationException("Invalid credentials.");
        }

        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            TransactionalId = "test-txn-id",
            CloseTimeoutMs = 100
        };
        await using var connectionPool = new ConnectionPool(
            options.ClientId,
            connectionOptions: null,
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) =>
                throw new InvalidOperationException("Enrollment test must use the injected request callback."));
        await using var metadataManager = new MetadataManager(connectionPool, options.BootstrapServers);
        await using var producer = new KafkaProducer<string, string>(
            options,
            Serializers.String,
            Serializers.String,
            connectionPool,
            metadataManager,
            DekafMemoryBudget.Global,
            addPartitionsToTransaction: AddPartitions);
        ReadyBatch batch = CreateEnrollmentBatch("auth-failure-topic", 0);
        var enrollmentCompleted = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        TransactionPartitionEnrollmentResult result = producer.TryEnsurePartitionsInTransaction(
            [batch],
            1,
            enrollmentCompleted.SetResult,
            [],
            []);

        await Assert.That(result.IsEnrolled).IsFalse();
        await Assert.That(await enrollmentCompleted.Task).IsNull();
        await Assert.That(requestCount).IsEqualTo(1);
        await Assert.That(producer.TryEnsurePartitionsInTransaction(
            [batch],
            1,
            static _ =>
            {
            },
            [],
            []).Error).IsTypeOf<AuthenticationException>();
    }

    [Test]
    [Arguments(false, (short)2)]
    [Arguments(true, (short)1)]
    public async Task BeginTransaction_FeatureVersionChangedBetweenTransactions_UsesNewSnapshot(
        bool initializedWithTV2,
        short finalizedVersion)
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithTransactionalId("test-txn-id")
            .Build();
        var kafkaProducer = (KafkaProducer<string, string>)producer;
        kafkaProducer._transactionState = TransactionState.Ready;
        kafkaProducer._currentTransactionUsesTV2 = initializedWithTV2;
        SetInstanceField(
            kafkaProducer,
            "_currentTransactionFeatureVersion",
            initializedWithTV2 ? (short)2 : (short)1);
        SetFinalizedTransactionVersion(kafkaProducer, finalizedVersion);

        ITransaction<string, string> transaction = producer.BeginTransaction();

        await Assert.That(kafkaProducer._transactionState).IsEqualTo(TransactionState.InTransaction);
        await Assert.That(kafkaProducer._currentTransactionUsesTV2)
            .IsEqualTo(finalizedVersion >= 2);
        await Assert.That(GetInstanceField<short>(
            kafkaProducer,
            "_currentTransactionFeatureVersion")).IsEqualTo(finalizedVersion);
        kafkaProducer._transactionState = TransactionState.Ready;
        await transaction.DisposeAsync();
    }

    [Test]
    public async Task TransactionPartitionEnrollment_PermanentTransportFailure_MovesTransactionToAbortableError(
        CancellationToken cancellationToken)
    {
        // Records of a partition that never enrolled are failed back to the caller, so the
        // transaction must refuse to commit as though they had been written.
        int requestCount = 0;

        ValueTask AddPartitions(IReadOnlyList<TopicPartition> partitions, CancellationToken token)
        {
            Interlocked.Increment(ref requestCount);
            return ValueTask.FromException(new SocketException((int)SocketError.ConnectionReset));
        }

        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            TransactionalId = "test-txn-id",
            CloseTimeoutMs = 100,
            RetryBackoffMs = 0,
            RetryBackoffMaxMs = 0
        };
        await using var connectionPool = new ConnectionPool(
            options.ClientId,
            connectionOptions: null,
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) =>
                throw new InvalidOperationException("Enrollment test must use the injected request callback."));
        await using var metadataManager = new MetadataManager(connectionPool, options.BootstrapServers);
        await using var producer = new KafkaProducer<string, string>(
            options,
            Serializers.String,
            Serializers.String,
            connectionPool,
            metadataManager,
            DekafMemoryBudget.Global,
            addPartitionsToTransaction: AddPartitions);
        producer._currentTransactionUsesTV2 = false;
        producer._transactionState = TransactionState.InTransaction;
        ReadyBatch batch = CreateEnrollmentBatch("topic-a", 0);
        var enrollmentCompleted = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        TransactionPartitionEnrollmentResult pending = producer.TryEnsurePartitionsInTransaction(
            [batch],
            1,
            enrollmentCompleted.SetResult,
            [],
            []);
        await Assert.That(pending.IsEnrolled).IsFalse();
        await enrollmentCompleted.Task.WaitAsync(cancellationToken);

        var failedPartitions = new HashSet<TopicPartition>();
        TransactionPartitionEnrollmentResult failed = producer.TryEnsurePartitionsInTransaction(
            [batch],
            1,
            static _ =>
            {
            },
            [],
            failedPartitions);
        await Assert.That(failed.Error).IsTypeOf<SocketException>();
        await Assert.That(failedPartitions).IsEquivalentTo([batch.TopicPartition]);
        await Assert.That(requestCount).IsEqualTo(5);
        await Assert.That(producer._transactionState).IsEqualTo(TransactionState.AbortableError);
        await Assert.That(producer._lastTransactionError).IsEqualTo(ErrorCode.NetworkException);
        await Assert.That(() => producer.BeginTransaction()).Throws<InvalidOperationException>();
        producer._transactionState = TransactionState.Ready;
    }

    private static ReadyBatch CreateEnrollmentBatch(string topic, int partition)
    {
        var batch = new ReadyBatch();
        batch.Initialize(
            new TopicPartition(topic, partition),
            new RecordBatch(),
            completionSourcesArray: null,
            completionSourcesCount: 1,
            dataSize: 1,
            recordCount: 1);
        return batch;
    }

    private static KafkaProducer<string, string> BuildInitializedTransactionalProducer(bool enableTwoPhaseCommit)
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithTransactionalId("test-txn-id");

        if (enableTwoPhaseCommit)
        {
            builder.WithTwoPhaseCommit();
        }

        var producer = (KafkaProducer<string, string>)builder.Build();
        SetInstanceField(producer, "_initialized", true);
        SetInstanceField(producer, "_producerId", 42L);
        SetInstanceField(producer, "_producerEpoch", (short)5);
        SetFinalizedTransactionVersion(producer, 3);
        producer._currentTransactionUsesTV2 = true;
        SetInstanceField(producer, "_currentTransactionFeatureVersion", (short)3);
        producer._transactionState = TransactionState.Ready;
        return producer;
    }

    private static PreparedCompletionHarness BuildPreparedCompletionHarness(
        PreparedTransactionState preparedState,
        long currentProducerId,
        short currentProducerEpoch,
        ErrorCode endTxnError = ErrorCode.None,
        short transactionFeatureVersion = 3,
        bool enableTwoPhaseCommit = true,
        int coordinatorRetriableFailuresBeforeSuccess = 0,
        int initProducerIdRetriableFailuresBeforeSuccess = 0,
        int addPartitionsRetriableFailuresBeforeSuccess = 0,
        int endTxnRetriableFailuresBeforeSuccess = 0,
        bool endTxnWaitsForCancellation = false,
        bool initProducerIdWaitsForCancellation = false,
        bool endTxnWaitsBeforeWriteForCancellation = false,
        bool initProducerIdWaitsBeforeWriteForCancellation = false,
        int findCoordinatorDelayMs = 0,
        int emptyCoordinatorResponsesBeforeSuccess = 0,
        ErrorCode addPartitionsRetriableError = ErrorCode.CoordinatorLoadInProgress,
        int retryBackoffMs = 0,
        FakeTransactionClock? transactionClock = null,
        int findCoordinatorAdvanceMs = 0,
        int initProducerIdAdvanceMs = 0,
        // Far beyond any scheduling delay, so only tests that set a short budget race real time.
        int maxBlockMs = 60_000,
        Queue<Exception>? connectionFailures = null,
        Queue<Exception>? findCoordinatorFailures = null,
        Queue<Exception>? initProducerIdFailures = null,
        Queue<Exception>? addPartitionsFailures = null,
        Queue<Exception>? endTxnFailures = null,
        bool endTxnFailsAfterWrite = false,
        int transportFailureAdvanceMs = 0,
        bool initProducerIdFailsAfterWrite = false,
        int endTxnAdvanceMs = 0,
        ErrorCode findCoordinatorError = ErrorCode.None,
        bool endTxnFailsAfterCancellation = false,
        bool findCoordinatorFailsAfterCancellation = false,
        int brokerCount = 1,
        Func<IReadOnlyList<TopicPartition>, CancellationToken, ValueTask>? addPartitionsToTransaction = null,
        Func<int, IKafkaConnection?>? brokerConnection = null,
        TopicMetadata[]? topics = null,
        int lingerMs = 0)
    {
        var connection = new LeaseTrackingConnection(
            preparedState,
            producerId: currentProducerId,
            producerEpoch: currentProducerEpoch,
            endTxnError: endTxnError,
            coordinatorRetriableFailuresBeforeSuccess: coordinatorRetriableFailuresBeforeSuccess,
            initProducerIdRetriableFailuresBeforeSuccess: initProducerIdRetriableFailuresBeforeSuccess,
            addPartitionsRetriableFailuresBeforeSuccess: addPartitionsRetriableFailuresBeforeSuccess,
            endTxnRetriableFailuresBeforeSuccess: endTxnRetriableFailuresBeforeSuccess,
            endTxnWaitsForCancellation: endTxnWaitsForCancellation,
            initProducerIdWaitsForCancellation: initProducerIdWaitsForCancellation,
            endTxnWaitsBeforeWriteForCancellation: endTxnWaitsBeforeWriteForCancellation,
            initProducerIdWaitsBeforeWriteForCancellation: initProducerIdWaitsBeforeWriteForCancellation,
            findCoordinatorDelayMs: findCoordinatorDelayMs,
            emptyCoordinatorResponsesBeforeSuccess: emptyCoordinatorResponsesBeforeSuccess,
            addPartitionsRetriableError: addPartitionsRetriableError,
            transactionClock: transactionClock,
            findCoordinatorAdvanceMs: findCoordinatorAdvanceMs,
            initProducerIdAdvanceMs: initProducerIdAdvanceMs,
            findCoordinatorFailures: findCoordinatorFailures,
            initProducerIdFailures: initProducerIdFailures,
            addPartitionsFailures: addPartitionsFailures,
            endTxnFailures: endTxnFailures,
            endTxnFailsAfterWrite: endTxnFailsAfterWrite,
            transportFailureAdvanceMs: transportFailureAdvanceMs,
            initProducerIdFailsAfterWrite: initProducerIdFailsAfterWrite,
            endTxnAdvanceMs: endTxnAdvanceMs,
            findCoordinatorError: findCoordinatorError,
            endTxnFailsAfterCancellation: endTxnFailsAfterCancellation,
            findCoordinatorFailsAfterCancellation: findCoordinatorFailsAfterCancellation);

        var connectionAttempts = new StrongBox<int>();
        var connectionAttemptBrokerIds = new List<int>();
        var deadBrokerIds = new HashSet<int>();
        var connectionPool = new ConnectionPool(
            clientId: "test-producer",
            connectionOptions: new ConnectionOptions { ReconnectBackoff = TimeSpan.Zero },
            connectionsPerBroker: 1,
            connectionFactory: (brokerId, _, _, _, _) =>
            {
                Interlocked.Increment(ref connectionAttempts.Value);
                lock (connectionAttemptBrokerIds)
                {
                    connectionAttemptBrokerIds.Add(brokerId);
                    if (deadBrokerIds.Contains(brokerId))
                    {
                        return ValueTask.FromException<IKafkaConnection>(
                            new SocketException((int)SocketError.ConnectionRefused));
                    }
                }

                // Connection setup failures (refused, reset, DNS, TLS) surface from the pool's
                // lease exactly as the real connection factory raises them.
                if (connectionFailures is { Count: > 0 })
                {
                    transactionClock?.Advance(transportFailureAdvanceMs);
                    return ValueTask.FromException<IKafkaConnection>(connectionFailures.Dequeue());
                }

                // A broker that serves produce requests (a partition leader) instead of the
                // transaction coordinator.
                if (brokerConnection?.Invoke(brokerId) is { } brokerOverride)
                {
                    return new ValueTask<IKafkaConnection>(brokerOverride);
                }

                return new ValueTask<IKafkaConnection>(connection);
            });
        var brokers = new BrokerMetadata[brokerCount];
        for (int i = 0; i < brokerCount; i++)
        {
            brokers[i] = new BrokerMetadata { NodeId = i + 1, Host = "localhost", Port = 9092 + i };
            connectionPool.RegisterBroker(brokers[i].NodeId, brokers[i].Host, brokers[i].Port);
        }

        var metadataManager = new MetadataManager(connectionPool, ["localhost:9092"]);
        metadataManager.Metadata.Update(new MetadataResponse
        {
            Brokers = brokers,
            Topics = topics ?? []
        });
        // v12: the last version that names topics rather than identifying them by topic ID, and
        // the first with implicit (TV2) partition enrollment.
        metadataManager.SetApiVersion(
            ApiKey.Produce,
            ProduceRequest.LowestSupportedVersion,
            ProduceRequest.ImplicitTransactionPartitionEnrollmentVersion);
        metadataManager.SetApiVersion(
            ApiKey.FindCoordinator,
            FindCoordinatorRequest.LowestSupportedVersion,
            FindCoordinatorRequest.HighestSupportedVersion);
        // Kafka 4.x brokers advertise AddPartitionsToTxn up to v5; v4+ is broker-only (KIP-890).
        metadataManager.SetApiVersion(
            ApiKey.AddPartitionsToTxn,
            AddPartitionsToTxnRequest.LowestSupportedVersion,
            5);
        metadataManager.SetApiVersion(
            ApiKey.EndTxn,
            EndTxnRequest.LowestSupportedVersion,
            EndTxnRequest.HighestSupportedVersion);
        metadataManager.SetApiVersion(
            ApiKey.InitProducerId,
            InitProducerIdRequest.LowestSupportedVersion,
            InitProducerIdRequest.HighestSupportedVersion);
        metadataManager.SetApiVersion(
            ApiKey.Metadata,
            MetadataRequest.LowestSupportedVersion,
            MetadataRequest.HighestSupportedVersion);
        PublishFinalizedTransactionVersion(metadataManager, transactionFeatureVersion);

        var producer = new KafkaProducer<string, string>(
            new ProducerOptions
            {
                BootstrapServers = ["localhost:9092"],
                TransactionalId = "test-txn-id",
                EnableTwoPhaseCommit = enableTwoPhaseCommit,
                RetryBackoffMs = retryBackoffMs,
                RetryBackoffMaxMs = retryBackoffMs,
                MaxBlockMs = maxBlockMs,
                CloseTimeoutMs = 100,
                LingerMs = lingerMs
            },
            Serializers.String,
            Serializers.String,
            connectionPool,
            metadataManager,
            DekafMemoryBudget.Global,
            addPartitionsToTransaction: addPartitionsToTransaction,
            transactionTimestampProvider: transactionClock is null ? null : transactionClock.GetMilliseconds);

        SetInstanceField(producer, "_initialized", true);
        SetInstanceField(producer, "_producerId", currentProducerId);
        SetInstanceField(producer, "_producerEpoch", currentProducerEpoch);
        SetInstanceField(producer, "_transactionCoordinatorId", 1);
        SetInstanceField(producer, "_currentTransactionUsesTV2", transactionFeatureVersion >= 2);
        SetInstanceField(producer, "_currentTransactionFeatureVersion", transactionFeatureVersion);
        producer._preparedTransactionState = preparedState;
        producer._transactionState = TransactionState.PreparedTransaction;

        return new PreparedCompletionHarness(
            producer,
            connectionPool,
            metadataManager,
            connection,
            connectionAttempts,
            connectionAttemptBrokerIds,
            deadBrokerIds);
    }

    /// <summary>
    /// Enough failures to outlast any budget the tests configure; the fakes dequeue one per attempt.
    /// </summary>
    private static Queue<Exception> RepeatedFailures(Func<Exception> failure)
    {
        const int Count = 64;
        var failures = new Queue<Exception>(Count);
        for (int i = 0; i < Count; i++)
        {
            failures.Enqueue(failure());
        }

        return failures;
    }

    public enum TransportFailureKind
    {
        ConnectionReset,
        ConnectionRefused,
        IoFailure,
        DnsFailure,
        SetupTimeout,
        RetiredConnection
    }

    private static Exception CreateTransportFailure(TransportFailureKind kind)
    {
        return kind switch
        {
            TransportFailureKind.ConnectionReset => new SocketException((int)SocketError.ConnectionReset),
            TransportFailureKind.ConnectionRefused => new SocketException((int)SocketError.ConnectionRefused),
            TransportFailureKind.IoFailure => new IOException("Connection closed unexpectedly"),
            TransportFailureKind.DnsFailure => new DnsResolutionException(
                "coordinator", 9092, new SocketException((int)SocketError.HostNotFound)),
            TransportFailureKind.SetupTimeout => new TimeoutException("Connection setup timed out"),
            _ => new ObjectDisposedException("KafkaConnection")
        };
    }

    private static void SetFinalizedTransactionVersion(KafkaProducer<string, string> producer, short version)
    {
        MetadataManager metadataManager = GetInstanceField<MetadataManager>(producer, "_metadataManager");
        PublishFinalizedTransactionVersion(metadataManager, version);
    }

    private static long s_finalizedFeatureEpoch;

    private static void PublishFinalizedTransactionVersion(
        MetadataManager metadataManager,
        short version)
    {
        metadataManager.ObserveClusterCapabilities(
            "cluster-a",
            KafkaConnectionCapabilities.Create(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys = [],
                FinalizedFeaturesEpoch = Interlocked.Increment(ref s_finalizedFeatureEpoch),
                FinalizedFeatures =
                [
                    new FinalizedFeature("transaction.version", version, version)
                ]
            }));
    }

    private static void SetInstanceField<T>(object target, string name, T value)
    {
        const BindingFlags InstanceFieldFlags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        FieldInfo? field = target.GetType().GetField(name, InstanceFieldFlags);
        field!.SetValue(target, value);
    }

    private static T GetInstanceField<T>(object target, string name)
    {
        const BindingFlags InstanceFieldFlags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        FieldInfo? field = target.GetType().GetField(name, InstanceFieldFlags);
        return (T)field!.GetValue(target)!;
    }

    private sealed class PreparedCompletionHarness(
        KafkaProducer<string, string> producer,
        ConnectionPool connectionPool,
        MetadataManager metadataManager,
        LeaseTrackingConnection connection,
        StrongBox<int> connectionAttempts,
        List<int> connectionAttemptBrokerIds,
        HashSet<int> deadBrokerIds) : IAsyncDisposable
    {
        public KafkaProducer<string, string> Producer
        {
            get;
        } = producer;

        public int ConnectionAttempts => Volatile.Read(ref connectionAttempts.Value);

        public IReadOnlyList<BrokerNode> Brokers => metadataManager.Metadata.GetBrokers();

        public int CoordinatorNodeId
        {
            get
            {
                return connection.CoordinatorNodeId;
            }
            set
            {
                connection.CoordinatorNodeId = value;
            }
        }

        /// <summary>Runs while the coordinator answers each EndTxn, before the answer returns.</summary>
        public Action? BeforeEndTxnResponse
        {
            set
            {
                connection.BeforeEndTxnResponse = value;
            }
        }

        /// <summary>Runs while the coordinator answers each InitProducerId, before the answer returns.</summary>
        public Action? BeforeInitProducerIdResponse
        {
            set
            {
                connection.BeforeInitProducerIdResponse = value;
            }
        }

        /// <summary>
        /// Overrides the AddPartitionsToTxn error per partition, by 1-based request number and
        /// partition index.
        /// </summary>
        public Func<int, int, ErrorCode>? AddPartitionsError
        {
            set
            {
                connection.AddPartitionsError = value;
            }
        }

        /// <summary>
        /// Answers AddPartitionsToTxn with only a top-level error and no per-partition results
        /// (the v4+ error shape), by 1-based request number; <see cref="ErrorCode.None"/> answers normally.
        /// </summary>
        public Func<int, ErrorCode>? AddPartitionsTopLevelError
        {
            set
            {
                connection.AddPartitionsTopLevelError = value;
            }
        }

        public short? AddPartitionsApiVersion => connection.AddPartitionsApiVersion;

        public int ConnectionAttemptsTo(int brokerId)
        {
            lock (connectionAttemptBrokerIds)
            {
                return connectionAttemptBrokerIds.Count(id => id == brokerId);
            }
        }

        /// <summary>Connection setup to this broker is refused from now on.</summary>
        public void KillBroker(int brokerId)
        {
            lock (connectionAttemptBrokerIds)
            {
                deadBrokerIds.Add(brokerId);
            }
        }

        public EndTxnRequest CapturedRequest => connection.CapturedEndTxnRequest
            ?? throw new InvalidOperationException("EndTxn request was not captured.");
        public int LeaseCountDuringRequest => connection.LeaseCountDuringRequest;
        public int LeaseCount => connection.LeaseCount;
        public int PipelinedResponseAbandonCalls => connection.PipelinedResponseAbandonCalls;
        public int FindCoordinatorRequests => connection.FindCoordinatorRequests;
        public int InitProducerIdRequests => connection.InitProducerIdRequests;
        public int AddPartitionsRequests => connection.AddPartitionsRequests;
        public int EndTxnRequests => connection.EndTxnRequests;
        public Task InitProducerIdStarted => connection.InitProducerIdStarted;
        public Task EndTxnStarted => connection.EndTxnStarted;

        public async ValueTask DisposeAsync()
        {
            await Producer.DisposeAsync().ConfigureAwait(false);
            await connectionPool.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class LeaseTrackingConnection(
        PreparedTransactionState preparedState,
        long producerId,
        short producerEpoch,
        ErrorCode endTxnError,
        int coordinatorRetriableFailuresBeforeSuccess,
        int initProducerIdRetriableFailuresBeforeSuccess,
        int addPartitionsRetriableFailuresBeforeSuccess,
        int endTxnRetriableFailuresBeforeSuccess,
        bool endTxnWaitsForCancellation,
        bool initProducerIdWaitsForCancellation,
        bool endTxnWaitsBeforeWriteForCancellation,
        bool initProducerIdWaitsBeforeWriteForCancellation,
        int findCoordinatorDelayMs,
        int emptyCoordinatorResponsesBeforeSuccess,
        ErrorCode addPartitionsRetriableError,
        FakeTransactionClock? transactionClock,
        int findCoordinatorAdvanceMs,
        int initProducerIdAdvanceMs,
        Queue<Exception>? findCoordinatorFailures,
        Queue<Exception>? initProducerIdFailures,
        Queue<Exception>? addPartitionsFailures,
        Queue<Exception>? endTxnFailures,
        bool endTxnFailsAfterWrite,
        int transportFailureAdvanceMs,
        bool initProducerIdFailsAfterWrite,
        int endTxnAdvanceMs,
        ErrorCode findCoordinatorError,
        bool endTxnFailsAfterCancellation,
        bool findCoordinatorFailsAfterCancellation) : IKafkaConnection, IRetirableKafkaConnection,
        IKafkaPipelinedWriteCompletionConnection, IKafkaRequestWriteObserverConnection
    {
        /// <summary>
        /// Dequeues an injected transport failure for the request, counting the attempt the way
        /// a real connection would have counted a request that was written and then lost.
        /// </summary>
        private bool TryTakeTransportFailure<TRequest>(TRequest request, out Exception failure)
        {
            Queue<Exception>? failures = request switch
            {
                FindCoordinatorRequest => findCoordinatorFailures,
                InitProducerIdRequest => initProducerIdFailures,
                AddPartitionsToTxnRequest => addPartitionsFailures,
                EndTxnRequest => endTxnFailures,
                _ => null
            };

            if (failures is not { Count: > 0 })
            {
                failure = null!;
                return false;
            }

            switch (request)
            {
                case FindCoordinatorRequest:
                    FindCoordinatorRequests++;
                    break;
                case InitProducerIdRequest:
                    InitProducerIdRequests++;
                    break;
                case AddPartitionsToTxnRequest:
                    AddPartitionsRequests++;
                    break;
                case EndTxnRequest endTxnRequest:
                    EndTxnRequests++;
                    CapturedEndTxnRequest = endTxnRequest;
                    _endTxnStarted.TrySetResult();
                    break;
            }

            transactionClock?.Advance(transportFailureAdvanceMs);
            failure = failures.Dequeue();
            return true;
        }

        private readonly TrackingResponseSource<EndTxnResponse> _pipelinedResponseSource = new();
        private int _leaseCount;
        private int _leaseCountDuringRequest = -1;

        public int BrokerId => 1;
        public string Host => "localhost";
        public int Port => 9092;
        public bool IsConnected => true;
        public int CoordinatorNodeId
        {
            get; set;
        } = 1;
        public EndTxnRequest? CapturedEndTxnRequest
        {
            get; private set;
        }
        public int LeaseCount => Volatile.Read(ref _leaseCount);
        public int LeaseCountDuringRequest => Volatile.Read(ref _leaseCountDuringRequest);
        public int ActiveOperationCount => 0;
        public int PipelinedResponseAbandonCalls => _pipelinedResponseSource.AbandonCalls;
        public int FindCoordinatorRequests
        {
            get; private set;
        }
        public int InitProducerIdRequests
        {
            get; private set;
        }
        public int AddPartitionsRequests
        {
            get; private set;
        }
        public int EndTxnRequests
        {
            get; private set;
        }
        public Task InitProducerIdStarted => _initProducerIdStarted.Task;
        public Task EndTxnStarted => _endTxnStarted.Task;

        private readonly TaskCompletionSource _initProducerIdStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _endTxnStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool TryAcquireLease()
        {
            Interlocked.Increment(ref _leaseCount);
            return true;
        }

        public void ReleaseLease()
        {
            Interlocked.Decrement(ref _leaseCount);
        }
        public void BeginRetirement()
        {
        }
        public void CompleteRetirement()
        {
        }
        public ValueTask ConnectAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }
        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask<TResponse> SendAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            Volatile.Write(ref _leaseCountDuringRequest, LeaseCount);
            if (request is AddPartitionsToTxnRequest)
            {
                AddPartitionsApiVersion = apiVersion;
            }

            if (request is InitProducerIdRequest && initProducerIdWaitsForCancellation)
            {
                InitProducerIdRequests++;
                _initProducerIdStarted.TrySetResult();
                return WaitForCancellationAsync<TResponse>(cancellationToken);
            }

            if (request is EndTxnRequest waitingEndTxnRequest && endTxnWaitsForCancellation)
            {
                EndTxnRequests++;
                CapturedEndTxnRequest = waitingEndTxnRequest;
                _endTxnStarted.TrySetResult();
                return WaitForCancellationAsync<TResponse>(cancellationToken);
            }

            if (request is FindCoordinatorRequest && findCoordinatorFailsAfterCancellation)
            {
                FindCoordinatorRequests++;
                return FailAfterCancellationAsync<TResponse>(cancellationToken);
            }

            if (request is FindCoordinatorRequest delayedFindCoordinatorRequest
                && findCoordinatorDelayMs > 0)
            {
                return CreateDelayedFindCoordinatorResponseAsync<TResponse>(
                    delayedFindCoordinatorRequest,
                    cancellationToken);
            }

            if (request is not (InitProducerIdRequest or EndTxnRequest)
                && TryTakeTransportFailure(request, out Exception transportFailure))
            {
                return ValueTask.FromException<TResponse>(transportFailure);
            }

            IKafkaResponse response = request switch
            {
                EndTxnRequest endTxnRequest => CreateEndTxnResponse(endTxnRequest),
                InitProducerIdRequest => CreateInitProducerIdResponse(),
                FindCoordinatorRequest findCoordinatorRequest => CreateFindCoordinatorResponse(findCoordinatorRequest),
                AddPartitionsToTxnRequest addPartitionsRequest => CreateAddPartitionsResponse(addPartitionsRequest),
                // Transport-failure retries refresh metadata between attempts.
                MetadataRequest => new MetadataResponse
                {
                    Brokers = [new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }],
                    Topics = []
                },
                _ => throw new NotSupportedException()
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
            if (request is InitProducerIdRequest && initProducerIdWaitsBeforeWriteForCancellation)
            {
                InitProducerIdRequests++;
                _initProducerIdStarted.TrySetResult();
                return WaitForCancellationAsync<TResponse>(cancellationToken);
            }

            if (request is EndTxnRequest endTxnRequest && endTxnWaitsBeforeWriteForCancellation)
            {
                EndTxnRequests++;
                CapturedEndTxnRequest = endTxnRequest;
                _endTxnStarted.TrySetResult();
                return WaitForCancellationAsync<TResponse>(cancellationToken);
            }

            if (request is EndTxnRequest lateFailingEndTxnRequest && endTxnFailsAfterCancellation)
            {
                EndTxnRequests++;
                CapturedEndTxnRequest = lateFailingEndTxnRequest;
                _endTxnStarted.TrySetResult();
                return FailAfterCancellationAsync<TResponse>(cancellationToken);
            }

            // Write-observed requests fail either before the write started (connection setup or
            // a reset on the first byte) or after it (response never arrives), which decides how
            // the producer must treat an exhausted retry budget.
            bool failsAfterWrite = request is EndTxnRequest && endTxnFailsAfterWrite
                || request is InitProducerIdRequest && initProducerIdFailsAfterWrite;
            if (!failsAfterWrite && TryTakeTransportFailure(request, out Exception failureBeforeWrite))
            {
                return ValueTask.FromException<TResponse>(failureBeforeWrite);
            }

            requestWriteStarted();
            if (failsAfterWrite && TryTakeTransportFailure(request, out Exception failureAfterWrite))
            {
                return ValueTask.FromException<TResponse>(failureAfterWrite);
            }

            return SendAsync<TRequest, TResponse>(request, apiVersion, cancellationToken);
        }

        private static async ValueTask<TResponse> WaitForCancellationAsync<TResponse>(
            CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return default!;
        }

        /// <summary>
        /// A socket that reports its failure only after the request's token has already fired:
        /// the retry loop then observes the transport exception, not an
        /// <see cref="OperationCanceledException"/>, with the budget (or the caller) already cancelled.
        /// </summary>
        private static async ValueTask<TResponse> FailAfterCancellationAsync<TResponse>(
            CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            throw new SocketException((int)SocketError.ConnectionReset);
        }

        private async ValueTask<TResponse> CreateDelayedFindCoordinatorResponseAsync<TResponse>(
            FindCoordinatorRequest request,
            CancellationToken cancellationToken)
            where TResponse : IKafkaResponse
        {
            await Task.Delay(findCoordinatorDelayMs, cancellationToken).ConfigureAwait(false);
            return (TResponse)(IKafkaResponse)CreateFindCoordinatorResponse(request);
        }

        private FindCoordinatorResponse CreateFindCoordinatorResponse(FindCoordinatorRequest request)
        {
            FindCoordinatorRequests++;
            transactionClock?.Advance(findCoordinatorAdvanceMs);
            if (FindCoordinatorRequests <= emptyCoordinatorResponsesBeforeSuccess)
            {
                return new FindCoordinatorResponse { Coordinators = [] };
            }

            return new FindCoordinatorResponse
            {
                Coordinators =
                [
                    new Coordinator
                    {
                        Key = request.Key,
                        NodeId = CoordinatorNodeId,
                        Host = "localhost",
                        Port = 9092 + CoordinatorNodeId - 1,
                        ErrorCode = FindCoordinatorRequests <= coordinatorRetriableFailuresBeforeSuccess
                            ? ErrorCode.CoordinatorNotAvailable
                            : findCoordinatorError
                    }
                ]
            };
        }

        public Action? BeforeInitProducerIdResponse
        {
            get; set;
        }

        private InitProducerIdResponse CreateInitProducerIdResponse()
        {
            BeforeInitProducerIdResponse?.Invoke();
            InitProducerIdRequests++;
            transactionClock?.Advance(initProducerIdAdvanceMs);
            return new InitProducerIdResponse
            {
                ErrorCode = InitProducerIdRequests <= initProducerIdRetriableFailuresBeforeSuccess
                    ? ErrorCode.CoordinatorLoadInProgress
                    : ErrorCode.None,
                ProducerId = producerId,
                ProducerEpoch = producerEpoch
            };
        }

        public Func<int, int, ErrorCode>? AddPartitionsError
        {
            get; set;
        }
        public Func<int, ErrorCode>? AddPartitionsTopLevelError
        {
            get; set;
        }
        public short? AddPartitionsApiVersion
        {
            get; private set;
        }

        private AddPartitionsToTxnResponse CreateAddPartitionsResponse(AddPartitionsToTxnRequest request)
        {
            AddPartitionsRequests++;
            int requestNumber = AddPartitionsRequests;
            if (AddPartitionsTopLevelError?.Invoke(requestNumber) is { } topLevelError
                && topLevelError != ErrorCode.None)
            {
                return new AddPartitionsToTxnResponse { ErrorCode = topLevelError, Results = [] };
            }

            ErrorCode errorCode = requestNumber <= addPartitionsRetriableFailuresBeforeSuccess
                ? addPartitionsRetriableError
                : ErrorCode.None;
            Func<int, int, ErrorCode>? partitionError = AddPartitionsError;
            return new AddPartitionsToTxnResponse
            {
                Results = request.Topics.Select(topic => new AddPartitionsToTxnTopicResult
                {
                    Name = topic.Name,
                    Partitions = topic.Partitions.Select(partition => new AddPartitionsToTxnPartitionResult
                    {
                        PartitionIndex = partition,
                        ErrorCode = partitionError?.Invoke(requestNumber, partition) ?? errorCode
                    }).ToArray()
                }).ToArray()
            };
        }

        public Action? BeforeEndTxnResponse
        {
            get; set;
        }

        private EndTxnResponse CreateEndTxnResponse(EndTxnRequest request)
        {
            BeforeEndTxnResponse?.Invoke();
            EndTxnRequests++;
            CapturedEndTxnRequest = request;
            transactionClock?.Advance(endTxnAdvanceMs);
            return new EndTxnResponse
            {
                ErrorCode = EndTxnRequests <= endTxnRetriableFailuresBeforeSuccess
                    ? ErrorCode.CoordinatorLoadInProgress
                    : endTxnError,
                ProducerId = preparedState.ProducerId,
                ProducerEpoch = (short)(preparedState.ProducerEpoch + 1)
            };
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

        public ValueTask<PipelinedResponse<TResponse>> SendPipelinedAfterWriteAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            if (request is not EndTxnRequest endTxnRequest)
            {
                throw new NotSupportedException();
            }

            Volatile.Write(ref _leaseCountDuringRequest, LeaseCount);
            _pipelinedResponseSource.SetResult(CreateEndTxnResponse(endTxnRequest));
            return ValueTask.FromResult(new PipelinedResponse<TResponse>(
                (IPipelinedResponseSource<TResponse>)(object)_pipelinedResponseSource,
                token: 0));
        }

        public ValueTask<PipelinedResponse<TResponse>>
            SendPipelinedWithWriteObservationAfterWriteAsync<TRequest, TResponse>(
                TRequest request,
                short apiVersion,
                Action requestWriteStarted,
                CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            requestWriteStarted();
            return SendPipelinedAfterWriteAsync<TRequest, TResponse>(
                request,
                apiVersion,
                cancellationToken);
        }

        public ValueTask<PipelinedResponse<TResponse>>
            SendPipelinedWithCallerTimeoutAfterWriteAsync<TRequest, TResponse>(
                TRequest request,
                short apiVersion,
                CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }
    }

    private sealed class FakeTransactionClock
    {
        private long _milliseconds;

        public long GetMilliseconds()
        {
            return Volatile.Read(ref _milliseconds);
        }

        public void Advance(int milliseconds)
        {
            Interlocked.Add(ref _milliseconds, milliseconds);
        }
    }

    private sealed class TrackingResponseSource<TResponse> : IPipelinedResponseSource<TResponse>
    {
        private TResponse? _response;

        public int AbandonCalls
        {
            get; private set;
        }

        public void SetResult(TResponse response)
        {
            _response = response;
        }

        public TResponse GetResult(short token)
        {
            return _response!;
        }

        public ValueTaskSourceStatus GetStatus(short token)
        {
            return ValueTaskSourceStatus.Succeeded;
        }

        public void OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            continuation(state);
        }

        public void Abandon(short token)
        {
            AbandonCalls++;
        }
    }
}
