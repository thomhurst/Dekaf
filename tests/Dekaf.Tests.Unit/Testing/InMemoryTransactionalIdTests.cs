using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

/// <summary>
/// Fencing and transaction descriptions of the in-memory cluster. The expected values come from the real clients
/// and a Kafka 4.4.0 broker, except for prepared transactions, which that broker does not support.
/// </summary>
public sealed class InMemoryTransactionalIdTests
{
    private const string Topic = "orders";
    private const string Id = "tx";
    private static readonly TopicPartition s_partition = new(Topic, 0);

    public enum Fence
    {
        NewerProducer,
        Admin,
        ForceTerminate
    }

    [Test]
    [Arguments(Fence.NewerProducer)]
    [Arguments(Fence.Admin)]
    [Arguments(Fence.ForceTerminate)]
    public async Task Fence_AbortsOpenTransactionAndEveryOperationFails(Fence fence)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using InMemoryProducer<string, string> first = await CreateProducerAsync(cluster);
        await using ITransaction<string, string> transaction = first.BeginTransaction();
        await transaction.ProduceAsync(Topic, "k", "old");
        await transaction.SendOffsetsToTransactionAsync([new TopicPartitionOffset(Topic, 0, 7)], "group");

        await using InMemoryProducer<string, string>? second = await FenceAsync(cluster, fence);

        // The fence ends the transaction at once, not when the old producer notices.
        await Assert.That(cluster.TryRead(s_partition, 0, out _, out bool blocked)).IsFalse();
        await Assert.That(blocked).IsFalse();

        await AssertFencedAsync(() => transaction.CommitAsync().AsTask());
        await AssertFencedAsync(() => transaction.ProduceAsync(Topic, "k", "late").AsTask());
        await AssertFencedAsync(() => transaction.SendOffsetsToTransactionAsync([new TopicPartitionOffset(Topic, 0, 8)], "group").AsTask());
        await AssertFencedAsync(() => transaction.PrepareAsync().AsTask());
        await AssertFencedAsync(() => transaction.CommitAsync().AsTask());
        await AssertFencedAsync(() => transaction.AbortAsync().AsTask());
        await AssertFencedAsync(() => first.InitTransactionsAsync().AsTask());
        await AssertFencedAsync(() => Task.FromResult(first.BeginTransaction()));

