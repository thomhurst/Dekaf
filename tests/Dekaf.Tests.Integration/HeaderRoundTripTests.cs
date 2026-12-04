using System.Diagnostics;
using System.Text;
using Dekaf.Consumer;
using Dekaf.Diagnostics;
using Dekaf.Producer;
using Dekaf.Serialization;

namespace Dekaf.Tests.Integration;

[Category("Serialization")]
public class HeaderRoundTripTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    [Arguments("value", true)]
    [Arguments(null, true)]
    [Arguments("value", false)]
    [Arguments(null, false)]
    [Timeout(60_000)]
    public async Task ProduceAsync_PreserveTraceHeaders_RoundTripsCallerHeaders(
        string? value, bool supplyHeaders, CancellationToken cancellationToken)
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DekafDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);
        string topic = await KafkaContainer.CreateTestTopicAsync();
        await using IKafkaProducer<string, string?> producer = await Kafka.CreateProducer<string, string?>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithValueSerializer(Serializers.NullableString)
            .BuildAsync(cancellationToken);

        // Duplicate, opaque and null values must survive in order, even for a tombstone.
        Header[] expected = supplyHeaders
            ? [
                new("traceparent", "first"u8.ToArray()),
                new("tenant", [0xff]),
                new("tracestate", null),
                new("traceparent", "00-1234567890abcdef1234567890abcdef-0123456789abcdef-01"u8.ToArray())
            ]
            : [];
        var message = new ProducerMessage<string, string?>
        {
            Topic = topic,
            Partition = 0,
            Key = "key",
            Value = value,
            Headers = supplyHeaders ? new Headers(expected) : null,
            PreserveTraceHeaders = true
        };
        await producer.ProduceAsync(message, cancellationToken);
        await using ITopicProducer<string, string?> bound = producer.ForTopic(topic);
        await bound.ProduceAsync(message.Key, value, preserveTraceHeaders: true,
            headers: message.Headers ?? new Headers(), partition: 0, cancellationToken: cancellationToken);
        (string? Key, string? Value, Headers? Headers)[] withHeaders = [(message.Key, value, message.Headers)];
        await producer.ProduceAllAsync(topic, withHeaders, preserveTraceHeaders: true, cancellationToken);
        // The next send shares the caller's headers and uses ordinary propagation.
        await producer.ProduceAsync(message with
        {
            PreserveTraceHeaders = false
        }, cancellationToken);

        (string? Key, string? Value)[] batch = [("key", null), ("key", "second")];
        RecordMetadata[] deliveries = await bound.ProduceAllAsync(batch, preserveTraceHeaders: true, cancellationToken);
        await Assert.That(deliveries.Length).IsEqualTo(2);
        await Assert.That(deliveries[1].Offset).IsEqualTo(deliveries[0].Offset + 1);

        await using IKafkaConsumer<string, string?> consumer = await Kafka.CreateConsumer<string, string?>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithValueDeserializer(Serializers.NullableString)
            .BuildAsync(cancellationToken);
        consumer.Assign(new TopicPartition(topic, 0));
        await using IAsyncEnumerator<ConsumeResult<string, string?>> records =
            consumer.ConsumeAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
        for (int preserved = 0; preserved < 3; preserved++)
        {
            await Assert.That(await records.MoveNextAsync()).IsTrue();
            await Assert.That(records.Current.Value).IsEqualTo(value);
            IReadOnlyList<Header> headers = records.Current.Headers;
            await Assert.That(headers.Count).IsEqualTo(expected.Length);
            for (int index = 0; index < expected.Length; index++)
            {
                await Assert.That(headers[index].Key).IsEqualTo(expected[index].Key);
                await Assert.That(headers[index].IsValueNull).IsEqualTo(expected[index].IsValueNull);
                await Assert.That(headers[index].Value.Span.SequenceEqual(expected[index].Value.Span)).IsTrue();
            }
        }

        await Assert.That(await records.MoveNextAsync()).IsTrue();
        await Assert.That(records.Current.Headers.Count(header => header.Key == "traceparent"))
            .IsEqualTo(expected.Count(header => header.Key == "traceparent") + 1);

        foreach ((string? key, string? batchValue) in batch)
        {
            await Assert.That(await records.MoveNextAsync()).IsTrue();
            await Assert.That(records.Current.Key).IsEqualTo(key);
            await Assert.That(records.Current.Value).IsEqualTo(batchValue);
            await Assert.That(records.Current.Headers.Count).IsEqualTo(0);
        }
    }

    [Test]
    public async Task ProduceWithHeaders_ConsumePreservesHeaders()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        Headers headers = new Headers()
            .Add("content-type", "application/json")
            .Add("trace-id", "abc-123");

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value",
            Headers = headers
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(result).IsNotNull();
        // >= 2 because TUnit's ActivityListener may inject a traceparent header
        await Assert.That(result!.Value.Headers.Count).IsGreaterThanOrEqualTo(2);

        Header contentType = result.Value.Headers.First(h => h.Key == "content-type");
        await Assert.That(Encoding.UTF8.GetString(contentType.Value.Span)).IsEqualTo("application/json");

        Header traceId = result.Value.Headers.First(h => h.Key == "trace-id");
        await Assert.That(Encoding.UTF8.GetString(traceId.Value.Span)).IsEqualTo("abc-123");
    }

    [Test]
    public async Task MultipleHeadersWithSameKey_AllPreserved()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        Headers headers = new Headers()
            .Add("tag", "value1")
            .Add("tag", "value2")
            .Add("tag", "value3");

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value",
            Headers = headers
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(result).IsNotNull();
        var allTags = result!.Value.Headers.Where(h => h.Key == "tag").ToList();
        await Assert.That(allTags.Count).IsEqualTo(3);
        await Assert.That(Encoding.UTF8.GetString(allTags[0].Value.Span)).IsEqualTo("value1");
        await Assert.That(Encoding.UTF8.GetString(allTags[1].Value.Span)).IsEqualTo("value2");
        await Assert.That(Encoding.UTF8.GetString(allTags[2].Value.Span)).IsEqualTo("value3");
    }

    [Test]
    public async Task NullHeaderValue_Preserved()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        Headers headers = new Headers()
            .Add("null-header", (byte[]?)null)
            .Add("normal-header", "has-value");

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value",
            Headers = headers
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(result).IsNotNull();
        Header nullHeader = result!.Value.Headers.First(h => h.Key == "null-header");
        await Assert.That(nullHeader.IsValueNull).IsTrue();

        Header normalHeader = result.Value.Headers.First(h => h.Key == "normal-header");
        await Assert.That(Encoding.UTF8.GetString(normalHeader.Value.Span)).IsEqualTo("has-value");
    }

    [Test]
    public async Task ConsumeRawBatch_HeadersAndLeaderEpoch_DecodeFromBrokerFetch()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        var partition = new TopicPartition(topic, 0);
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        Headers headers = new Headers()
            .Add("null-header", (byte[]?)null)
            .Add("normal-header", "has-value");

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Partition = partition.Partition,
            Key = "key",
            Value = "value",
            Headers = headers
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithQueuedMinMessages(1)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        consumer.Assign(partition);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using IAsyncEnumerator<ConsumeRawBatch> batches = consumer.ConsumeRawBatchAsync(timeout.Token).GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        ConsumeRawBatch batch = batches.Current;
        using ConsumeRawBatch.Enumerator records = batch.GetEnumerator();
        await Assert.That(records.MoveNext()).IsTrue();
        ConsumeRawRecord record = records.Current;
        ReadOnlyMemory<Header> decodedHeaders = record.Headers;
        int? leaderEpoch = record.LeaderEpoch;
        bool sawNullHeader = false;
        string? normalHeaderValue = null;
        for (int index = 0; index < decodedHeaders.Length; index++)
        {
            Header header = decodedHeaders.Span[index];
            if (header.Key == "null-header")
            {
                sawNullHeader = header.IsValueNull;
            }
            else if (header.Key == "normal-header")
            {
                normalHeaderValue = Encoding.UTF8.GetString(header.Value.Span);
            }
        }

        await Assert.That(batch.TopicPartition).IsEqualTo(partition);
        await Assert.That(leaderEpoch).IsNotNull();
        await Assert.That(leaderEpoch!.Value).IsGreaterThanOrEqualTo(0);
        await Assert.That(sawNullHeader).IsTrue();
        await Assert.That(normalHeaderValue).IsEqualTo("has-value");
        await Assert.That(records.MoveNext()).IsFalse();
    }

    [Test]
    public async Task EmptyHeaderValue_Preserved()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        Headers headers = new Headers()
            .Add("empty-header", Array.Empty<byte>());

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value",
            Headers = headers
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(result).IsNotNull();
        Header emptyHeader = result!.Value.Headers.First(h => h.Key == "empty-header");
        await Assert.That(emptyHeader.IsValueNull).IsFalse();
        await Assert.That(emptyHeader.Value.Length).IsEqualTo(0);
    }

    [Test]
    public async Task UnicodeHeaderValue_Preserved()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        Headers headers = new Headers()
            .Add("unicode", "日本語テスト");

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value",
            Headers = headers
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(result).IsNotNull();
        Header unicodeHeader = result!.Value.Headers.First(h => h.Key == "unicode");
        await Assert.That(Encoding.UTF8.GetString(unicodeHeader.Value.Span)).IsEqualTo("日本語テスト");
    }
}
