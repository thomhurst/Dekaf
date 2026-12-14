using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dekaf.Consumer;
using Dekaf.Consumer.DeadLetter;
using Dekaf.Errors;
using Dekaf.Extensions.DependencyInjection;
using Dekaf.Extensions.Hosting;
using Dekaf.Producer;
using Dekaf.Serialization;
using Dekaf.Serialization.Json;
using Dekaf.ShareConsumer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dekaf.Tests.Integration;

public partial class HostedShareConsumerTests
{
    [Test]
    public async Task MalformedRecord_WithDeadLetterQueue_IsMovedAndAccepted_AndNextRecordIsProcessed()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        await KafkaContainer.CreateTopicAsync(topic + ".DLQ");
        string group = $"hosted-share-malformed-{Guid.NewGuid():N}";
        await using IKafkaProducer<string, string> producer = await ProduceOrdersAsync(topic);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var state = new OrderState(topic);
        HostApplicationBuilder hostBuilder = Host.CreateApplicationBuilder();
        hostBuilder.Services.AddSingleton(state);
        hostBuilder.Services.AddDekaf(builder => builder.AddShareConsumerService<OrderWorker, string, ShareOrder>(
            consumer => consumer.WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group)
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .WithValueDeserializer(OrderSerializer()),
            dlq => dlq.WithMaxFailures(1)));
        using IHost host = hostBuilder.Build();

        await host.StartAsync(timeout.Token);
        await state.LastProcessed.Task.WaitAsync(timeout.Token);
        await host.StopAsync(timeout.Token);

        await Assert.That(state.Ids.Distinct()).IsEquivalentTo([1, 3], EqualityComparer<int>.Default);
        await Assert.That(state.Errors.Select(error => error.GetType()).Distinct()).IsEquivalentTo([typeof(RecordDeserializationException)], EqualityComparer<Type>.Default);
        await using IKafkaConsumer<string, string> deadLetters = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId($"dlq-reader-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest).BuildAsync(timeout.Token);
        deadLetters.Subscribe(topic + ".DLQ");
        await foreach (ConsumeResult<string, string> record in deadLetters.ConsumeAsync(timeout.Token))
        {
            await Assert.That(record.Key).IsEqualTo("key-2");
            await Assert.That(record.Value).IsEqualTo("not json");
            await Assert.That(HeaderValue(record, "trace-id")).IsEqualTo("trace-2");
            await Assert.That(HeaderValue(record, DeadLetterHeaders.SourceTopicKey)).IsEqualTo(topic);
            await Assert.That(HeaderValue(record, DeadLetterHeaders.SourceOffsetKey)).IsEqualTo("1");
            await Assert.That(HeaderValue(record, DeadLetterHeaders.ErrorTypeKey)).IsEqualTo(nameof(RecordDeserializationException));
            break;
        }

        await AssertOnlySentinelRemainsAsync(producer, topic, group, timeout.Token);
    }

    [Test]
    public async Task MalformedRecord_WithoutDeadLetterQueue_StopsService()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string group = $"hosted-share-malformed-{Guid.NewGuid():N}";
        await ConfigureEarliestAsync(group);
        await using IKafkaProducer<string, string> producer = await ProduceOrdersAsync(topic);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var state = new OrderState(topic);
        await using var service = new OrderWorker(BuildOrderConsumer(group), state);

        await service.StartAsync(timeout.Token);
        RecordDeserializationException? failure = await Assert.That(async () => await service.ExecuteTask!.WaitAsync(timeout.Token))
            .Throws<RecordDeserializationException>();

        await Assert.That(failure!.Offset).IsEqualTo(1L);
        await Assert.That(state.Ids).IsEquivalentTo([1], EqualityComparer<int>.Default);
    }

    [Test]
    public async Task MalformedRecord_RejectedByApplication_PollContinuesAfterIt()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string group = $"share-malformed-{Guid.NewGuid():N}";
        await ConfigureEarliestAsync(group);
        await using IKafkaProducer<string, string> producer = await ProduceOrdersAsync(topic);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ids = new List<int>();
        RecordDeserializationException? failure = null;
        await using (IKafkaShareConsumer<string, ShareOrder> consumer = BuildOrderConsumer(group))
        {
            await consumer.InitializeAsync(timeout.Token);
            consumer.Subscribe(topic);
            while (!ids.Contains(3))
            {
                try
                {
                    await foreach (ShareConsumeResult<string, ShareOrder> record in consumer.PollAsync(timeout.Token))
                    {
                        ids.Add(record.Value.Id);
                        consumer.Acknowledge(record);
                        if (record.Value.Id == 3)
                        {
                            break;
                        }
                    }
                }
                catch (RecordDeserializationException exception)
                {
                    failure = exception;
                    consumer.Acknowledge(exception, AcknowledgeType.Reject);
                }
            }

            await consumer.CommitAsync(timeout.Token);
        }

        await Assert.That(ids).IsEquivalentTo([1, 3], EqualityComparer<int>.Default);
        await Assert.That(failure!.Origin).IsEqualTo(DeserializationExceptionOrigin.Value);
        await Assert.That(failure.Offset).IsEqualTo(1L);
        await Assert.That(failure.InnerException).IsNotNull();
        await AssertOnlySentinelRemainsAsync(producer, topic, group, timeout.Token);
    }

    private IKafkaShareConsumer<string, ShareOrder> BuildOrderConsumer(string group)
    {
        return Kafka.CreateShareConsumer<string, ShareOrder>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group)
            .WithAcknowledgementMode(ShareAcknowledgementMode.Explicit)
            .WithValueDeserializer(OrderSerializer()).Build();
    }

    private async Task<IKafkaProducer<string, string>> ProduceOrdersAsync(string topic)
    {
        IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync();
        string[] values = ["""{"id":1}""", "not json", """{"id":3}"""];
        for (int index = 0; index < values.Length; index++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{index + 1}",
                Value = values[index],
                Headers = new Headers().Add("trace-id", $"trace-{index + 1}")
            });
        }

        return producer;
    }

    // Closing a share consumer releases its unacknowledged records, so one would be delivered before the sentinel.
    private async Task AssertOnlySentinelRemainsAsync(
        IKafkaProducer<string, string> producer, string topic, string group, CancellationToken cancellationToken)
    {
        await producer.ProduceAsync(topic, "sentinel", "sentinel", cancellationToken);
        await using IKafkaShareConsumer<string, string> replacement = await Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(group)
            .WithAcknowledgementMode(ShareAcknowledgementMode.Explicit).BuildAsync(cancellationToken);
        replacement.Subscribe(topic);
        await foreach (ShareConsumeResult<string, string> record in replacement.PollAsync(cancellationToken))
        {
            replacement.Acknowledge(record);
            await Assert.That(record.Value).IsEqualTo("sentinel");
            break;
        }

        await replacement.CommitAsync(cancellationToken);
    }

    private static string? HeaderValue(ConsumeResult<string, string> record, string key)
    {
        return record.Headers.First(header => header.Key == key).GetValueAsString();
    }

    private static JsonSerializer<ShareOrder> OrderSerializer()
    {
        return new JsonSerializer<ShareOrder>(ShareOrderJsonContext.Default.ShareOrder);
    }

    public sealed record ShareOrder(int Id);

    private sealed class OrderState(string topic)
    {
        public string Topic
        {
            get;
        } = topic;
        public readonly ConcurrentQueue<int> Ids = new();
        public readonly ConcurrentQueue<Exception> Errors = new();
        public readonly TaskCompletionSource LastProcessed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class OrderWorker(
        IKafkaShareConsumer<string, ShareOrder> consumer, OrderState state, DeadLetterOptions? deadLetterOptions = null)
        : KafkaShareConsumerService<string, ShareOrder>(consumer, NullLogger.Instance, deadLetterOptions)
    {
        protected override IEnumerable<string> Topics => [state.Topic];
        protected override ValueTask ProcessAsync(ShareConsumeResult<string, ShareOrder> record, CancellationToken cancellationToken)
        {
            state.Ids.Enqueue(record.Value.Id);
            if (record.Value.Id == 3)
            {
                state.LastProcessed.TrySetResult();
            }

            return ValueTask.CompletedTask;
        }
        protected override ValueTask OnErrorAsync(
            Exception exception, ShareConsumeResult<string, ShareOrder>? result, CancellationToken cancellationToken)
        {
            state.Errors.Enqueue(exception);
            return ValueTask.CompletedTask;
        }
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(HostedShareConsumerTests.ShareOrder))]
internal sealed partial class ShareOrderJsonContext : JsonSerializerContext;
