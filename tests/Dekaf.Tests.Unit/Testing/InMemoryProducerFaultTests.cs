using System.Buffers;
using System.Text;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

public sealed class InMemoryProducerFaultTests
{
    [Test]
    public async Task Produce_EmptyPlanCompletesSynchronously()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders");
        await using var producer = new InMemoryProducer<string, string>(cluster);

        ValueTask<RecordMetadata> produce = producer.ProduceAsync("orders", "k", "v");
        await Assert.That(produce.IsCompletedSuccessfully).IsTrue();
        _ = await produce;

        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        ValueTask<RecordMetadata> transactionProduce = transaction.ProduceAsync("orders", "k", "v");
        await Assert.That(transactionProduce.IsCompletedSuccessfully).IsTrue();
        _ = await transactionProduce;
    }

    [Test]
    public async Task Produce_UnrelatedPersistentFaultsRemainOnFastPath()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders");
        cluster.FaultPlan.FailPersistently(
            new KafkaFaultScope(KafkaFaultOperation.Fetch, "orders", partition: 0),
            new InvalidOperationException("consumer only"));
        cluster.FaultPlan.FailPersistently(
            new KafkaFaultScope(KafkaFaultOperation.Produce, "other-topic"),
            new InvalidOperationException("other topic"));
        cluster.FaultPlan.FailPersistently(
            new KafkaFaultScope(KafkaFaultOperation.TransactionProduce, "other-topic"),
            new InvalidOperationException("other transaction topic"));
        await using var producer = new InMemoryProducer<string, string>(cluster);

        ValueTask<RecordMetadata> produce = producer.ProduceAsync("orders", "k", "v");
        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        ValueTask<RecordMetadata> transactionProduce = transaction.ProduceAsync("orders", "k", "v");

        await Assert.That(produce.IsCompletedSuccessfully).IsTrue();
        await Assert.That(transactionProduce.IsCompletedSuccessfully).IsTrue();
        await Assert.That((await produce).Offset).IsEqualTo(0);
        await Assert.That((await transactionProduce).Offset).IsEqualTo(1);
        await Assert.That(cluster.FaultPlan.Count).IsEqualTo(3);
    }

    [Test]
    public async Task Produce_FaultsHonorScopeOccurrenceAndRetryBoundaries()
    {
        var plan = new KafkaFaultPlan();
        var cluster = new InMemoryKafkaCluster(plan);
        cluster.CreateTopic("orders", partitionCount: 2);
        var producer = new InMemoryProducer<string, string>(cluster);
        var retriable = new ProduceException(ErrorCode.NotLeaderOrFollower, "retry");
        var nonRetriable = new ProduceException(ErrorCode.MessageTooLarge, "reject");
        var scope = new KafkaFaultScope(KafkaFaultOperation.Produce, "orders", partition: 1);
        plan.Fail(scope, retriable);
        plan.Fail(scope, nonRetriable);

        ProduceException? first = await Assert.ThrowsAsync<ProduceException>(() => ProduceToPartitionAsync(producer, 1));
        ProduceException? second = await Assert.ThrowsAsync<ProduceException>(() => ProduceToPartitionAsync(producer, 1));
        RecordMetadata otherPartition = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = "orders",
            Partition = 0,
            Key = "k",
            Value = "other"
        });
        RecordMetadata recovered = await ProduceToPartitionAsync(producer, 1);

        await Assert.That(first).IsSameReferenceAs(retriable);
        await Assert.That(first!.IsRetriable).IsTrue();
        await Assert.That(second).IsSameReferenceAs(nonRetriable);
        await Assert.That(second!.IsRetriable).IsFalse();
        await Assert.That(otherPartition.Partition).IsEqualTo(0);
        await Assert.That(recovered.Partition).IsEqualTo(1);
        await Assert.That(cluster.ReadRecords("orders", 1)).Count().IsEqualTo(1);
    }

    [Test]
    public async Task Produce_PartitionScopedFaultMatchesResolvedRoundRobinPartition()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders", partitionCount: 2);
        var producer = new InMemoryProducer<string, string>(cluster);
        var failure = new InvalidOperationException("partition zero");
        cluster.FaultPlan.Fail(
            new KafkaFaultScope(KafkaFaultOperation.Produce, "orders", partition: 0),
            failure);

        InvalidOperationException? actual = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            producer.ProduceAsync("orders", key: null, "first").AsTask());
        RecordMetadata recovered = await producer.ProduceAsync("orders", key: null, "second");

        await Assert.That(actual).IsSameReferenceAs(failure);
        await Assert.That(recovered.Partition).IsEqualTo(1);
    }

    [Test]
    public async Task Produce_TopicDeletedDuringPartitionFaultPauseFailsAsUnknownPartition()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders", partitionCount: 2);
        var producer = new InMemoryProducer<string, string>(cluster);
        KafkaFaultBarrier barrier = cluster.FaultPlan.PauseNext(
            new KafkaFaultScope(KafkaFaultOperation.Produce, "orders", partition: 1));
        var message = new ProducerMessage<string, string>
        {
            Topic = "orders",
            Partition = 1,
            Key = "k",
            Value = "v"
        };

        Task<RecordMetadata> pending = producer.ProduceAsync(message).AsTask();
        await barrier.WaitUntilEnteredAsync();
        await Assert.That(cluster.DeleteTopic("orders")).IsTrue();
        await Assert.That(barrier.Release()).IsTrue();

        ProduceException? failure = await Assert.ThrowsAsync<ProduceException>(() => pending);
        await Assert.That(failure!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(failure.Topic).IsEqualTo("orders");
        await Assert.That(failure.Partition).IsEqualTo(1);

        RecordMetadata recovered = await producer.ProduceAsync("orders", "k", "recovered");
        await Assert.That(recovered.Offset).IsEqualTo(0);
    }

    [Test]
    public async Task Produce_LegacyFailureTakesPriorityWithoutConsumingScript()
    {
        var plan = new KafkaFaultPlan();
        var cluster = new InMemoryKafkaCluster(plan);
        var producer = new InMemoryProducer<string, string>(cluster);
        var legacy = new InvalidOperationException("legacy");
        var scripted = new TimeoutException("scripted");
        cluster.FailProduces("orders", legacy);
        plan.Fail(new KafkaFaultScope(KafkaFaultOperation.Produce, "orders"), scripted);

        InvalidOperationException? first = await Assert.ThrowsAsync<InvalidOperationException>(
            () => producer.ProduceAsync("orders", "k", "v").AsTask());
        cluster.ClearProduceFailure("orders");
        TimeoutException? second = await Assert.ThrowsAsync<TimeoutException>(
            () => producer.ProduceAsync("orders", "k", "v").AsTask());

        await Assert.That(first).IsSameReferenceAs(legacy);
        await Assert.That(second).IsSameReferenceAs(scripted);
    }

    [Test]
    public async Task FireAsync_ConsumesFaultWithoutSurfacingDeliveryFailure()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        cluster.FaultPlan.Fail(
            new KafkaFaultScope(KafkaFaultOperation.Produce, "events"),
            new InvalidOperationException("delivery failed"));

        await producer.FireAsync("events", "k", "first");
        RecordMetadata metadata = await producer.ProduceAsync("events", "k", "second");

        await Assert.That(metadata.Offset).IsEqualTo(0);
        await Assert.That(cluster.ReadRecords("events")).Count().IsEqualTo(1);
    }

    [Test]
    public async Task ProduceBarrier_CancellationDoesNotAppendAndRetryRecovers()
    {
        var plan = new KafkaFaultPlan();
        var cluster = new InMemoryKafkaCluster(plan);
        var producer = new InMemoryProducer<string, string>(cluster);
        KafkaFaultBarrier barrier = plan.PauseNext(
            new KafkaFaultScope(KafkaFaultOperation.Produce, "orders", partition: 0));
        using var cancellation = new CancellationTokenSource();
        var message = new ProducerMessage<string, string>
        {
            Topic = "orders",
            Partition = 0,
            Key = "k",
            Value = "v"
        };

        Task<RecordMetadata> pending = producer.ProduceAsync(message, cancellation.Token).AsTask();
        await barrier.WaitUntilEnteredAsync();
        cancellation.Cancel();

        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => pending);
        await Assert.That(barrier.Release()).IsTrue();
        await Assert.That(cluster.ReadRecords("orders")).IsEmpty();
        RecordMetadata recovered = await producer.ProduceAsync(message);
        await Assert.That(recovered.Offset).IsEqualTo(0);
    }

    [Test]
    public async Task InitTransactions_OneShotFailureAllowsRetry()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        var failure = new KafkaTimeoutException("coordinator unavailable");
        cluster.FaultPlan.Fail(
            new KafkaFaultScope(KafkaFaultOperation.InitializeTransactions),
            failure);

        KafkaTimeoutException? actual = await Assert.ThrowsAsync<KafkaTimeoutException>(
            () => producer.InitTransactionsAsync().AsTask());
        await producer.InitTransactionsAsync();

        await Assert.That(actual).IsSameReferenceAs(failure);
    }

    [Test]
    public async Task TransactionProduce_FailureIsScopedAndRequiresAbort()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders", partitionCount: 2);
        var producer = new InMemoryProducer<string, string>(cluster);
        var failure = new ProduceException(ErrorCode.NotLeaderOrFollower, "retry transaction produce");
        cluster.FaultPlan.Fail(
            new KafkaFaultScope(KafkaFaultOperation.TransactionProduce, "orders", partition: 1),
            failure);
        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        var message = new ProducerMessage<string, string>
        {
            Topic = "orders",
            Partition = 1,
            Key = "k",
            Value = "v"
        };

        ProduceException? actual = await Assert.ThrowsAsync<ProduceException>(
            () => transaction.ProduceAsync(message).AsTask());
        AbortableTransactionException? commit = await Assert.ThrowsAsync<AbortableTransactionException>(
            () => transaction.CommitAsync().AsTask());
        await transaction.AbortAsync();

        await using ITransaction<string, string> next = producer.BeginTransaction();
        RecordMetadata recovered = await next.ProduceAsync(message);
        await next.CommitAsync();

        await Assert.That(actual).IsSameReferenceAs(failure);
        await Assert.That(commit!.ErrorCode).IsEqualTo(ErrorCode.NotLeaderOrFollower);
        await Assert.That(commit.InnerException).IsSameReferenceAs(failure);
        await Assert.That(recovered.Partition).IsEqualTo(1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task TransactionProduce_SerializationErrorOrCancellationLeavesTheTransactionOpen(bool cancelled)
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders", partitionCount: 1);
        var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.ProduceAsync("orders", "k", "kept");
        if (cancelled)
        {
            await Assert.That(async () => await transaction.ProduceAsync("orders", "k", "v", new CancellationToken(canceled: true)))
                .Throws<OperationCanceledException>();
        }
        else
        {
            cluster.FaultPlan.Fail(
                new KafkaFaultScope(KafkaFaultOperation.TransactionProduce, "orders"),
                new SerializationException("Cannot serialize."));
            await Assert.That(async () => await transaction.ProduceAsync("orders", "k", "v"))
                .Throws<SerializationException>();
        }

        await transaction.CommitAsync();
    }

    [Test]
    public async Task TransactionProduce_InvalidTopicNameRequiresAbort()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.ProduceAsync("orders", "k", "v");
        await Assert.That(async () => await transaction.ProduceAsync("bad name!", "k", "lost"))
            .Throws<ProduceException>();

        AbortableTransactionException? commit = await Assert.That(async () => await transaction.CommitAsync())
            .Throws<AbortableTransactionException>();
        await Assert.That(commit!.ErrorCode).IsEqualTo(ErrorCode.InvalidTopicException);
        await transaction.AbortAsync();
    }

    [Test]
    public async Task TransactionProduce_TwoFailuresInFlight_CommitReportsTheFirst()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders", partitionCount: 1);
        cluster.CreateTopic("payments", partitionCount: 1);
        var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        KafkaFaultBarrier barrier = cluster.FaultPlan.PauseNext(
            new KafkaFaultScope(KafkaFaultOperation.TransactionProduce, "orders"));
        var first = new ProduceException(ErrorCode.NotLeaderOrFollower, "first");
        cluster.FaultPlan.Fail(new KafkaFaultScope(KafkaFaultOperation.TransactionProduce, "payments"), first);
        var message = new ProducerMessage<string, string> { Topic = "orders", Partition = 0, Key = "k", Value = "v" };

        Task<RecordMetadata> pending = transaction.ProduceAsync(message).AsTask();
        await barrier.WaitUntilEnteredAsync();
        await Assert.That(async () => await transaction.ProduceAsync("payments", "k", "v")).Throws<ProduceException>();
        await Assert.That(cluster.DeleteTopic("orders")).IsTrue();
        await Assert.That(barrier.Release()).IsTrue();
        await Assert.That(async () => await pending).Throws<KafkaException>();

        AbortableTransactionException? commit = await Assert.That(async () => await transaction.CommitAsync())
            .Throws<AbortableTransactionException>();
        await Assert.That(commit!.InnerException).IsSameReferenceAs(first);
        await transaction.AbortAsync();
    }

    [Test]
    public async Task TransactionProduce_FailureIsStillReportedAfterAFailedAbort()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        var first = new ProduceException(ErrorCode.NotLeaderOrFollower, "first");
        var abortFailure = new AbortableTransactionException(ErrorCode.TransactionAbortable, "abort failed");
        cluster.FaultPlan.Fail(new KafkaFaultScope(KafkaFaultOperation.TransactionProduce, "orders"), first);
        cluster.FaultPlan.Fail(new KafkaFaultScope(KafkaFaultOperation.AbortTransaction), abortFailure);
        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();

        await Assert.That(async () => await transaction.ProduceAsync("orders", "k", "v")).Throws<ProduceException>();
        AbortableTransactionException? abort = await Assert.That(async () => await transaction.AbortAsync())
            .Throws<AbortableTransactionException>();
        AbortableTransactionException? commit = await Assert.That(async () => await transaction.CommitAsync())
            .Throws<AbortableTransactionException>();

        await Assert.That(abort).IsSameReferenceAs(abortFailure);
        await Assert.That(commit!.InnerException).IsSameReferenceAs(first);
        await transaction.AbortAsync();
    }

    [Test]
    public async Task TransactionProduce_ClusterAuthorizationFailureIsFatal()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        cluster.FaultPlan.Fail(
            new KafkaFaultScope(KafkaFaultOperation.TransactionProduce, "orders"),
            new ProduceException(ErrorCode.ClusterAuthorizationFailed, "denied"));
        await producer.InitTransactionsAsync();
        ITransaction<string, string> transaction = producer.BeginTransaction();

        await Assert.That(async () => await transaction.ProduceAsync("orders", "k", "v")).Throws<ProduceException>();
        await Assert.That(() => producer.BeginTransaction()).Throws<FatalTransactionException>();
    }

    [Test]
    public async Task TransactionProduce_AbortableFailureRequiresAbortBeforeReuse()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        var abortable = new AbortableTransactionException(
            ErrorCode.TransactionAbortable,
            "abort required");
        cluster.FaultPlan.Fail(
            new KafkaFaultScope(KafkaFaultOperation.TransactionProduce, "orders"),
            abortable);
        await producer.InitTransactionsAsync();
        ITransaction<string, string> transaction = producer.BeginTransaction();

        AbortableTransactionException? initial = await Assert.ThrowsAsync<AbortableTransactionException>(() =>
            transaction.ProduceAsync("orders", "k", "v").AsTask());
        AbortableTransactionException? produce = await Assert.ThrowsAsync<AbortableTransactionException>(() =>
            transaction.ProduceAsync("orders", "k", "retry").AsTask());
        AbortableTransactionException? offsets = await Assert.ThrowsAsync<AbortableTransactionException>(() =>
            transaction.SendOffsetsToTransactionAsync(
                [new TopicPartitionOffset("orders", 0, 1)],
                "billing").AsTask());
        AbortableTransactionException? prepare = await Assert.ThrowsAsync<AbortableTransactionException>(() =>
            transaction.PrepareAsync().AsTask());
        AbortableTransactionException? commit = await Assert.ThrowsAsync<AbortableTransactionException>(() =>
            transaction.CommitAsync().AsTask());

        await Assert.That(initial).IsSameReferenceAs(abortable);
        await Assert.That(produce).IsSameReferenceAs(abortable);
        await Assert.That(offsets).IsSameReferenceAs(abortable);
        await Assert.That(prepare).IsSameReferenceAs(abortable);
        await Assert.That(commit).IsSameReferenceAs(abortable);

        await transaction.AbortAsync();
        await using ITransaction<string, string> recovered = producer.BeginTransaction();
        await recovered.AbortAsync();
    }

    [Test]
    public async Task TransactionProduce_PausedMutationRejectsCommitUntilAppendCompletes()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        ITransaction<string, string> transaction = producer.BeginTransaction();
        KafkaFaultBarrier barrier = cluster.FaultPlan.PauseNext(
            new KafkaFaultScope(KafkaFaultOperation.TransactionProduce, "orders"));

        Task<RecordMetadata> pendingProduce = transaction.ProduceAsync("orders", "k", "v").AsTask();
        await barrier.WaitUntilEnteredAsync();
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            transaction.CommitAsync().AsTask());
        await Assert.That(barrier.Release()).IsTrue();
        _ = await pendingProduce;
        await transaction.CommitAsync();

        await Assert.That(cluster.ReadRecords("orders")).Count().IsEqualTo(1);
    }

    [Test]
    public async Task TransactionOffsets_PausedMutationRejectsAbortUntilMutationCompletes()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        ITransaction<string, string> transaction = producer.BeginTransaction();
        KafkaFaultBarrier barrier = cluster.FaultPlan.PauseNext(
            new KafkaFaultScope(KafkaFaultOperation.SendOffsetsToTransaction, groupId: "billing"));

        Task pendingOffsets = transaction.SendOffsetsToTransactionAsync(
            [new TopicPartitionOffset("orders", 0, 17)],
            "billing").AsTask();
        await barrier.WaitUntilEnteredAsync();
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            transaction.AbortAsync().AsTask());
        await Assert.That(barrier.Release()).IsTrue();
        await pendingOffsets;
        await transaction.AbortAsync();

        await Assert.That(cluster.GetCommittedOffset("billing", new TopicPartition("orders", 0))).IsNull();
    }

    [Test]
    public async Task TransactionOperations_FailBeforeMutationAndRecoverWithoutDelays()
    {
        var plan = new KafkaFaultPlan();
        var cluster = new InMemoryKafkaCluster(plan);
        var producer = new InMemoryProducer<string, string>(cluster);
        var offsetFailure = new KafkaTimeoutException("offset send failed");
        var commitFailure = new KafkaTimeoutException("commit failed");
        var abortFailure = new KafkaTimeoutException("abort failed");
        plan.Fail(
            new KafkaFaultScope(KafkaFaultOperation.SendOffsetsToTransaction, groupId: "billing"),
            offsetFailure);
        plan.Fail(new KafkaFaultScope(KafkaFaultOperation.CommitTransaction), commitFailure);
        plan.Fail(new KafkaFaultScope(KafkaFaultOperation.AbortTransaction), abortFailure);

        await producer.InitTransactionsAsync();
        await using (ITransaction<string, string> transaction = producer.BeginTransaction())
        {
            TopicPartitionOffset[] offsets = new[] { new TopicPartitionOffset("orders", 0, 17) };
            KafkaTimeoutException? actualOffsetFailure = await Assert.ThrowsAsync<KafkaTimeoutException>(
                () => transaction.SendOffsetsToTransactionAsync(offsets, "billing").AsTask());
            await transaction.SendOffsetsToTransactionAsync(offsets, "billing");
            KafkaTimeoutException? actualCommitFailure = await Assert.ThrowsAsync<KafkaTimeoutException>(
                () => transaction.CommitAsync().AsTask());

            await Assert.That(actualOffsetFailure).IsSameReferenceAs(offsetFailure);
            await Assert.That(actualCommitFailure).IsSameReferenceAs(commitFailure);
            await Assert.That(cluster.GetCommittedOffset("billing", new TopicPartition("orders", 0))).IsNull();
            await transaction.CommitAsync();
        }

        await Assert.That(cluster.GetCommittedOffset("billing", new TopicPartition("orders", 0))).IsEqualTo(17);

        await using (ITransaction<string, string> transaction = producer.BeginTransaction())
        {
            KafkaTimeoutException? actualAbortFailure = await Assert.ThrowsAsync<KafkaTimeoutException>(
                () => transaction.AbortAsync().AsTask());
            await Assert.That(actualAbortFailure).IsSameReferenceAs(abortFailure);
            await transaction.AbortAsync();
        }

        await using ITransaction<string, string> recoveredTransaction = producer.BeginTransaction();
        await recoveredTransaction.AbortAsync();
    }

    [Test]
    public async Task TransactionalRecords_AreVisibleOnlyAfterCommitAndNeverAfterAbort()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);

        await producer.InitTransactionsAsync();
        await using (ITransaction<string, string> committed = producer.BeginTransaction())
        {
            _ = await committed.ProduceAsync("orders", "k", "committed");
            await Assert.That(cluster.ReadRecords("orders")).IsEmpty();
            await committed.CommitAsync();
        }

        await using (ITransaction<string, string> aborted = producer.BeginTransaction())
        {
            _ = await aborted.ProduceAsync("orders", "k", "aborted");
            await Assert.That(cluster.ReadRecords("orders")).Count().IsEqualTo(1);
            await aborted.AbortAsync();
        }

        await using var ordinaryProducer = new InMemoryProducer<string, string>(cluster);
        _ = await ordinaryProducer.ProduceAsync("orders", "k", "ordinary");
        IReadOnlyList<InMemoryRecord> visible = cluster.ReadRecords("orders");

        await Assert.That(visible.Select(static record => Encoding.UTF8.GetString(record.Value)))
            .IsEquivalentTo(["committed", "ordinary"]);
        await Assert.That(visible.Select(static record => record.Offset))
            .IsEquivalentTo([0L, 4L]);

        await using var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "group",
                AutoOffsetReset = AutoOffsetReset.Earliest,
                IsolationLevel = IsolationLevel.ReadCommitted
            });
        consumer.Subscribe("orders");
        ConsumeResult<string, string>? first = await consumer.ConsumeOneAsync(TimeSpan.Zero);
        ConsumeResult<string, string>? second = await consumer.ConsumeOneAsync(TimeSpan.Zero);

        await Assert.That(first!.Value.Offset).IsEqualTo(0);
        await Assert.That(second!.Value.Offset).IsEqualTo(4);
    }

    [Test]
    public async Task ProducerProduce_RejectsSendOutsideActiveTransaction()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        ITransaction<string, string> transaction = producer.BeginTransaction();

        _ = await Assert.ThrowsAsync<TransactionException>(() =>
            producer.ProduceAsync("orders", "k", "outside").AsTask());
        await transaction.AbortAsync();
        await using var ordinaryProducer = new InMemoryProducer<string, string>(cluster);
        RecordMetadata metadata = await ordinaryProducer.ProduceAsync("orders", "k", "after");

        await Assert.That(metadata.Offset).IsEqualTo(0);
    }

    [Test]
    public async Task ReadRecords_StopsAtOngoingTransactionBoundary()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        _ = await producer.ProduceAsync("orders", "k", "before");
        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        _ = await transaction.ProduceAsync("orders", "k", "pending");
        var otherProducer = new InMemoryProducer<string, string>(cluster);
        _ = await otherProducer.ProduceAsync("orders", "k", "after");

        IReadOnlyList<InMemoryRecord> blocked = cluster.ReadRecords("orders");
        await Assert.That(blocked.Select(static record => record.Offset)).IsEquivalentTo([0L]);

        await transaction.CommitAsync();
        IReadOnlyList<InMemoryRecord> committed = cluster.ReadRecords("orders");
        await Assert.That(committed.Select(static record => record.Offset))
            .IsEquivalentTo([0L, 1L, 2L]);
    }

    [Test]
    public async Task Consumer_DefaultIsolationReadsOngoingTransactionAndFollowingRecords()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders");
        await using var transactionalProducer = new InMemoryProducer<string, string>(cluster);
        await transactionalProducer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = transactionalProducer.BeginTransaction();
        _ = await transaction.ProduceAsync("orders", "k", "pending");
        await using var ordinaryProducer = new InMemoryProducer<string, string>(cluster);
        _ = await ordinaryProducer.ProduceAsync("orders", "k", "following");
        await using var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions { AutoOffsetReset = AutoOffsetReset.Earliest });
        consumer.Assign(new TopicPartition("orders", 0));

        ConsumeResult<string, string>? pending = await consumer.ConsumeOneAsync(TimeSpan.Zero);
        ConsumeResult<string, string>? following = await consumer.ConsumeOneAsync(TimeSpan.Zero);

        await Assert.That(pending).IsNotNull();
        await Assert.That(pending!.Value.Value).IsEqualTo("pending");
        await Assert.That(following).IsNotNull();
        await Assert.That(following!.Value.Value).IsEqualTo("following");
    }

    [Test]
    public async Task Consumer_ReadCommittedStopsUntilTransactionCompletes()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders");
        await using var transactionalProducer = new InMemoryProducer<string, string>(cluster);
        await transactionalProducer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = transactionalProducer.BeginTransaction();
        _ = await transaction.ProduceAsync("orders", "k", "pending");
        await using var ordinaryProducer = new InMemoryProducer<string, string>(cluster);
        _ = await ordinaryProducer.ProduceAsync("orders", "k", "following");
        await using var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                AutoOffsetReset = AutoOffsetReset.Earliest,
                IsolationLevel = IsolationLevel.ReadCommitted
            });
        consumer.Assign(new TopicPartition("orders", 0));

        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.Zero)).IsNull();

        await transaction.CommitAsync();

        ConsumeResult<string, string>? pending = await consumer.ConsumeOneAsync(TimeSpan.Zero);
        ConsumeResult<string, string>? following = await consumer.ConsumeOneAsync(TimeSpan.Zero);
        await Assert.That(pending).IsNotNull();
        await Assert.That(pending!.Value.Value).IsEqualTo("pending");
        await Assert.That(following).IsNotNull();
        await Assert.That(following!.Value.Value).IsEqualTo("following");
    }

    [Test]
    public async Task TransactionDispose_AbortFaultIsBestEffortAndReleasesProducerSlot()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        ITransaction<string, string> transaction = producer.BeginTransaction();
        cluster.FaultPlan.Fail(
            new KafkaFaultScope(KafkaFaultOperation.AbortTransaction),
            new InvalidOperationException("injected abort failure"));

        await transaction.DisposeAsync();

        await using ITransaction<string, string> recovered = producer.BeginTransaction();
        await recovered.AbortAsync();
    }

    [Test]
    public async Task ProducerDispose_ClaimsLifecycleBeforeAwaitingTransactionAbort()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        _ = producer.BeginTransaction();
        KafkaFaultBarrier barrier = cluster.FaultPlan.PauseNext(
            new KafkaFaultScope(KafkaFaultOperation.AbortTransaction));

        Task pendingDispose = producer.DisposeAsync().AsTask();
        await barrier.WaitUntilEnteredAsync();
        await Assert.That(() => producer.BeginTransaction()).Throws<ObjectDisposedException>();
        await Assert.That(barrier.Release()).IsTrue();
        await pendingDispose;
        _ = await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            producer.ProduceAsync("orders", "k", "v").AsTask());
    }

    [Test]
    public async Task ProducerDispose_WaitsForPausedOffsetsBeforeAbortingTransaction()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        ITransaction<string, string> transaction = producer.BeginTransaction();
        KafkaFaultBarrier barrier = cluster.FaultPlan.PauseNext(
            new KafkaFaultScope(KafkaFaultOperation.SendOffsetsToTransaction, groupId: "billing"));
        Task pendingOffsets = transaction.SendOffsetsToTransactionAsync(
            [new TopicPartitionOffset("orders", 0, 17)],
            "billing").AsTask();

        await barrier.WaitUntilEnteredAsync();
        Task pendingDispose = producer.DisposeAsync().AsTask();
        await Assert.That(pendingDispose.IsCompleted).IsFalse();
        await Assert.That(barrier.Release()).IsTrue();
        await pendingOffsets;
        await pendingDispose;

        await Assert.That(cluster.GetCommittedOffset("billing", new TopicPartition("orders", 0))).IsNull();
    }

    [Test]
    public async Task ProducerDispose_WaitsForPausedProduceBeforeAbortingTransaction()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        ITransaction<string, string> transaction = producer.BeginTransaction();
        KafkaFaultBarrier barrier = cluster.FaultPlan.PauseNext(
            new KafkaFaultScope(KafkaFaultOperation.TransactionProduce, "orders"));
        Task<RecordMetadata> pendingProduce = transaction.ProduceAsync("orders", "k", "v").AsTask();

        await barrier.WaitUntilEnteredAsync();
        Task pendingDispose = producer.DisposeAsync().AsTask();
        await Assert.That(pendingDispose.IsCompleted).IsFalse();
        await Assert.That(barrier.Release()).IsTrue();
        _ = await pendingProduce;
        await pendingDispose;

        await Assert.That(cluster.ReadRecords("orders")).IsEmpty();
    }

    [Test]
    public async Task ProducerDispose_DoesNotAbortTransactionWhileCommitOwnsLifecycle()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        ITransaction<string, string> transaction = producer.BeginTransaction();
        _ = await transaction.ProduceAsync("orders", "k", "committed");
        KafkaFaultBarrier barrier = cluster.FaultPlan.PauseNext(
            new KafkaFaultScope(KafkaFaultOperation.CommitTransaction));
        Task pendingCommit = transaction.CommitAsync().AsTask();

        await barrier.WaitUntilEnteredAsync();
        Task pendingDispose = producer.DisposeAsync().AsTask();
        await Assert.That(pendingDispose.IsCompleted).IsFalse();
        await Assert.That(barrier.Release()).IsTrue();
        await pendingCommit;
        await pendingDispose;

        IReadOnlyList<InMemoryRecord> visible = cluster.ReadRecords("orders");
        await Assert.That(visible).Count().IsEqualTo(1);
        await Assert.That(Encoding.UTF8.GetString(visible[0].Value)).IsEqualTo("committed");
    }

    [Test]
    public async Task ProducerDispose_WaitsUntilCompletedTransactionIsUnpublished()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        ITransaction<string, string> transaction = producer.BeginTransaction();
        var completionPublished = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCompletion = new ManualResetEventSlim();
        Volatile.Write(
            ref producer.TransactionCompletionPublishedTestHook,
            () =>
            {
                completionPublished.TrySetResult();
                releaseCompletion.Wait();
            });

        try
        {
            var pendingCommit = Task.Run(() => transaction.CommitAsync().AsTask());
            await completionPublished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var disposeStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var pendingDispose = Task.Run(() =>
            {
                disposeStarted.TrySetResult();
                return producer.DisposeAsync().AsTask();
            });
            await disposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await Assert.That(pendingDispose.IsCompleted).IsFalse();
            releaseCompletion.Set();
            await pendingCommit.WaitAsync(TimeSpan.FromSeconds(5));
            await pendingDispose.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            Volatile.Write(
                ref producer.TransactionCompletionPublishedTestHook,
                null);
            releaseCompletion.Set();
            await producer.DisposeAsync();
        }
    }

    [Test]
    public async Task TransactionProduce_AfterCompletion_ReturnsFaultedValueTask()
    {
        var producer = new InMemoryProducer<string, string>(new InMemoryKafkaCluster());
        await producer.InitTransactionsAsync();
        ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.AbortAsync();

        ValueTask<RecordMetadata> componentwiseOperation = transaction.ProduceAsync("orders", "k", "v");
        ValueTask<RecordMetadata> messageOperation = transaction.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = "orders",
            Key = "k",
            Value = "v"
        });

        await Assert.That(componentwiseOperation.IsCompleted).IsTrue();
        await Assert.That(messageOperation.IsCompleted).IsTrue();
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => componentwiseOperation.AsTask());
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => messageOperation.AsTask());
    }

    [Test]
    public async Task TransactionProduce_SynchronousCancellation_ReturnsCanceledValueTask()
    {
        var producer = new InMemoryProducer<string, string>(new InMemoryKafkaCluster());
        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        ValueTask<RecordMetadata> componentwiseOperation = transaction.ProduceAsync(
            "orders",
            "k",
            "v",
            cancellation.Token);
        ValueTask<RecordMetadata> messageOperation = transaction.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = "orders",
            Key = "k",
            Value = "v"
        }, cancellation.Token);

        await Assert.That(componentwiseOperation.IsCompleted).IsTrue();
        await Assert.That(messageOperation.IsCompleted).IsTrue();
        await Assert.That(componentwiseOperation.AsTask().IsCanceled).IsTrue();
        await Assert.That(messageOperation.AsTask().IsCanceled).IsTrue();
    }

    [Test]
    public async Task TransactionProduce_SynchronousSerializationFailure_ReturnsFaultedValueTask()
    {
        var producer = new InMemoryProducer<string, string>(
            new InMemoryKafkaCluster(),
            Serializers.String,
            ThrowingSerializer<string>.Instance);
        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();

        ValueTask<RecordMetadata> componentwiseOperation = transaction.ProduceAsync("orders", "k", "v");
        ValueTask<RecordMetadata> messageOperation = transaction.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = "orders",
            Key = "k",
            Value = "v"
        });

        await Assert.That(componentwiseOperation.IsCompleted).IsTrue();
        await Assert.That(messageOperation.IsCompleted).IsTrue();
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => componentwiseOperation.AsTask());
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => messageOperation.AsTask());
    }

    [Test]
    public async Task TransactionCommit_RejectsStaleConsumerGroupMetadataWithoutCommittingOffsets()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders");
        await using var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions { GroupId = "billing" });
        consumer.Subscribe("orders");
        ConsumerGroupMetadata metadata = consumer.ConsumerGroupMetadata!;
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.SendOffsetsToTransactionAsync(
            [new TopicPartitionOffset("orders", 0, 17)],
            metadata);

        await using var replacement = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions { GroupId = "billing" });
        replacement.Subscribe("orders");

        FatalTransactionException? failure = await Assert.ThrowsAsync<FatalTransactionException>(
            () => transaction.CommitAsync().AsTask());
        FatalTransactionException? poisoned = await Assert.ThrowsAsync<FatalTransactionException>(
            () => producer.ProduceAsync("orders", "k", "v").AsTask());

        await Assert.That(failure!.ErrorCode).IsEqualTo(ErrorCode.IllegalGeneration);
        await Assert.That(poisoned).IsSameReferenceAs(failure);
        await Assert.That(() => producer.BeginTransaction()).Throws<FatalTransactionException>();
        await Assert.That(cluster.GetCommittedOffset("billing", new TopicPartition("orders", 0))).IsNull();
    }

    [Test]
    public async Task TransactionCommit_ValidatesMetadataFromEveryStagedOffsetSend()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders", partitionCount: 2);
        await using var firstConsumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions { GroupId = "billing" });
        firstConsumer.Subscribe("orders");
        ConsumerGroupMetadata staleMetadata = firstConsumer.ConsumerGroupMetadata!;
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.SendOffsetsToTransactionAsync(
            [new TopicPartitionOffset("orders", 0, 17)],
            staleMetadata);
        await using var secondConsumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions { GroupId = "billing" });
        secondConsumer.Subscribe("orders");
        await transaction.SendOffsetsToTransactionAsync(
            [new TopicPartitionOffset("orders", 1, 23)],
            secondConsumer.ConsumerGroupMetadata!);

        FatalTransactionException? failure = await Assert.ThrowsAsync<FatalTransactionException>(
            () => transaction.CommitAsync().AsTask());

        await Assert.That(failure!.ErrorCode).IsEqualTo(ErrorCode.IllegalGeneration);
        await Assert.That(cluster.GetCommittedOffset("billing", new TopicPartition("orders", 0))).IsNull();
        await Assert.That(cluster.GetCommittedOffset("billing", new TopicPartition("orders", 1))).IsNull();
    }

    [Test]
    public async Task TransactionCommit_RejectsMetadataFromRecreatedGroupWithReusedMemberId()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders");
        var options = new InMemoryConsumerOptions
        {
            GroupId = "billing",
            MemberId = "billing-worker"
        };
        var firstConsumer = new InMemoryConsumer<string, string>(cluster, options);
        firstConsumer.Subscribe("orders");
        ConsumerGroupMetadata staleMetadata = firstConsumer.ConsumerGroupMetadata!;
        await firstConsumer.DisposeAsync();
        await using var replacement = new InMemoryConsumer<string, string>(cluster, options);
        replacement.Subscribe("orders");
        ConsumerGroupMetadata currentMetadata = replacement.ConsumerGroupMetadata!;
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.SendOffsetsToTransactionAsync(
            [new TopicPartitionOffset("orders", 0, 17)],
            staleMetadata);

        FatalTransactionException? failure = await Assert.ThrowsAsync<FatalTransactionException>(
            () => transaction.CommitAsync().AsTask());

        await Assert.That(currentMetadata.MemberId).IsEqualTo(staleMetadata.MemberId);
        await Assert.That(currentMetadata.GenerationId).IsGreaterThan(staleMetadata.GenerationId);
        await Assert.That(failure!.ErrorCode).IsEqualTo(ErrorCode.IllegalGeneration);
        await Assert.That(cluster.GetCommittedOffset("billing", new TopicPartition("orders", 0))).IsNull();
    }

    [Test]
    public async Task ConsumerGroupMetadata_DoesNotAdoptReplacementGenerationWithReusedMemberId()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders");
        var options = new InMemoryConsumerOptions
        {
            GroupId = "billing",
            MemberId = "billing-worker"
        };
        var staleConsumer = new InMemoryConsumer<string, string>(cluster, options);
        staleConsumer.Subscribe("orders");
        int staleGeneration = staleConsumer.ConsumerGroupMetadata!.GenerationId;
        await staleConsumer.DisposeAsync();

        await using var replacement = new InMemoryConsumer<string, string>(cluster, options);
        replacement.Subscribe("orders");

        await Assert.That(staleConsumer.ConsumerGroupMetadata).IsNull();
        await Assert.That(replacement.ConsumerGroupMetadata!.GenerationId).IsGreaterThan(staleGeneration);
    }

    [Test]
    public async Task ConsumerGroupRegistration_DoesNotTransferAcrossDuplicateMemberIds()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders");
        var options = new InMemoryConsumerOptions
        {
            GroupId = "billing",
            MemberId = "billing-worker"
        };
        var displaced = new InMemoryConsumer<string, string>(cluster, options);
        displaced.Subscribe("orders");
        int displacedGeneration = displaced.ConsumerGroupMetadata!.GenerationId;
        await using var replacement = new InMemoryConsumer<string, string>(cluster, options);
        replacement.Subscribe("orders");
        int replacementGeneration = replacement.ConsumerGroupMetadata!.GenerationId;

        _ = displaced.Assignment;

        await Assert.That(displaced.ConsumerGroupMetadata).IsNull();
        await Assert.That(displaced.Assignment).IsEmpty();
        await Assert.That(replacementGeneration).IsGreaterThan(displacedGeneration);

        await displaced.DisposeAsync();
        IReadOnlySet<TopicPartition> replacementAssignment = replacement.Assignment;

        await Assert.That(replacementAssignment).Contains(new TopicPartition("orders", 0));
        await Assert.That(replacement.ConsumerGroupMetadata!.GenerationId)
            .IsEqualTo(replacementGeneration);
    }

    [Test]
    public async Task TransactionOffsets_ConcurrentStagingCommitsEveryOffset()
    {
        const int OperationCount = 32;
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        var scope = new KafkaFaultScope(
            KafkaFaultOperation.SendOffsetsToTransaction,
            groupId: "billing");
        KafkaFaultBarrier[] barriers = CreateOffsetBarriers(cluster, scope, OperationCount);
        Task[] operations = StageOffsets(transaction, OperationCount);
        await WaitUntilEnteredAsync(barriers);
        await ReleaseAsync(barriers);
        await Task.WhenAll(operations);
        await transaction.CommitAsync();
        await AssertOffsetsCommittedAsync(cluster, OperationCount);
    }

    private static KafkaFaultBarrier[] CreateOffsetBarriers(
        InMemoryKafkaCluster cluster,
        KafkaFaultScope scope,
        int operationCount)
    {
        var barriers = new KafkaFaultBarrier[operationCount];
        for (int index = 0; index < barriers.Length; index++)
        {
            barriers[index] = cluster.FaultPlan.PauseNext(scope);
        }

        return barriers;
    }

    private static Task[] StageOffsets(
        ITransaction<string, string> transaction,
        int operationCount)
    {
        var operations = new Task[operationCount];
        for (int index = 0; index < operations.Length; index++)
        {
            operations[index] = transaction.SendOffsetsToTransactionAsync(
                [new TopicPartitionOffset($"orders-{index}", 0, index + 1)],
                "billing").AsTask();
        }

        return operations;
    }

    private static async Task WaitUntilEnteredAsync(KafkaFaultBarrier[] barriers)
    {
        for (int index = 0; index < barriers.Length; index++)
        {
            await barriers[index].WaitUntilEnteredAsync();
        }
    }

    private static async Task ReleaseAsync(KafkaFaultBarrier[] barriers)
    {
        for (int index = 0; index < barriers.Length; index++)
        {
            await Assert.That(barriers[index].Release()).IsTrue();
        }
    }

    private static async Task AssertOffsetsCommittedAsync(
        InMemoryKafkaCluster cluster,
        int operationCount)
    {
        for (int index = 0; index < operationCount; index++)
        {
            await Assert.That(cluster.GetCommittedOffset(
                    "billing",
                    new TopicPartition($"orders-{index}", 0)))
                .IsEqualTo(index + 1);
        }
    }

    [Test]
    public async Task DeleteRecords_PreservesOpenTransactionBoundary()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders");
        var firstTransactionalProducer = new InMemoryProducer<string, string>(cluster);
        var secondTransactionalProducer = new InMemoryProducer<string, string>(cluster);
        var ordinaryProducer = new InMemoryProducer<string, string>(cluster);
        await firstTransactionalProducer.InitTransactionsAsync();
        await using ITransaction<string, string> firstTransaction = firstTransactionalProducer.BeginTransaction();
        await secondTransactionalProducer.InitTransactionsAsync();
        await using ITransaction<string, string> secondTransaction = secondTransactionalProducer.BeginTransaction();
        _ = await firstTransaction.ProduceAsync("orders", "k", "first-pending");
        _ = await secondTransaction.ProduceAsync("orders", "k", "second-pending");
        _ = await ordinaryProducer.ProduceAsync("orders", "k", "later");
        await using var admin = new InMemoryAdminClient(cluster);
        var topicPartition = new TopicPartition("orders", 0);

        _ = await admin.DeleteRecordsAsync(new Dictionary<TopicPartition, long>
        {
            [topicPartition] = 2
        });

        await Assert.That(cluster.TryRead(
            topicPartition,
            2,
            out _,
            out bool blockedByOngoingTransaction)).IsFalse();
        await Assert.That(blockedByOngoingTransaction).IsTrue();

        await firstTransaction.CommitAsync();

        await Assert.That(cluster.TryRead(
            topicPartition,
            2,
            out _,
            out blockedByOngoingTransaction)).IsFalse();
        await Assert.That(blockedByOngoingTransaction).IsTrue();

        await secondTransaction.CommitAsync();

        await Assert.That(cluster.TryRead(topicPartition, 2, out InMemoryRecord visible)).IsTrue();
        await Assert.That(Encoding.UTF8.GetString(visible.Value)).IsEqualTo("later");
    }

    [Test]
    public async Task TransactionCommit_AcceptsCurrentStaticConsumerGroupMetadata()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders");
        await using var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions { GroupId = "billing" });
        consumer.Subscribe("orders");
        ConsumerGroupMetadata current = consumer.ConsumerGroupMetadata!;
        var staticMetadata = new ConsumerGroupMetadata
        {
            GroupId = current.GroupId,
            GenerationId = current.GenerationId,
            MemberId = current.MemberId,
            GroupInstanceId = "billing-worker-1"
        };
        var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.SendOffsetsToTransactionAsync(
            [new TopicPartitionOffset("orders", 0, 17)],
            staticMetadata);

        await transaction.CommitAsync();

        await Assert.That(cluster.GetCommittedOffset("billing", new TopicPartition("orders", 0)))
            .IsEqualTo(17);
    }

    [Test]
    public async Task PreparedTransaction_ProducerCompletionSupportsCommitAndAbort()
    {
        var producer = new InMemoryProducer<string, string>(new InMemoryKafkaCluster());

        await producer.InitTransactionsAsync();
        await using (ITransaction<string, string> transaction = producer.BeginTransaction())
        {
            PreparedTransactionState prepared = await transaction.PrepareAsync();
            await Assert.That(prepared.HasTransaction).IsTrue();
            await producer.CompletePreparedTransactionAsync(prepared, committed: true);
        }

        await using (ITransaction<string, string> transaction = producer.BeginTransaction())
        {
            PreparedTransactionState prepared = await transaction.PrepareAsync();
            await producer.CompletePreparedTransactionAsync(prepared, committed: false);
        }

        await using ITransaction<string, string> recovered = producer.BeginTransaction();
        await recovered.AbortAsync();
    }

    [Test]
    public async Task PreparedTransaction_ReplacementProducerRecoversCommitAndAbort()
    {
        var cluster = new InMemoryKafkaCluster();
        var original = new InMemoryProducer<string, string>(cluster,
            new InMemoryProducerOptions { TransactionalId = "orders-writer" });
        await original.InitTransactionsAsync();
        ITransaction<string, string> committedTransaction = original.BeginTransaction();
        _ = await committedTransaction.ProduceAsync("orders", "k", "committed");
        PreparedTransactionState committedState = await committedTransaction.PrepareAsync();
        await original.DisposeAsync();

        var replacement = new InMemoryProducer<string, string>(cluster,
            new InMemoryProducerOptions { TransactionalId = "orders-writer" });
        await replacement.InitTransactionsAsync(keepPreparedTransaction: true);
        await replacement.CompletePreparedTransactionAsync(committedState, committed: true);

        ITransaction<string, string> abortedTransaction = replacement.BeginTransaction();
        _ = await abortedTransaction.ProduceAsync("orders", "k", "aborted");
        PreparedTransactionState abortedState = await abortedTransaction.PrepareAsync();
        await replacement.DisposeAsync();

        var secondReplacement = new InMemoryProducer<string, string>(cluster,
            new InMemoryProducerOptions { TransactionalId = "orders-writer" });
        await secondReplacement.InitTransactionsAsync(keepPreparedTransaction: true);
        await secondReplacement.CompletePreparedTransactionAsync(abortedState, committed: false);

        IReadOnlyList<InMemoryRecord> visible = cluster.ReadRecords("orders");
        await Assert.That(visible).Count().IsEqualTo(1);
        await Assert.That(Encoding.UTF8.GetString(visible[0].Value)).IsEqualTo("committed");
        await committedTransaction.DisposeAsync();
        await abortedTransaction.DisposeAsync();
    }

    [Test]
    public async Task PreparedTransaction_DisposingHandlePreservesRecoveryState()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        ITransaction<string, string> transaction = producer.BeginTransaction();
        _ = await transaction.ProduceAsync("orders", "k", "prepared");
        PreparedTransactionState prepared = await transaction.PrepareAsync();

        await transaction.DisposeAsync();
        await producer.CompletePreparedTransactionAsync(prepared, committed: true);

        await Assert.That(cluster.ReadRecords("orders")).Count().IsEqualTo(1);
    }

    [Test]
    public async Task PreparedTransaction_RecoveryBlocksBeginUntilCompletion()
    {
        var cluster = new InMemoryKafkaCluster();
        var original = new InMemoryProducer<string, string>(cluster,
            new InMemoryProducerOptions { TransactionalId = "orders-writer" });
        await original.InitTransactionsAsync();
        ITransaction<string, string> preparedTransaction = original.BeginTransaction();
        _ = await preparedTransaction.ProduceAsync("orders", "k", "prepared");
        PreparedTransactionState prepared = await preparedTransaction.PrepareAsync();
        await original.DisposeAsync();

        var replacement = new InMemoryProducer<string, string>(cluster,
            new InMemoryProducerOptions { TransactionalId = "orders-writer" });
        await replacement.InitTransactionsAsync(keepPreparedTransaction: true);
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() => replacement.BeginTransaction());
        await Assert.That(exception!.Message).IsEqualTo(
            "A prepared transaction is waiting for completion. Complete, commit, or abort it before starting a new one.");
        await replacement.CompletePreparedTransactionAsync(prepared, committed: true);
        await Assert.That(cluster.ReadRecords("orders")).Count().IsEqualTo(1);
    }

    [Test]
    public async Task PreparedTransaction_RecoveryClaimsLifecycleBeforeAwaitingCompletion()
    {
        var cluster = new InMemoryKafkaCluster();
        var original = new InMemoryProducer<string, string>(cluster,
            new InMemoryProducerOptions { TransactionalId = "orders-writer" });
        await original.InitTransactionsAsync();
        ITransaction<string, string> transaction = original.BeginTransaction();
        _ = await transaction.ProduceAsync("orders", "k", "prepared");
        PreparedTransactionState prepared = await transaction.PrepareAsync();
        await original.DisposeAsync();

        var replacement = new InMemoryProducer<string, string>(cluster,
            new InMemoryProducerOptions { TransactionalId = "orders-writer" });
        await replacement.InitTransactionsAsync(keepPreparedTransaction: true);
        KafkaFaultBarrier barrier = cluster.FaultPlan.PauseNext(
            new KafkaFaultScope(KafkaFaultOperation.CommitTransaction));
        Task pendingRecovery = replacement
            .CompletePreparedTransactionAsync(prepared, committed: true)
            .AsTask();

        await barrier.WaitUntilEnteredAsync();
        await Assert.That(() => replacement.BeginTransaction()).Throws<InvalidOperationException>();
        await Assert.That(barrier.Release()).IsTrue();
        await pendingRecovery;

        await using ITransaction<string, string> recovered = replacement.BeginTransaction();
        await recovered.AbortAsync();
        await Assert.That(cluster.ReadRecords("orders")).Count().IsEqualTo(1);
    }

    [Test]
    public async Task PreparedTransaction_ProducerDisposeWaitsForRecoveryCompletion()
    {
        var cluster = new InMemoryKafkaCluster();
        var original = new InMemoryProducer<string, string>(cluster,
            new InMemoryProducerOptions { TransactionalId = "orders-writer" });
        await original.InitTransactionsAsync();
        ITransaction<string, string> transaction = original.BeginTransaction();
        _ = await transaction.ProduceAsync("orders", "k", "prepared");
        PreparedTransactionState prepared = await transaction.PrepareAsync();
        await original.DisposeAsync();

        var replacement = new InMemoryProducer<string, string>(cluster,
            new InMemoryProducerOptions { TransactionalId = "orders-writer" });
        await replacement.InitTransactionsAsync(keepPreparedTransaction: true);
        KafkaFaultBarrier barrier = cluster.FaultPlan.PauseNext(
            new KafkaFaultScope(KafkaFaultOperation.CommitTransaction));
        Task pendingRecovery = replacement
            .CompletePreparedTransactionAsync(prepared, committed: true)
            .AsTask();
        await barrier.WaitUntilEnteredAsync();

        Task firstDispose = replacement.DisposeAsync().AsTask();
        Task concurrentDispose = replacement.DisposeAsync().AsTask();
        await Assert.That(firstDispose.IsCompleted).IsFalse();
        await Assert.That(concurrentDispose.IsCompleted).IsFalse();
        await Assert.That(barrier.Release()).IsTrue();
        await pendingRecovery;
        await firstDispose;
        await concurrentDispose;

        await Assert.That(cluster.ReadRecords("orders")).Count().IsEqualTo(1);
        await Assert.That(() => replacement.BeginTransaction()).Throws<ObjectDisposedException>();
        await transaction.DisposeAsync();
    }

    [Test]
    public async Task PreparedTransaction_StatesAreUniqueAcrossProducerGenericTypes()
    {
        var cluster = new InMemoryKafkaCluster();
        var firstProducer = new InMemoryProducer<ProducerKeyA, string>(
            cluster,
            ProducerKeySerializer<ProducerKeyA>.Instance,
            Serializers.String,
            new InMemoryProducerOptions { TransactionalId = "first-writer" });
        var secondProducer = new InMemoryProducer<ProducerKeyB, string>(
            cluster,
            ProducerKeySerializer<ProducerKeyB>.Instance,
            Serializers.String,
            new InMemoryProducerOptions { TransactionalId = "second-writer" });
        await firstProducer.InitTransactionsAsync();
        ITransaction<ProducerKeyA, string> firstTransaction = firstProducer.BeginTransaction();
        await secondProducer.InitTransactionsAsync();
        ITransaction<ProducerKeyB, string> secondTransaction = secondProducer.BeginTransaction();
        _ = await firstTransaction.ProduceAsync("strings", new ProducerKeyA(), "value");
        _ = await secondTransaction.ProduceAsync("ints", new ProducerKeyB(), "value");
        PreparedTransactionState firstState = await firstTransaction.PrepareAsync();
        PreparedTransactionState secondState = await secondTransaction.PrepareAsync();
        await firstProducer.DisposeAsync();
        await secondProducer.DisposeAsync();

        await Assert.That(firstState).IsNotEqualTo(secondState);

        var firstReplacement = new InMemoryProducer<ProducerKeyA, string>(
            cluster,
            ProducerKeySerializer<ProducerKeyA>.Instance,
            Serializers.String,
            new InMemoryProducerOptions { TransactionalId = "first-writer" });
        await firstReplacement.InitTransactionsAsync(keepPreparedTransaction: true);
        await firstReplacement.CompletePreparedTransactionAsync(firstState, committed: true);
        var secondReplacement = new InMemoryProducer<ProducerKeyB, string>(
            cluster,
            ProducerKeySerializer<ProducerKeyB>.Instance,
            Serializers.String,
            new InMemoryProducerOptions { TransactionalId = "second-writer" });
        await secondReplacement.InitTransactionsAsync(keepPreparedTransaction: true);
        await secondReplacement.CompletePreparedTransactionAsync(secondState, committed: true);

        await Assert.That(cluster.ReadRecords("strings")).Count().IsEqualTo(1);
        await Assert.That(cluster.ReadRecords("ints")).Count().IsEqualTo(1);
        await firstTransaction.DisposeAsync();
        await secondTransaction.DisposeAsync();
    }

    [Test]
    public async Task PreparedTransaction_ReplacementProducerSupportsDifferentGenericTypes()
    {
        var cluster = new InMemoryKafkaCluster();
        var original = new InMemoryProducer<string, string>(cluster,
            new InMemoryProducerOptions { TransactionalId = "orders-writer" });
        await original.InitTransactionsAsync();
        ITransaction<string, string> transaction = original.BeginTransaction();
        _ = await transaction.ProduceAsync("orders", "k", "committed");
        PreparedTransactionState prepared = await transaction.PrepareAsync();
        await original.DisposeAsync();

        var replacement = new InMemoryProducer<int, int>(cluster,
            new InMemoryProducerOptions { TransactionalId = "orders-writer" });
        await replacement.InitTransactionsAsync(keepPreparedTransaction: true);
        await replacement.CompletePreparedTransactionAsync(prepared, committed: true);

        IReadOnlyList<InMemoryRecord> visible = cluster.ReadRecords("orders");
        await Assert.That(visible).Count().IsEqualTo(1);
        await Assert.That(Encoding.UTF8.GetString(visible[0].Value)).IsEqualTo("committed");
        await transaction.DisposeAsync();
    }

    [Test]
    public async Task PreparedTransaction_RecoveryUsesReplacementProducerFatalState()
    {
        var cluster = new InMemoryKafkaCluster();
        var original = new InMemoryProducer<string, string>(cluster,
            new InMemoryProducerOptions { TransactionalId = "orders-writer" });
        await original.InitTransactionsAsync();
        ITransaction<string, string> transaction = original.BeginTransaction();
        _ = await transaction.ProduceAsync("orders", "k", "v");
        PreparedTransactionState prepared = await transaction.PrepareAsync();
        var fenced = new FatalTransactionException(ErrorCode.ProducerFenced, "original fenced");
        cluster.FaultPlan.Fail(
            new KafkaFaultScope(KafkaFaultOperation.CommitTransaction),
            fenced);
        _ = await Assert.ThrowsAsync<FatalTransactionException>(() =>
            original.CompletePreparedTransactionAsync(prepared, committed: true).AsTask());
        await original.DisposeAsync();

        var replacement = new InMemoryProducer<string, string>(cluster,
            new InMemoryProducerOptions { TransactionalId = "orders-writer" });
        await replacement.InitTransactionsAsync(keepPreparedTransaction: true);
        await replacement.CompletePreparedTransactionAsync(prepared, committed: true);

        await Assert.That(cluster.ReadRecords("orders")).Count().IsEqualTo(1);
        await transaction.DisposeAsync();
    }

    [Test]
    public async Task ProducerFencing_CapturesOneFatalInstanceAndPoisonsOnlyProducer()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        var fenced = new FatalTransactionException(ErrorCode.ProducerFenced, "producer fenced");
        cluster.FaultPlan.Fail(
            new KafkaFaultScope(KafkaFaultOperation.TransactionProduce, "orders"),
            fenced);
        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();

        FatalTransactionException? initial = await Assert.ThrowsAsync<FatalTransactionException>(
            () => transaction.ProduceAsync("orders", "k", "v").AsTask());
        FatalTransactionException? commit = await Assert.ThrowsAsync<FatalTransactionException>(
            () => transaction.CommitAsync().AsTask());
        FatalTransactionException? initialize = await Assert.ThrowsAsync<FatalTransactionException>(
            () => producer.InitTransactionsAsync().AsTask());
        FatalTransactionException? produce = await Assert.ThrowsAsync<FatalTransactionException>(
            () => producer.ProduceAsync("orders", "k", "v").AsTask());

        await Assert.That(initial).IsSameReferenceAs(fenced);
        await Assert.That(commit).IsSameReferenceAs(fenced);
        await Assert.That(initialize).IsSameReferenceAs(fenced);
        await Assert.That(produce).IsSameReferenceAs(fenced);
        await Assert.That(() => producer.BeginTransaction()).Throws<FatalTransactionException>();

        var replacement = new InMemoryProducer<string, string>(cluster);
        RecordMetadata metadata = await replacement.ProduceAsync("orders", "k", "recovered");
        await Assert.That(metadata.Offset).IsEqualTo(0);
    }

    private static Task<RecordMetadata> ProduceToPartitionAsync(
        InMemoryProducer<string, string> producer,
        int partition)
    {
        return producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = "orders",
            Partition = partition,
            Key = "k",
            Value = "v"
        }).AsTask();
    }

    private readonly struct ProducerKeyA;

    private readonly struct ProducerKeyB;

    private sealed class ProducerKeySerializer<T> : ISerializer<T>
    {
        public static readonly ProducerKeySerializer<T> Instance = new();

        public void Serialize<TWriter>(
            T value,
            ref TWriter destination,
            SerializationContext context)
            where TWriter : IBufferWriter<byte>
            , allows ref struct
        {
            destination.GetSpan(1)[0] = 1;
            destination.Advance(1);
        }
    }

    private sealed class ThrowingSerializer<T> : ISerializer<T>
    {
        public static readonly ThrowingSerializer<T> Instance = new();

        public void Serialize<TWriter>(
            T value,
            ref TWriter destination,
            SerializationContext context)
            where TWriter : IBufferWriter<byte>
            , allows ref struct
        {
            throw new InvalidOperationException("Injected serialization failure.");
        }
    }
}