        await Assert.That(cluster.ReadRecords(Topic)).IsEmpty();
        await Assert.That(cluster.GetCommittedOffset("group", s_partition)).IsNull();
    }

    [Test]
    public async Task Fence_NewerProducerCanCommit()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using InMemoryProducer<string, string> first = await CreateProducerAsync(cluster);
        await using ITransaction<string, string> transaction = first.BeginTransaction();
        await transaction.ProduceAsync(Topic, "k", "old");
        await using InMemoryProducer<string, string> second = await CreateProducerAsync(cluster);
        await using ITransaction<string, string> next = second.BeginTransaction();
        await next.ProduceAsync(Topic, "k", "new");

        // The old producer must not end the transaction of the new one.
        await AssertFencedAsync(() => transaction.AbortAsync().AsTask());
        await first.DisposeAsync();
        await next.CommitAsync();

        await Assert.That(cluster.ReadRecords(Topic)).Count().IsEqualTo(1);
    }

    [Test]
    [Arguments(Fence.NewerProducer, true)]
    [Arguments(Fence.NewerProducer, false)]
    [Arguments(Fence.Admin, true)]
    [Arguments(Fence.Admin, false)]
    public async Task FencedProducer_Produce_IsAbortableAndAbortReportsTheFence(Fence fence, bool hasOpenTransaction)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using InMemoryProducer<string, string> first = await CreateProducerAsync(cluster);
        ITransaction<string, string>? transaction = null;
        if (hasOpenTransaction)
        {
            transaction = first.BeginTransaction();
            await transaction.ProduceAsync(Topic, "k", "old");
        }

        await using InMemoryProducer<string, string>? second = await FenceAsync(cluster, fence);
        transaction ??= first.BeginTransaction();

        AbortableTransactionException? produce = await Assert.ThrowsAsync<AbortableTransactionException>(
            () => transaction.ProduceAsync(Topic, "k", "late").AsTask());
        await Assert.That(produce!.ErrorCode).IsEqualTo(ErrorCode.InvalidProducerEpoch);
        await Assert.That(produce.TransactionalId).IsEqualTo(Id);
        AbortableTransactionException? commit = await Assert.ThrowsAsync<AbortableTransactionException>(
            () => transaction.CommitAsync().AsTask());
        await Assert.That(commit!.ErrorCode).IsEqualTo(ErrorCode.InvalidProducerEpoch);
        await AssertFencedAsync(() => transaction.AbortAsync().AsTask());
        await Assert.That(cluster.ReadRecords(Topic)).IsEmpty();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task FencedProducer_SendOffsets_IsFatal(bool hasOpenTransaction)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using InMemoryProducer<string, string> first = await CreateProducerAsync(cluster);
        await using ITransaction<string, string> transaction = first.BeginTransaction();
        if (hasOpenTransaction)
        {
            await transaction.ProduceAsync(Topic, "k", "old");
        }

        await using InMemoryProducer<string, string> second = await CreateProducerAsync(cluster);

        await AssertFencedAsync(
            () => transaction.SendOffsetsToTransactionAsync([new TopicPartitionOffset(Topic, 0, 7)], "group").AsTask(),
            ErrorCode.InvalidProducerEpoch);
        await AssertFencedAsync(() => transaction.CommitAsync().AsTask(), ErrorCode.InvalidProducerEpoch);
        await AssertFencedAsync(() => transaction.AbortAsync().AsTask(), ErrorCode.InvalidProducerEpoch);
    }

    [Test]
    public async Task FencedProducer_SendOffsetsWithMissingPartition_IsFatalOnlyWhenAnOffsetReachesTheGroup()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using InMemoryProducer<string, string> first = await CreateProducerAsync(cluster);
        await using ITransaction<string, string> transaction = first.BeginTransaction();
        await using InMemoryProducer<string, string> second = await CreateProducerAsync(cluster);
        var missing = new TopicPartitionOffset(Topic, 99, 7);

        await Assert.ThrowsAsync<KafkaTimeoutException>(
            () => transaction.SendOffsetsToTransactionAsync([missing], "group").AsTask());
        await AssertFencedAsync(
            () => transaction.SendOffsetsToTransactionAsync([missing, new TopicPartitionOffset(Topic, 0, 7)], "group").AsTask(),
            ErrorCode.InvalidProducerEpoch);
    }

    [Test]
    public async Task FencedProducer_EmptyTransaction_DoesNotNoticeTheFence()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using InMemoryProducer<string, string> first = await CreateProducerAsync(cluster);
        await using InMemoryProducer<string, string> second = await CreateProducerAsync(cluster);

        await first.BeginTransaction().CommitAsync();
        await first.BeginTransaction().AbortAsync();
        await AssertFencedAsync(() => first.InitTransactionsAsync().AsTask());
    }

    [Test]
    public async Task Fence_WhileCommitIsPaused_RejectsTheCommit()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using InMemoryProducer<string, string> first = await CreateProducerAsync(cluster);
        await using ITransaction<string, string> transaction = first.BeginTransaction();
        await transaction.ProduceAsync(Topic, "k", "old");
        KafkaFaultBarrier barrier = cluster.FaultPlan.PauseNext(new KafkaFaultScope(KafkaFaultOperation.CommitTransaction));
        Task commit = transaction.CommitAsync().AsTask();
        await barrier.WaitUntilEnteredAsync();

        await using InMemoryProducer<string, string> second = await CreateProducerAsync(cluster);
        barrier.Release();

        await AssertFencedAsync(() => commit);
        await Assert.That(cluster.ReadRecords(Topic)).IsEmpty();
    }

    [Test]
    public async Task Fence_ReleasesQueryThatWaitsForStableOffsets()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using InMemoryProducer<string, string> first = await CreateProducerAsync(cluster);
        await using ITransaction<string, string> transaction = first.BeginTransaction();
        await transaction.SendOffsetsToTransactionAsync([new TopicPartitionOffset(Topic, 0, 7)], "group");
        Task<IReadOnlyDictionary<string, ConsumerGroupOffsetsResult>> query = admin.ListConsumerGroupOffsetsAsync(
            new Dictionary<string, ListConsumerGroupOffsetsSpec> { ["group"] = new() { TopicPartitions = [s_partition] } },
            new ListConsumerGroupOffsetsOptions { RequireStable = true }).AsTask();
        await Assert.That(query.IsCompleted).IsFalse();

        await admin.FenceProducersAsync([Id]);

        await Assert.That((await query)["group"].Offsets[s_partition].Offset).IsNull();
    }

    [Test]
    public async Task ProducersWithoutTransactionalId_DoNotFenceEachOther()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var first = new InMemoryProducer<string, string>(cluster);
        await using var second = new InMemoryProducer<string, string>(cluster);
        await using var admin = new InMemoryAdminClient(cluster);
        await first.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = first.BeginTransaction();
        await transaction.ProduceAsync(Topic, "k", "v");
        await second.InitTransactionsAsync();
        await transaction.CommitAsync();

        await Assert.That(cluster.ReadRecords(Topic)).Count().IsEqualTo(1);
        await Assert.That((await admin.ListTransactionsAsync()).Transactions).IsEmpty();
    }

    [Test]
    public async Task ReplacementProducer_AdoptsPreparedTransactionAndFencesItsHandle()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using InMemoryProducer<string, string> first = await CreateProducerAsync(cluster);
        await using ITransaction<string, string> transaction = first.BeginTransaction();
        await transaction.ProduceAsync(Topic, "k", "v");
        PreparedTransactionState state = await transaction.PrepareAsync();
        await using var second = new InMemoryProducer<string, string>(cluster, new InMemoryProducerOptions { TransactionalId = Id });
        await second.InitTransactionsAsync(keepPreparedTransaction: true);

        await AssertFencedAsync(() => transaction.AbortAsync().AsTask());
        await second.CompletePreparedTransactionAsync(state, committed: true);

        await Assert.That(cluster.ReadRecords(Topic)).Count().IsEqualTo(1);
    }

    [Test]
    public async Task FenceProducers_AbortsPreparedTransaction()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using InMemoryProducer<string, string> first = await CreateProducerAsync(cluster);
        await using ITransaction<string, string> transaction = first.BeginTransaction();
        await transaction.ProduceAsync(Topic, "k", "v");
        PreparedTransactionState state = await transaction.PrepareAsync();

        await FenceAsync(cluster, Fence.Admin);

        await AssertFencedAsync(() => first.CompletePreparedTransactionAsync(state, committed: true).AsTask());
        await using InMemoryProducer<string, string> second = await CreateProducerAsync(cluster);
        await second.BeginTransaction().CommitAsync();
        await Assert.That(cluster.ReadRecords(Topic)).IsEmpty();
    }

    [Test]
    public async Task FenceProducers_UnusedId_SucceedsAndCreatesIt()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);

        FenceProducersResultInfo first = (await admin.FenceProducersAsync([Id]))[Id];
        FenceProducersResultInfo second = (await admin.FenceProducersAsync([Id]))[Id];

        await Assert.That(first.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(first.ProducerEpoch).IsEqualTo((short)0);
        await Assert.That(second.ProducerId).IsEqualTo(first.ProducerId);
        await Assert.That(second.ProducerEpoch).IsEqualTo((short)1);
        TransactionDescription description = (await admin.DescribeTransactionsAsync([Id]))[Id];
        await Assert.That(description.TransactionState).IsEqualTo("Empty");
        await Assert.That(description.TransactionTimeoutMs).IsEqualTo(30_000);
    }

    [Test]
    public async Task FenceProducers_NegativeTimeout_Throws()
    {
        await using var admin = new InMemoryAdminClient(CreateCluster());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => admin.FenceProducersAsync([Id], new FenceProducersOptions { TimeoutMs = -1 }).AsTask());
    }

    [Test]
    public async Task ForceTerminateTransaction_UnusedId_SucceedsAndAppliesTheTimeout()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);

        ForceTerminateTransactionResultInfo first = await admin.ForceTerminateTransactionAsync(Id);
        TransactionDescription firstDescription = (await admin.DescribeTransactionsAsync([Id]))[Id];
        ForceTerminateTransactionResultInfo second = await admin.ForceTerminateTransactionAsync(
            Id, new ForceTerminateTransactionOptions { TimeoutMs = 12_345 });
        TransactionDescription secondDescription = (await admin.DescribeTransactionsAsync([Id]))[Id];

        await Assert.That(first.TransactionalId).IsEqualTo(Id);
        await Assert.That(first.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(first.ProducerId).IsEqualTo(firstDescription.ProducerId);
        await Assert.That(first.ProducerEpoch).IsEqualTo((short)0);
        await Assert.That(firstDescription.TransactionState).IsEqualTo("Empty");
        await Assert.That(firstDescription.TransactionTimeoutMs).IsEqualTo(30_000);
        await Assert.That(second.ProducerEpoch).IsEqualTo((short)1);
        await Assert.That(secondDescription.TransactionTimeoutMs).IsEqualTo(12_345);
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    public async Task ForceTerminateTransaction_InvalidTimeout_Throws(int timeoutMs)
    {
        await using var admin = new InMemoryAdminClient(CreateCluster());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => admin.ForceTerminateTransactionAsync(Id, new ForceTerminateTransactionOptions { TimeoutMs = timeoutMs }).AsTask());
    }

    [Test]
    public async Task DescribeTransactions_FollowsTheTransaction()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using var producer = new InMemoryProducer<string, string>(cluster, new InMemoryProducerOptions { TransactionalId = Id });
        await Assert.That((await admin.DescribeTransactionsAsync([Id]))[Id].ErrorCode).IsEqualTo(ErrorCode.TransactionalIdNotFound);

        await producer.InitTransactionsAsync();
        await AssertDescriptionAsync(admin, "Empty", epoch: 0);
        ITransaction<string, string> transaction = producer.BeginTransaction();
        await AssertDescriptionAsync(admin, "Empty", epoch: 0);
        await transaction.ProduceAsync(Topic, "k", "v");
        await AssertDescriptionAsync(admin, "Ongoing", epoch: 0, s_partition);
        await transaction.CommitAsync();
        await AssertDescriptionAsync(admin, "CompleteCommit", epoch: 1);

        transaction = producer.BeginTransaction();
        await transaction.ProduceAsync(Topic, "k", "v");
        await transaction.AbortAsync();
        await AssertDescriptionAsync(admin, "CompleteAbort", epoch: 2);

        // "g26416b" is the group that the broker run used.
        transaction = producer.BeginTransaction();
        await transaction.SendOffsetsToTransactionAsync([new TopicPartitionOffset(Topic, 0, 1)], "g26416b");
        await AssertDescriptionAsync(admin, "Ongoing", epoch: 2, new TopicPartition("__consumer_offsets", 42));
        await transaction.CommitAsync();
        await AssertDescriptionAsync(admin, "CompleteCommit", epoch: 3);

        // The producer ends an empty transaction without the coordinator.
        await producer.BeginTransaction().AbortAsync();
        await AssertDescriptionAsync(admin, "CompleteCommit", epoch: 3);

        // Prepare is local to the producer, so the coordinator still sees an open transaction.
        transaction = producer.BeginTransaction();
        await transaction.ProduceAsync(Topic, "k", "v");
        PreparedTransactionState state = await transaction.PrepareAsync();
        await Assert.That(state.ProducerEpoch).IsEqualTo((short)3);
        await AssertDescriptionAsync(admin, "Ongoing", epoch: 3, s_partition);
        await producer.CompletePreparedTransactionAsync(state, committed: true);
        await AssertDescriptionAsync(admin, "CompleteCommit", epoch: 4);

        await producer.InitTransactionsAsync();
        await AssertDescriptionAsync(admin, "Empty", epoch: 5);
    }

    [Test]
    public async Task InitTransactions_WithOpenTransactionOfOlderProducer_UsesSecondNextEpoch()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using InMemoryProducer<string, string> first = await CreateProducerAsync(cluster);
        await first.BeginTransaction().ProduceAsync(Topic, "k", "v");

        await using InMemoryProducer<string, string> second = await CreateProducerAsync(cluster);

        await AssertDescriptionAsync(admin, "Empty", epoch: 2);
        ActiveProducerDescription producer = (await admin.DescribeProducersAsync([s_partition]))[s_partition].ActiveProducers.Single();
        await Assert.That(producer.ProducerEpoch).IsEqualTo(1);
    }

    [Test]
    public async Task DescribeProducers_FollowsTheTransaction()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using InMemoryProducer<string, string> producer = await CreateProducerAsync(cluster);
        await Assert.That((await admin.DescribeProducersAsync([s_partition]))[s_partition].ActiveProducers).IsEmpty();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.ProduceAsync(Topic, "k", "1");
        await transaction.ProduceAsync(Topic, "k", "2");

        ActiveProducerDescription open = (await admin.DescribeProducersAsync([s_partition]))[s_partition].ActiveProducers.Single();
        long producerId = (await admin.DescribeTransactionsAsync([Id]))[Id].ProducerId;
        await Assert.That(open.ProducerId).IsEqualTo(producerId);
        await Assert.That(open.ProducerEpoch).IsEqualTo(0);
        await Assert.That(open.LastSequence).IsEqualTo(1);
        await Assert.That(open.CoordinatorEpoch).IsEqualTo(-1);
        await Assert.That(open.CurrentTransactionStartOffset).IsEqualTo(0);

        await transaction.CommitAsync();
        ActiveProducerDescription completed = (await admin.DescribeProducersAsync([s_partition]))[s_partition].ActiveProducers.Single();
        await Assert.That(completed.ProducerEpoch).IsEqualTo(1);
        await Assert.That(completed.LastSequence).IsEqualTo(-1);
        await Assert.That(completed.CoordinatorEpoch).IsEqualTo(0);
        await Assert.That(completed.CurrentTransactionStartOffset).IsEqualTo(-1);
    }

    [Test]
    [Arguments("missing", 0)]
    [Arguments(Topic, 9)]
    public async Task DescribeProducers_MissingPartition_Throws(string topic, int partition)
    {
        await using var admin = new InMemoryAdminClient(CreateCluster());
        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(
            () => admin.DescribeProducersAsync([new TopicPartition(topic, partition)]).AsTask());
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.LeaderNotAvailable);
    }

    [Test]
    public async Task ListTransactions_AppliesFilters()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using InMemoryProducer<string, string> idle = await CreateProducerAsync(cluster, "idle");
        await using InMemoryProducer<string, string> open = await CreateProducerAsync(cluster);
        await using ITransaction<string, string> transaction = open.BeginTransaction();
        await transaction.ProduceAsync(Topic, "k", "v");
        long openId = (await admin.DescribeTransactionsAsync([Id]))[Id].ProducerId;

        await AssertListedAsync(new ListTransactionsOptions(), [], "idle", Id);
        await AssertListedAsync(new ListTransactionsOptions { StateFilters = ["Ongoing"] }, [], Id);
        await AssertListedAsync(new ListTransactionsOptions { StateFilters = ["ongoing"] }, ["ongoing"]);
        await AssertListedAsync(new ListTransactionsOptions { StateFilters = ["Bogus", "1", "Empty"] }, ["Bogus", "1"], "idle");
        await AssertListedAsync(new ListTransactionsOptions { StateFilters = ["Dead", "PrepareEpochFence"] }, []);
        await AssertListedAsync(new ListTransactionsOptions { ProducerIdFilters = [openId] }, [], Id);
        // An ID without a transaction has start time -1, so every duration matches it.
        await AssertListedAsync(new ListTransactionsOptions { DurationFilterMs = 3_600_000 }, [], "idle");
        await AssertListedAsync(new ListTransactionsOptions { TransactionalIdPattern = "t" }, []);
        await AssertListedAsync(new ListTransactionsOptions { TransactionalIdPattern = "t.*" }, [], Id);

        async Task AssertListedAsync(ListTransactionsOptions options, string[] unknownStates, params string[] ids)
        {
            ListTransactionsResult result = await admin.ListTransactionsAsync(options);
            await Assert.That(result.Transactions.Select(item => item.TransactionalId)).IsEquivalentTo(ids);
            await Assert.That(result.UnknownStateFilters).IsEquivalentTo(unknownStates);
        }
    }

    [Test]
    [Arguments("(")]
    [Arguments("a)|(b")]
    [Arguments("(?=t)tx")]
    [Arguments(@"(t)\1")]
    public async Task ListTransactions_PatternThatTheBrokerRejects_Throws(string pattern)
    {
        await using var admin = new InMemoryAdminClient(CreateCluster());

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(
            () => admin.ListTransactionsAsync(new ListTransactionsOptions { TransactionalIdPattern = pattern }).AsTask());
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.InvalidRegularExpression);
    }

    [Test]
    [Timeout(30_000)]
    public async Task ListTransactions_PatternWithNestedQuantifiers_Completes(CancellationToken cancellationToken)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await using InMemoryProducer<string, string> producer = await CreateProducerAsync(cluster, new string('a', 200) + "!");

        ListTransactionsResult result = await Task.Run(
            () => admin.ListTransactionsAsync(
                new ListTransactionsOptions { TransactionalIdPattern = "(a+)+" }, cancellationToken).AsTask(),
            cancellationToken).WaitAsync(cancellationToken);

        await Assert.That(result.Transactions).IsEmpty();
    }

    public enum LostWork
    {
        CancelledProduce,
        SerializerFailure,
        OffsetsFailure,
        OffsetsEnumerableFailure,
        OffsetsMissingPartition,
        ProduceAllEnumerableFailure
    }

    [Test]
    [MatrixDataSource]
    public async Task Complete_AfterAllWorkFailed_ThrowsUntilAborted(
        [Matrix] LostWork lostWork,
        [Matrix(true, false)] bool prepare)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using InMemoryProducer<string, string> producer = await CreateLossyProducerAsync(cluster);
        ITransaction<string, string> transaction = producer.BeginTransaction();
        await LoseWorkAsync(cluster, producer, transaction, lostWork);

        AbortableTransactionException? exception = await Assert.ThrowsAsync<AbortableTransactionException>(
            () => prepare ? transaction.PrepareAsync().AsTask() : transaction.CommitAsync().AsTask());
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.InvalidTxnState);
        await Assert.That(exception.TransactionalId).IsEqualTo(Id);
        await Assert.ThrowsAsync<AbortableTransactionException>(() => transaction.CommitAsync().AsTask());

        await transaction.AbortAsync();
        await producer.BeginTransaction().CommitAsync();
    }

    [Test]
    [MatrixDataSource]
    public async Task Commit_AfterSomeWorkFailed_Succeeds(
        [Matrix] LostWork lostWork,
        [Matrix(true, false)] bool sendOffsets)
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using InMemoryProducer<string, string> producer = await CreateLossyProducerAsync(cluster);
        ITransaction<string, string> transaction = producer.BeginTransaction();
        await LoseWorkAsync(cluster, producer, transaction, lostWork);
        if (sendOffsets)
        {
            await transaction.SendOffsetsToTransactionAsync([new TopicPartitionOffset(Topic, 0, 3)], "group");
        }
        else
        {
            await transaction.ProduceAsync(Topic, "k", "v");
        }

        await transaction.CommitAsync();
    }

    [Test]
    public async Task ProduceAll_EnumerableFailsAfterNextTransactionStarted_DoesNotMarkNextTransaction()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using InMemoryProducer<string, string> producer = await CreateProducerAsync(cluster);
        ITransaction<string, string> first = producer.BeginTransaction();
        ITransaction<string, string>? second = null;
        Task? abort = null;

        await Assert.ThrowsAsync<FormatException>(() => producer.ProduceAllAsync(ReplaceTransactionAndFail()));
        await abort!;
        await second!.CommitAsync();

        IEnumerable<ProducerMessage<string, string>> ReplaceTransactionAndFail()
        {
            // Without a fault plan, the abort completes before it returns.
            abort = first.AbortAsync().AsTask();
            second = producer.BeginTransaction();
            yield return new ProducerMessage<string, string> { Topic = Topic, Value = "v" };
            throw new FormatException();
        }
    }

    [Test]
    public async Task Commit_AfterEmptyOffsets_Succeeds()
    {
        InMemoryKafkaCluster cluster = CreateCluster();
        await using InMemoryProducer<string, string> producer = await CreateProducerAsync(cluster);
        ITransaction<string, string> transaction = producer.BeginTransaction();
        await transaction.SendOffsetsToTransactionAsync([], "group");
        await transaction.CommitAsync();
    }

    private static async Task LoseWorkAsync(
        InMemoryKafkaCluster cluster,
        InMemoryProducer<string, string> producer,
        ITransaction<string, string> transaction,
        LostWork lostWork)
    {
        switch (lostWork)
        {
            case LostWork.CancelledProduce:
                await Assert.ThrowsAsync<OperationCanceledException>(
                    () => transaction.ProduceAsync(Topic, "k", "v", new CancellationToken(canceled: true)).AsTask());
                break;
            case LostWork.SerializerFailure:
                await Assert.ThrowsAsync<FormatException>(
                    () => transaction.ProduceAsync(Topic, "k", ThrowingSerializer.Rejected).AsTask());
                break;
            case LostWork.OffsetsFailure:
                cluster.FaultPlan.Fail(
                    new KafkaFaultScope(KafkaFaultOperation.SendOffsetsToTransaction, groupId: "group"),
                    new FormatException());
                await Assert.ThrowsAsync<FormatException>(
                    () => transaction.SendOffsetsToTransactionAsync([new TopicPartitionOffset(Topic, 0, 1)], "group").AsTask());
                break;
            case LostWork.OffsetsEnumerableFailure:
                await Assert.ThrowsAsync<FormatException>(
                    () => transaction.SendOffsetsToTransactionAsync(Fail<TopicPartitionOffset>(), "group").AsTask());
                break;
            case LostWork.OffsetsMissingPartition:
                await Assert.ThrowsAsync<KafkaTimeoutException>(
                    () => transaction.SendOffsetsToTransactionAsync([new TopicPartitionOffset(Topic, 99, 1)], "group").AsTask());
                break;
            case LostWork.ProduceAllEnumerableFailure:
                await Assert.ThrowsAsync<FormatException>(
                    () => producer.ProduceAllAsync(Fail<ProducerMessage<string, string>>()));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(lostWork), lostWork, null);
        }
    }

    private static IEnumerable<T> Fail<T>()
    {
        yield return default!;
        throw new FormatException();
    }

    private static InMemoryKafkaCluster CreateCluster()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(Topic);
        return cluster;
    }

    private static async Task<InMemoryProducer<string, string>> CreateProducerAsync(InMemoryKafkaCluster cluster, string id = Id)
    {
        var producer = new InMemoryProducer<string, string>(cluster, new InMemoryProducerOptions { TransactionalId = id });
        await producer.InitTransactionsAsync();
        return producer;
    }

    private static async Task<InMemoryProducer<string, string>> CreateLossyProducerAsync(InMemoryKafkaCluster cluster)
    {
        var producer = new InMemoryProducer<string, string>(
            cluster, Serializers.String, new ThrowingSerializer(), new InMemoryProducerOptions { TransactionalId = Id });
        await producer.InitTransactionsAsync();
        return producer;
    }

    private static async Task<InMemoryProducer<string, string>?> FenceAsync(InMemoryKafkaCluster cluster, Fence fence)
    {
        if (fence == Fence.NewerProducer)
        {
            return await CreateProducerAsync(cluster);
        }

        await using var admin = new InMemoryAdminClient(cluster);
        ErrorCode error = fence == Fence.ForceTerminate
            ? (await admin.ForceTerminateTransactionAsync(Id)).ErrorCode
            : (await admin.FenceProducersAsync([Id]))[Id].ErrorCode;
        await Assert.That(error).IsEqualTo(ErrorCode.None);
        return null;
    }

    private static async Task AssertFencedAsync(Func<Task> action, ErrorCode errorCode = ErrorCode.ProducerFenced)
    {
        FatalTransactionException? exception = await Assert.ThrowsAsync<FatalTransactionException>(action);
        await Assert.That(exception!.ErrorCode).IsEqualTo(errorCode);
        await Assert.That(exception.TransactionalId).IsEqualTo(Id);
    }

    private static async Task AssertDescriptionAsync(
        InMemoryAdminClient admin,
        string state,
        int epoch,
        params TopicPartition[] partitions)
    {
        TransactionDescription description = (await admin.DescribeTransactionsAsync([Id]))[Id];
        await Assert.That(description.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(description.TransactionState).IsEqualTo(state);
        await Assert.That((int)description.ProducerEpoch).IsEqualTo(epoch);
        await Assert.That(description.TransactionTimeoutMs).IsEqualTo(60_000);
        await Assert.That(description.TransactionStartTimeMs > 0).IsEqualTo(state != "Empty");
        await Assert.That(description.TopicPartitions).IsEquivalentTo(partitions);

        TransactionListing listing = (await admin.ListTransactionsAsync()).Transactions.Single();
        await Assert.That(listing.TransactionState).IsEqualTo(state);
        await Assert.That(listing.ProducerId).IsEqualTo(description.ProducerId);
    }

    private sealed class ThrowingSerializer : ISerializer<string>
    {
        public const string Rejected = "rejected";

        public void Serialize<TWriter>(string value, ref TWriter destination, SerializationContext context)
            where TWriter : System.Buffers.IBufferWriter<byte>, allows ref struct
        {
            if (value == Rejected)
            {
                throw new FormatException();
            }

            Serializers.String.Serialize(value, ref destination, context);
        }
    }
}
