using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

/// <summary>
/// <see cref="InMemoryAdminClient.AbortTransactionAsync"/>. The expected values come from the real clients and a
/// Kafka 4.4.0 broker.
/// </summary>
public sealed class InMemoryAbortTransactionTests : IAsyncDisposable
{
    private const string Topic = "orders";
    private const string Id = "tx";
    private const long UnknownProducerId = 987_654;
    private static readonly TopicPartition s_partition = new(Topic, 0);
    private static readonly TopicPartition s_otherPartition = new(Topic, 1);

    private readonly InMemoryKafkaCluster _cluster = new();
    private readonly InMemoryAdminClient _admin;

    public InMemoryAbortTransactionTests()
    {
        _cluster.CreateTopic(Topic, partitionCount: 2);
        _admin = new InMemoryAdminClient(_cluster);
    }

    public ValueTask DisposeAsync()
    {
        return _admin.DisposeAsync();
    }

    [Test]
    public async Task Abort_EndsTheTransactionOnThePartitionOnly()
    {
        await using InMemoryProducer<string, string> producer = await CreateProducerAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await ProduceAsync(transaction, s_partition, "aborted");
        await ProduceAsync(transaction, s_otherPartition, "committed");
        AbortTransactionSpec spec = await CreateSpecAsync();

        AbortTransactionResultInfo result = await _admin.AbortTransactionAsync(spec);

        await Assert.That(result.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(result.TopicPartition).IsEqualTo(s_partition);
        await Assert.That(result.ProducerId).IsEqualTo(spec.ProducerId);
        await AssertEndOffsetsAsync(s_partition, committed: 2, uncommitted: 2);
        await AssertEndOffsetsAsync(s_otherPartition, committed: 0, uncommitted: 1);
        await AssertProducerAsync(epoch: 0, lastSequence: 0, coordinatorEpoch: -1, startOffset: -1);
        TransactionDescription description = (await _admin.DescribeTransactionsAsync([Id]))[Id];
        await Assert.That(description.TransactionState).IsEqualTo("Ongoing");
        await Assert.That(description.TopicPartitions).IsEquivalentTo([s_partition, s_otherPartition]);

        // The producer does not notice, and the commit writes a marker to both partitions.
        await transaction.CommitAsync();
        await AssertValuesAsync(s_partition);
        await AssertValuesAsync(s_otherPartition, "committed");
        await AssertEndOffsetsAsync(s_partition, committed: 3, uncommitted: 3);
        await AssertEndOffsetsAsync(s_otherPartition, committed: 2, uncommitted: 2);
        await AssertProducerAsync(epoch: 1, lastSequence: -1, coordinatorEpoch: 0, startOffset: -1);
    }

    [Test]
    public async Task Abort_Repeated_SucceedsAndWritesAnotherMarker()
    {
        await using InMemoryProducer<string, string> producer = await CreateProducerAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await ProduceAsync(transaction, s_partition, "aborted");
        AbortTransactionSpec spec = await CreateSpecAsync();

        await _admin.AbortTransactionAsync(spec);
        AbortTransactionResultInfo replay = await _admin.AbortTransactionAsync(spec);

        await Assert.That(replay.ErrorCode).IsEqualTo(ErrorCode.None);
        await AssertEndOffsetsAsync(s_partition, committed: 3, uncommitted: 3);
        await AssertValuesAsync(s_partition);
    }

    [Test]
    public async Task Abort_LaterRecordsOfTheTransactionAreCommitted()
    {
        await using InMemoryProducer<string, string> producer = await CreateProducerAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await ProduceAsync(transaction, s_partition, "aborted");
        await _admin.AbortTransactionAsync(await CreateSpecAsync());

        await ProduceAsync(transaction, s_partition, "late-1");
        await AssertEndOffsetsAsync(s_partition, committed: 2, uncommitted: 3);
        await AssertProducerAsync(epoch: 0, lastSequence: 1, coordinatorEpoch: -1, startOffset: 2);
        await ProduceAsync(transaction, s_partition, "late-2");
        await transaction.CommitAsync();

        await AssertValuesAsync(s_partition, "late-1", "late-2");
        await AssertEndOffsetsAsync(s_partition, committed: 5, uncommitted: 5);
    }

    [Test]
    public async Task Abort_KeepsTheTransactionOfAnotherProducerOpen()
    {
        await using InMemoryProducer<string, string> producer = await CreateProducerAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await ProduceAsync(transaction, s_partition, "aborted");
        AbortTransactionSpec spec = await CreateSpecAsync();
        await using InMemoryProducer<string, string> other = await CreateProducerAsync("other");
        await using ITransaction<string, string> otherTransaction = other.BeginTransaction();
        await ProduceAsync(otherTransaction, s_partition, "other");

        await _admin.AbortTransactionAsync(spec);

        await AssertEndOffsetsAsync(s_partition, committed: 1, uncommitted: 3);
        await otherTransaction.CommitAsync();
        await AssertValuesAsync(s_partition, "other");
    }

    [Test]
    public async Task Abort_ReleasesWaitingReadCommittedConsumer()
    {
        await using InMemoryProducer<string, string> hung = await CreateProducerAsync();
        await using ITransaction<string, string> transaction = hung.BeginTransaction();
        await ProduceAsync(transaction, s_partition, "aborted");
        await using var producer = new InMemoryProducer<string, string>(_cluster);
        await producer.ProduceAsync(new ProducerMessage<string, string> { Topic = Topic, Partition = 0, Key = "k", Value = "later" });
        await using var consumer = new InMemoryConsumer<string, string>(_cluster, new InMemoryConsumerOptions
        {
            AutoOffsetReset = AutoOffsetReset.Earliest,
            IsolationLevel = IsolationLevel.ReadCommitted
        });
        consumer.Assign(s_partition);
        Task<ConsumeResult<string, string>?> consume = consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30)).AsTask();
        await Assert.That(consume.IsCompleted).IsFalse();

