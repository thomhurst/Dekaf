using System.Collections.Concurrent;
using Dekaf.Consumer;
using Dekaf.Extensions.DependencyInjection;
using Dekaf.Producer;
using Dekaf.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace Dekaf.Tests.Integration;

[Category("Consumer")]
public sealed class ConsumerRecordFilterIntegrationTests(KafkaTestContainer kafka)
    : KafkaIntegrationTest(kafka)
{
    [Test]
    public async Task FilteredRecord_AdvancesPositionAndManualCommit()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"record-filter-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await ProduceAsync(producer, topic, "drop", "filtered");
        await ProduceAsync(producer, topic, "keep", "delivered");
        await ProduceAsync(producer, topic, "keep", "after-commit");

        var filter = new RouteHeaderFilter();
        await using (IKafkaConsumer<string, string> first = await CreateConsumerAsync(topic, groupId, filter))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            ConsumeResult<string, string>? result = await first.ConsumeOneAsync(TimeSpan.FromSeconds(30), timeout.Token);

            await Assert.That(result).IsNotNull();
            await Assert.That(result!.Value.Offset).IsEqualTo(1L);
            await Assert.That(result.Value.Value).IsEqualTo("delivered");
            await Assert.That(filter.CallCount).IsEqualTo(2);

            await first.CommitAsync(timeout.Token);
            await Assert.That(await first.GetCommittedOffsetAsync(
                    new TopicPartition(topic, 0),
                    timeout.Token))
                .IsEqualTo(2L);
        }

        await using IKafkaConsumer<string, string> second = await CreateConsumerAsync(topic, groupId, new RouteHeaderFilter());
        using var secondTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? afterCommit = await second.ConsumeOneAsync(TimeSpan.FromSeconds(30), secondTimeout.Token);

        await Assert.That(afterCommit).IsNotNull();
        await Assert.That(afterCommit!.Value.Offset).IsEqualTo(2L);
        await Assert.That(afterCommit.Value.Value).IsEqualTo("after-commit");
    }

    [Test]
    public async Task TypedConsumerOptions_FilteredRecordAdvancesAutomaticCommit()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"record-filter-auto-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await ProduceAsync(producer, topic, "drop", "filtered");
        await ProduceAsync(producer, topic, "keep", "delivered");

        var services = new ServiceCollection();
        services.AddSingleton(GlobalTestSetup.GetLoggerFactory());
        services.AddDekaf(builder => builder.AddConsumer<string, string>(new ConsumerOptions
        {
            BootstrapServers = [KafkaContainer.BootstrapServers],
            GroupId = groupId,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            OffsetCommitMode = OffsetCommitMode.Auto,
            AutoCommitIntervalMs = 100,
            QueuedMinMessages = 1,
            RecordFilter = new RouteHeaderFilter()
        }));
        await using ServiceProvider provider = services.BuildServiceProvider();
        IKafkaConsumer<string, string> consumer = provider.GetRequiredService<IKafkaConsumer<string, string>>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await consumer.InitializeAsync(timeout.Token);
        consumer.Subscribe(topic);

        ConsumeResult<string, string>? delivered = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), timeout.Token);
        await Assert.That(delivered).IsNotNull();
        await Assert.That(delivered!.Value.Offset).IsEqualTo(1L);

        // Requesting the next record proves the delivered record was processed. There is no
        // third record, so the short poll returns null while making offsets 0 and 1 committable.
        _ = await consumer.ConsumeOneAsync(TimeSpan.FromMilliseconds(100), timeout.Token);

        var partition = new TopicPartition(topic, 0);
        long? committed = null;
        while (!timeout.IsCancellationRequested)
        {
            committed = await consumer.GetCommittedOffsetAsync(partition, timeout.Token);
            if (committed >= 2)
            {
                break;
            }

            await Task.Delay(100, timeout.Token);
        }

        await Assert.That(committed).IsEqualTo(2L);
    }

    [Test]
    public async Task RunPartitionedAsync_FilterSkipsBeforePartitionDelivery()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await ProduceAsync(producer, topic, "drop", "filtered");
        await ProduceAsync(producer, topic, "keep", "delivered");

        var filter = new RouteHeaderFilter();
        await using IKafkaConsumer<string, string> consumer = await CreateConsumerAsync(
            topic,
            $"record-filter-partitioned-{Guid.NewGuid():N}",
            filter);
        var deliveredOffsets = new ConcurrentQueue<long>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        Task run = consumer.RunPartitionedAsync(
            async (context, cancellationToken) =>
            {
                await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(cancellationToken))
                {
                    deliveredOffsets.Enqueue(message.Offset);
                    context.MarkProcessed(message);
                    await timeout.CancelAsync().ConfigureAwait(false);
                }
            },
            cancellationToken: timeout.Token).AsTask();

        try
        {
            await run.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            await Assert.That(timeout.IsCancellationRequested).IsTrue();
        }

        await Assert.That(deliveredOffsets.ToArray()).IsEquivalentTo([1L], EqualityComparer<long>.Default);
        await Assert.That(filter.CallCount).IsEqualTo(2);
    }

    private async Task<IKafkaConsumer<string, string>> CreateConsumerAsync(
        string topic,
        string groupId,
        IConsumerRecordFilter filter)
    {
        IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithQueuedMinMessages(1)
            .WithRecordFilter(filter)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        consumer.Subscribe(topic);
        return consumer;
    }

    private static ValueTask<RecordMetadata> ProduceAsync(
        IKafkaProducer<string, string> producer,
        string topic,
        string route,
        string value)
    {
        return producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = route,
            Value = value,
            Headers = Headers.Create("route", route)
        });
    }

    private sealed class RouteHeaderFilter : IConsumerRecordFilter
    {
        private int _callCount;

        public int CallCount => Volatile.Read(ref _callCount);

        public bool ShouldDeserialize(scoped in ConsumerRecordFilterContext context)
        {
            Interlocked.Increment(ref _callCount);
            ReadOnlySpan<Header> headers = context.Headers;
            for (int i = headers.Length - 1; i >= 0; i--)
            {
                ref readonly Header header = ref headers[i];
                if (header.Key == "route")
                {
                    return !header.IsValueNull && header.Value.Span.SequenceEqual("keep"u8);
                }
            }

            return false;
        }
    }
}