        await _admin.AbortTransactionAsync(await CreateSpecAsync());

        await Assert.That((await consume)!.Value.Value).IsEqualTo("later");
    }

    [Test]
    public async Task Abort_UnknownProducer_WritesMarkerAndKeepsTheOpenTransaction()
    {
        await using InMemoryProducer<string, string> producer = await CreateProducerAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await ProduceAsync(transaction, s_partition, "committed");

        AbortTransactionResultInfo result = await _admin.AbortTransactionAsync(CreateSpec(UnknownProducerId, 0, 0));

        await Assert.That(result.ErrorCode).IsEqualTo(ErrorCode.None);
        await AssertEndOffsetsAsync(s_partition, committed: 0, uncommitted: 2);
        await transaction.CommitAsync();
        await AssertValuesAsync(s_partition, "committed");
        await AssertEndOffsetsAsync(s_partition, committed: 3, uncommitted: 3);
    }

    [Test]
    [Arguments(-1L, 0, 0, ErrorCode.UnknownServerError)]
    [Arguments(UnknownProducerId, -1, 0, ErrorCode.UnknownServerError)]
    [Arguments(UnknownProducerId, 0, -5, ErrorCode.TransactionCoordinatorFenced)]
    public async Task Abort_InvalidValues_ReturnsErrorAndWritesNoMarker(
        long producerId,
        int producerEpoch,
        int coordinatorEpoch,
        ErrorCode expected)
    {
        AbortTransactionResultInfo result = await _admin.AbortTransactionAsync(
            CreateSpec(producerId, producerEpoch, coordinatorEpoch));

        await Assert.That(result.ErrorCode).IsEqualTo(expected);
        await AssertEndOffsetsAsync(s_partition, committed: 0, uncommitted: 0);
        await Assert.That((await _admin.DescribeProducersAsync([s_partition]))[s_partition].ActiveProducers).IsEmpty();
    }

    [Test]
    [Arguments(0, 0, ErrorCode.InvalidProducerEpoch)]
    [Arguments(1, -1, ErrorCode.TransactionCoordinatorFenced)]
    public async Task Abort_OldEpoch_ReturnsErrorAndKeepsTheTransactionOpen(
        int producerEpoch,
        int coordinatorEpoch,
        ErrorCode expected)
    {
        await using InMemoryProducer<string, string> producer = await CreateProducerAsync();
        ITransaction<string, string> transaction = producer.BeginTransaction();
        await ProduceAsync(transaction, s_partition, "first");
        await transaction.CommitAsync();
        transaction = producer.BeginTransaction();
        await ProduceAsync(transaction, s_partition, "second");
        AbortTransactionSpec current = await CreateSpecAsync();
        await Assert.That(current.ProducerEpoch).IsEqualTo((short)1);

        AbortTransactionResultInfo result = await _admin.AbortTransactionAsync(
            CreateSpec(current.ProducerId, producerEpoch, coordinatorEpoch));

        await Assert.That(result.ErrorCode).IsEqualTo(expected);
        await AssertEndOffsetsAsync(s_partition, committed: 2, uncommitted: 3);
        await transaction.CommitAsync();
        await AssertValuesAsync(s_partition, "first", "second");
    }

    [Test]
    public async Task Abort_NewerEpoch_RejectsLaterRecordsOfTheProducer()
    {
        await using InMemoryProducer<string, string> producer = await CreateProducerAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();
        await ProduceAsync(transaction, s_partition, "aborted");
        AbortTransactionSpec current = await CreateSpecAsync();

        await _admin.AbortTransactionAsync(CreateSpec(current.ProducerId, current.ProducerEpoch + 3, 0));

        AbortableTransactionException? exception = await Assert.ThrowsAsync<AbortableTransactionException>(
            () => ProduceAsync(transaction, s_partition, "late"));
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.InvalidProducerEpoch);
        await transaction.AbortAsync();
        await AssertEndOffsetsAsync(s_partition, committed: 2, uncommitted: 2);
    }

    [Test]
    [Arguments("missing", 0)]
    [Arguments(Topic, 9)]
    public async Task Abort_MissingPartition_Throws(string topic, int partition)
    {
        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(
            () => _admin.AbortTransactionAsync(new AbortTransactionSpec
            {
                TopicPartition = new TopicPartition(topic, partition),
                ProducerId = 1,
                ProducerEpoch = 0,
                CoordinatorEpoch = 0
            }).AsTask());

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.LeaderNotAvailable);
    }

    private static AbortTransactionSpec CreateSpec(long producerId, int producerEpoch, int coordinatorEpoch)
    {
        return new AbortTransactionSpec
        {
            TopicPartition = s_partition,
            ProducerId = producerId,
            ProducerEpoch = checked((short)producerEpoch),
            CoordinatorEpoch = coordinatorEpoch
        };
    }

    private static async Task ProduceAsync(ITransaction<string, string> transaction, TopicPartition partition, string value)
    {
        await transaction.ProduceAsync(
            new ProducerMessage<string, string> { Topic = partition.Topic, Partition = partition.Partition, Key = "k", Value = value },
            CancellationToken.None);
    }

    private async Task<InMemoryProducer<string, string>> CreateProducerAsync(string id = Id)
    {
        var producer = new InMemoryProducer<string, string>(_cluster, new InMemoryProducerOptions { TransactionalId = id });
        await producer.InitTransactionsAsync();
        return producer;
    }

    private async Task<ActiveProducerDescription> DescribeProducerAsync()
    {
        return (await _admin.DescribeProducersAsync([s_partition]))[s_partition].ActiveProducers.Single();
    }

    private async Task<AbortTransactionSpec> CreateSpecAsync()
    {
        ActiveProducerDescription producer = await DescribeProducerAsync();
        return CreateSpec(producer.ProducerId, producer.ProducerEpoch, producer.CoordinatorEpoch);
    }

    private async Task AssertProducerAsync(int epoch, int lastSequence, int coordinatorEpoch, long startOffset)
    {
        ActiveProducerDescription producer = await DescribeProducerAsync();
        await Assert.That(producer.ProducerEpoch).IsEqualTo(epoch);
        await Assert.That(producer.LastSequence).IsEqualTo(lastSequence);
        await Assert.That(producer.CoordinatorEpoch).IsEqualTo(coordinatorEpoch);
        await Assert.That(producer.CurrentTransactionStartOffset).IsEqualTo(startOffset);
    }

    private async Task AssertValuesAsync(TopicPartition partition, params string[] expected)
    {
        string[] values = _cluster.ReadRecords(partition.Topic, partition.Partition)
            .Select(record => System.Text.Encoding.UTF8.GetString(record.Value))
            .ToArray();
        await Assert.That(values).IsEquivalentTo(expected);
    }

    private async Task AssertEndOffsetsAsync(TopicPartition partition, long committed, long uncommitted)
    {
        await Assert.That(await GetEndOffsetAsync(partition, IsolationLevel.ReadCommitted)).IsEqualTo(committed);
        await Assert.That(await GetEndOffsetAsync(partition, IsolationLevel.ReadUncommitted)).IsEqualTo(uncommitted);
    }

    private async Task<long> GetEndOffsetAsync(TopicPartition partition, IsolationLevel isolationLevel)
    {
        return (await _admin.ListOffsetsAsync(
            [new TopicPartitionOffsetSpec { TopicPartition = partition, Spec = OffsetSpec.Latest }],
            new ListOffsetsOptions { IsolationLevel = isolationLevel }))[partition].Offset;
    }
}
