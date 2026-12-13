using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Amazon.KeyManagementService;
using Amazon.Runtime;
using Dekaf.Consumer;
using Dekaf.Consumer.DeadLetter;
using Dekaf.Errors;
using Dekaf.Extensions.Hosting;
using Dekaf.Producer;
using Dekaf.SchemaRegistry;
using Dekaf.SchemaRegistry.Kms.Aws;
using Dekaf.Security.Sasl;
using Dekaf.Serialization;
using Dekaf.Serialization.Json;
using Microsoft.Extensions.Logging;

namespace Dekaf.Tests.Integration;

/// <summary>A hosted consumer that reads records its key or value deserializer rejects.</summary>
[Category("Messaging")]
public sealed class HostedDeserializationFailureTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    private const string ValidKey = "\"key\"";
    private const string Malformed = "not json";

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Timeout(120_000)]
    public async Task MalformedRecords_MovedToDeadLetterTopic_NextRecordsProcessed_NotRepeatedAfterRestart(
        bool malformedKey, bool strictManualCommit, CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string deadLetterTopic = topic + ".DLQ";
        await KafkaContainer.CreateTopicAsync(deadLetterTopic, partitions: 1);
        string groupId = $"hosted-malformed-{Guid.NewGuid():N}";
        var processed = new ConcurrentQueue<int>();
        await using IKafkaProducer<string, string> producer = await CreateProducerAsync(cancellationToken);
        string badKey = malformedKey ? Malformed : ValidKey;
        string badValue = malformedKey ? """{"id":2}""" : Malformed;

        // Two in a row: the second one is read right after the seek past the first.
        await producer.ProduceAsync(topic, ValidKey, """{"id":1}""", cancellationToken);
        for (int i = 0; i < 2; i++)
        {
            await producer.ProduceAsync(
                new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = badKey,
                    Value = badValue,
                    Headers = new Headers().Add("trace-id", "abc")
                },
                cancellationToken);
        }

        await producer.ProduceAsync(topic, ValidKey, """{"id":3}""", cancellationToken);

        // More failures allowed and a retry topic configured: neither applies to these records.
        var options = new DeadLetterOptions
        {
            BootstrapServers = KafkaContainer.BootstrapServers,
            MaxFailures = 3,
            RetryTopics = new RetryTopicOptions { Delays = [TimeSpan.FromHours(1)] }
        };
        await KafkaContainer.CreateTopicAsync(
            options.RetryTopics.GetRetryTopic(topic, TimeSpan.FromHours(1)), partitions: 1);
        await RunServiceAsync(topic, groupId, processed, options, policy: null, strictManualCommit,
            _ => processed.Contains(3), cancellationToken);
        await Assert.That(processed.ToArray()).IsEquivalentTo([1, 3], EqualityComparer<int>.Default);

        await using (Admin.IAdminClient admin = KafkaContainer.CreateAdminClient())
        {
            // In strict manual mode the test service stores the offsets of the records it processed.
            IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync(
                groupId, cancellationToken: cancellationToken);
            await Assert.That(offsets[new TopicPartition(topic, 0)]).IsEqualTo(4L);
        }

        await producer.ProduceAsync(topic, ValidKey, """{"id":4}""", cancellationToken);
        await RunServiceAsync(topic, groupId, processed, options, policy: null, strictManualCommit,
            _ => processed.Contains(4), cancellationToken);
        await Assert.That(processed.ToArray()).IsEquivalentTo([1, 3, 4], EqualityComparer<int>.Default);

        List<ConsumeResult<string, string>> deadLetters = await ReadAllAsync(deadLetterTopic, 2, cancellationToken);
        await Assert.That(deadLetters.Count).IsEqualTo(2);
        for (int i = 0; i < deadLetters.Count; i++)
        {
            ConsumeResult<string, string> record = deadLetters[i];
            await Assert.That(record.Key).IsEqualTo(badKey);
            await Assert.That(record.Value).IsEqualTo(badValue);
            await Assert.That(GetHeader(record, "trace-id")).IsEqualTo("abc");
            await Assert.That(GetHeader(record, DeadLetterHeaders.SourceTopicKey)).IsEqualTo(topic);
            await Assert.That(GetHeader(record, DeadLetterHeaders.SourcePartitionKey)).IsEqualTo("0");
            await Assert.That(GetHeader(record, DeadLetterHeaders.SourceOffsetKey)).IsEqualTo((i + 1).ToString());
            await Assert.That(GetHeader(record, DeadLetterHeaders.FailureCountKey)).IsEqualTo("1");
            await Assert.That(GetHeader(record, DeadLetterHeaders.ErrorTypeKey))
                .IsEqualTo(nameof(RecordDeserializationException));
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(120_000)]
    public async Task MalformedRecord_LastInPartition_OffsetIsCommitted(
        bool strictManualCommit, CancellationToken cancellationToken)
    {
        // No later record commits past it, so the service itself must stage the offset.
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        await KafkaContainer.CreateTopicAsync(topic + ".DLQ", partitions: 1);
        string groupId = $"hosted-malformed-{Guid.NewGuid():N}";
        var partition = new TopicPartition(topic, 0);
        await using IKafkaProducer<string, string> producer = await CreateProducerAsync(cancellationToken);
        await producer.ProduceAsync(topic, ValidKey, """{"id":1}""", cancellationToken);
        await producer.ProduceAsync(topic, ValidKey, Malformed, cancellationToken);

        await RunServiceAsync(topic, groupId, new ConcurrentQueue<int>(),
            new DeadLetterOptions { BootstrapServers = KafkaContainer.BootstrapServers },
            policy: null, strictManualCommit, service => service.GetPosition(partition) == 2, cancellationToken);

        await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
        IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync(
            groupId, cancellationToken: cancellationToken);
        await Assert.That(offsets[partition]).IsEqualTo(2L);
    }

    [Test]
    [Timeout(120_000)]
    public async Task MalformedRecord_FirstDeadLetterWriteFails_RecordIsReadAgainAndMoved(CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string deadLetterTopic = topic + ".poison";
        await KafkaContainer.CreateTopicAsync(deadLetterTopic, partitions: 1);
        var processed = new ConcurrentQueue<int>();
        var policy = new FailOncePolicy(deadLetterTopic);
        await using IKafkaProducer<string, string> producer = await CreateProducerAsync(cancellationToken);
        await producer.ProduceAsync(topic, ValidKey, Malformed, cancellationToken);
        await producer.ProduceAsync(topic, ValidKey, """{"id":2}""", cancellationToken);

        await RunServiceAsync(topic, $"hosted-malformed-{Guid.NewGuid():N}", processed,
            new DeadLetterOptions { BootstrapServers = KafkaContainer.BootstrapServers },
            policy, strictManualCommit: false, _ => processed.Contains(2), cancellationToken);

        await Assert.That(policy.Calls).IsEqualTo(2);
        await Assert.That(processed.ToArray()).IsEquivalentTo([2], EqualityComparer<int>.Default);
        List<ConsumeResult<string, string>> deadLetters = await ReadAllAsync(deadLetterTopic, 1, cancellationToken);
        await Assert.That(deadLetters.Count).IsEqualTo(1);
        await Assert.That(deadLetters[0].Value).IsEqualTo(Malformed);
    }

    [Test]
    [Timeout(120_000)]
    public async Task MalformedRecord_WithoutDeadLetterQueue_StopsService(CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        var processed = new ConcurrentQueue<int>();
        await using IKafkaProducer<string, string> producer = await CreateProducerAsync(cancellationToken);
        await producer.ProduceAsync(topic, ValidKey, """{"id":1}""", cancellationToken);
        await producer.ProduceAsync(topic, ValidKey, Malformed, cancellationToken);
        await using OrderService service = await CreateServiceAsync(
            topic, $"hosted-malformed-{Guid.NewGuid():N}", processed, options: null, policy: null,
            strictManualCommit: false, cancellationToken);

        await service.StartAsync(cancellationToken);
        RecordDeserializationException? exception = await Assert.That(
                async () => await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken))
            .Throws<RecordDeserializationException>();

        await Assert.That(exception!.Offset).IsEqualTo(1L);
        await Assert.That(processed.ToArray()).IsEquivalentTo([1], EqualityComparer<int>.Default);
        await service.StopAsync(cancellationToken);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(120_000)]
    public async Task SchemaRegistryUnavailableOnce_RecordIsReadAgain_ServiceContinues(
        bool deadLetterQueue, CancellationToken cancellationToken)
    {
        using var handler = new UnavailableOnceHandler(failingSchemaId: 2);
        // Without client retries, so that the service has to recover from the failure.
        using var registry = new SchemaRegistryClient(
            new SchemaRegistryConfig { Url = "http://registry.invalid", MaxRetries = 0 }, handler);
        await using var deserializer = new JsonSchemaRegistryDeserializer<Order>(registry, HostedOrderJsonContext.Default.Order);

        await AssertEveryRecordProcessedInOrderAsync(deserializer, deadLetterQueue, cancellationToken);

        await Assert.That(handler.Failures).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(120_000)]
    public async Task KmsUnavailableOnce_RecordIsReadAgain_ServiceContinues(
        bool deadLetterQueue, CancellationToken cancellationToken)
    {
        using var handler = new UnavailableOnceKmsHandler();
        using var kms = new AwsKmsProvider(new AmazonKeyManagementServiceConfig
        {
            ServiceURL = "http://kms.invalid",
            AuthenticationRegion = "eu-west-2",
            DefaultAWSCredentials = new BasicAWSCredentials("access", "secret"),
            HttpClientFactory = new KmsHttpClientFactory(handler),
            MaxErrorRetry = 0
        });

        await AssertEveryRecordProcessedInOrderAsync(
            new KmsOrderDeserializer(new SchemaRegistryKmsProviderRegistry([kms])), deadLetterQueue, cancellationToken);

        await Assert.That(handler.Requests).IsEqualTo(4);
    }

    private async Task AssertEveryRecordProcessedInOrderAsync(
        IDeserializer<Order> deserializer, bool deadLetterQueue, CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string deadLetterTopic = topic + ".DLQ";
        await KafkaContainer.CreateTopicAsync(deadLetterTopic, partitions: 1);
        string groupId = $"hosted-registry-{Guid.NewGuid():N}";
        var processed = new ConcurrentQueue<int>();
        await using (IKafkaProducer<string, byte[]> producer = await Kafka.CreateProducer<string, byte[]>()
                         .WithBootstrapServers(KafkaContainer.BootstrapServers)
                         .BuildAsync(cancellationToken))
        {
            for (int id = 1; id <= 3; id++)
            {
                await producer.ProduceAsync(topic, ValidKey, CreateRegistryPayload(id), cancellationToken);
            }
        }

        IKafkaConsumer<string, Order> consumer = await Kafka.CreateConsumer<string, Order>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithKeyDeserializer(new JsonSerializer<string>(HostedOrderJsonContext.Default.String))
            .WithValueDeserializer(deserializer)
            .BuildAsync(cancellationToken);
        DeadLetterOptions? options = deadLetterQueue
            ? new DeadLetterOptions { BootstrapServers = KafkaContainer.BootstrapServers }
            : null;
        await using (var service = new OrderService(consumer, topic, processed, options, policy: null, storeOffsets: false))
        {
            await service.StartAsync(cancellationToken);
            await WaitForConditionAsync(
                () => processed.Contains(3) || service.ExecuteTask!.IsCompleted, TimeSpan.FromSeconds(45));
            await Assert.That(service.ExecuteTask!.IsCompleted).IsFalse();
            await service.StopAsync(cancellationToken);
        }

        await Assert.That(processed.SequenceEqual([1, 2, 3])).IsTrue();
        await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
        IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync(
            groupId, cancellationToken: cancellationToken);
        await Assert.That(offsets[new TopicPartition(topic, 0)]).IsEqualTo(3L);
        await Assert.That(await ReadAllAsync(deadLetterTopic, 0, cancellationToken)).IsEmpty();
    }

    [Test]
    [Arguments(HttpStatusCode.Unauthorized, """{"error":"invalid_client"}""")]
    [Arguments(HttpStatusCode.OK, "<html>Sign in</html>")]
    [Timeout(120_000)]
    public async Task SchemaRegistryTokenRequestFails_ServiceStops_RecordIsNotMovedOrCommitted(
        HttpStatusCode status, string body, CancellationToken cancellationToken)
    {
        using var tokenClient = new HttpClient(new TokenEndpointHandler(status, body));
        using var tokenProvider = new OAuthBearerTokenProvider(
            new OAuthBearerConfig { TokenEndpointUrl = "http://auth.invalid/token", ClientId = "orders", ClientSecret = "expired" },
            tokenClient);
        using var handler = new UnavailableOnceHandler(failingSchemaId: 0);
        using var registry = new SchemaRegistryClient(
            new SchemaRegistryConfig
            {
                Url = "http://registry.invalid",
                OAuthBearerTokenProvider = tokenProvider.GetTokenAsync
            },
            handler);
        await using var deserializer = new JsonSchemaRegistryDeserializer<Order>(registry, HostedOrderJsonContext.Default.Order);

        await AssertServiceStopsAsync(deserializer, cancellationToken);
    }

    [Test]
    [Timeout(120_000)]
    public async Task KmsProviderMissing_ServiceStops_RecordIsNotMovedOrCommitted(CancellationToken cancellationToken)
    {
        await AssertServiceStopsAsync(
            new KmsOrderDeserializer(new SchemaRegistryKmsProviderRegistry([])), cancellationToken);
    }

    [Test]
    [Timeout(120_000)]
    public async Task RuleHandlerMissing_ServiceStops_RecordIsNotMovedOrCommitted(CancellationToken cancellationToken)
    {
        using var handler = new UnavailableOnceHandler(
            failingSchemaId: 0,
            ruleSet: """{"domainRules":[{"name":"encrypt","kind":"TRANSFORM","mode":"WRITEREAD","type":"ENCRYPT"}]}""");
        using var registry = new SchemaRegistryClient(
            new SchemaRegistryConfig { Url = "http://registry.invalid", MaxRetries = 0 }, handler);
        await using var deserializer = new JsonSchemaRegistryDeserializer<Order>(
            registry, HostedOrderJsonContext.Default.Order, ruleExecutor: new SchemaRegistryRuleExecutor([]));

        RecordDeserializationException exception = await AssertServiceStopsAsync(deserializer, cancellationToken);

        await Assert.That(exception.InnerException).IsTypeOf<SchemaRegistryRuleException>();
    }

    private async Task<RecordDeserializationException> AssertServiceStopsAsync(
        IDeserializer<Order> deserializer, CancellationToken cancellationToken)
    {
        RecordDeserializationException? exception;
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string deadLetterTopic = topic + ".DLQ";
        await KafkaContainer.CreateTopicAsync(deadLetterTopic, partitions: 1);
        string groupId = $"hosted-stop-{Guid.NewGuid():N}";
        var processed = new ConcurrentQueue<int>();
        await using (IKafkaProducer<string, byte[]> producer = await Kafka.CreateProducer<string, byte[]>()
                         .WithBootstrapServers(KafkaContainer.BootstrapServers)
                         .BuildAsync(cancellationToken))
        {
            await producer.ProduceAsync(topic, ValidKey, CreateRegistryPayload(1), cancellationToken);
        }

        IKafkaConsumer<string, Order> consumer = await Kafka.CreateConsumer<string, Order>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithKeyDeserializer(new JsonSerializer<string>(HostedOrderJsonContext.Default.String))
            .WithValueDeserializer(deserializer)
            .BuildAsync(cancellationToken);
        var options = new DeadLetterOptions { BootstrapServers = KafkaContainer.BootstrapServers };
        await using (var service = new OrderService(consumer, topic, processed, options, policy: null, storeOffsets: false))
        {
            await service.StartAsync(cancellationToken);
            exception = await Assert.That(
                    async () => await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken))
                .Throws<RecordDeserializationException>();
            await Assert.That(exception!.Offset).IsEqualTo(0L);
            await service.StopAsync(cancellationToken);
        }

        await Assert.That(processed).IsEmpty();
        await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
        IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync(
            groupId, cancellationToken: cancellationToken);
        await Assert.That(offsets.GetValueOrDefault(new TopicPartition(topic, 0))).IsLessThanOrEqualTo(0L);
        await Assert.That(await ReadAllAsync(deadLetterTopic, 0, cancellationToken)).IsEmpty();
        return exception;
    }

    /// <summary>Schema Registry wire format: a zero byte, the big-endian schema ID, then the JSON.</summary>
    private static byte[] CreateRegistryPayload(int id)
    {
        byte[] json = Encoding.UTF8.GetBytes($$"""{"id":{{id}}}""");
        byte[] payload = new byte[5 + json.Length];
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(1), id);
        json.CopyTo(payload, 5);
        return payload;
    }

    private async Task<IKafkaProducer<string, string>> CreateProducerAsync(CancellationToken cancellationToken)
    {
        return await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .BuildAsync(cancellationToken);
    }

    private async Task RunServiceAsync(
        string topic,
        string groupId,
        ConcurrentQueue<int> processed,
        DeadLetterOptions options,
        IDeadLetterPolicy<string, Order>? policy,
        bool strictManualCommit,
        Func<OrderService, bool> stopWhen,
        CancellationToken cancellationToken)
    {
        await using OrderService service = await CreateServiceAsync(
            topic, groupId, processed, options, policy, strictManualCommit, cancellationToken);
        await service.StartAsync(cancellationToken);
        await WaitForConditionAsync(
            () => stopWhen(service) || service.ExecuteTask!.IsCompleted, TimeSpan.FromSeconds(45));
        await Assert.That(service.ExecuteTask!.IsCompleted).IsFalse();
        await service.StopAsync(cancellationToken);
    }

    private async Task<OrderService> CreateServiceAsync(
        string topic,
        string groupId,
        ConcurrentQueue<int> processed,
        DeadLetterOptions? options,
        IDeadLetterPolicy<string, Order>? policy,
        bool strictManualCommit,
        CancellationToken cancellationToken)
    {
        ConsumerBuilder<string, Order> builder = Kafka.CreateConsumer<string, Order>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithKeyDeserializer(new JsonSerializer<string>(HostedOrderJsonContext.Default.String))
            .WithValueDeserializer(new JsonSerializer<Order>(HostedOrderJsonContext.Default.Order));
        if (strictManualCommit)
        {
            builder.WithOffsetCommitMode(OffsetCommitMode.Manual).WithAutoOffsetStore(false);
        }

        IKafkaConsumer<string, Order> consumer = await builder.BuildAsync(cancellationToken);
        return new OrderService(consumer, topic, processed, options, policy, strictManualCommit);
    }

    /// <summary>Reads until the topic has no more records, so an unexpected extra copy is returned too.</summary>
    private async Task<List<ConsumeResult<string, string>>> ReadAllAsync(
        string topic, int expected, CancellationToken cancellationToken)
    {
        await using IKafkaConsumer<string, string> reader = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .BuildAsync(cancellationToken);
        reader.Partitions.Assign(new TopicPartition(topic, 0));
        var records = new List<ConsumeResult<string, string>>();
        while (await reader.ConsumeOneAsync(
                   TimeSpan.FromSeconds(records.Count < expected ? 30 : 2), cancellationToken) is { } record)
        {
            // Headers borrow the fetch buffer: keep a copy that outlives the next read.
            records.Add(new ConsumeResult<string, string>(
                record.Topic, record.Partition, record.Offset,
                Encoding.UTF8.GetBytes(record.Key!), false, Encoding.UTF8.GetBytes(record.Value), false,
                record.Headers.Select(header => new Header(header.Key, header.Value.ToArray())).ToList(),
                record.TimestampMs, record.TimestampType, record.LeaderEpoch,
                Serializers.String, Serializers.String));
        }

        return records;
    }

    private static string? GetHeader(ConsumeResult<string, string> record, string key)
    {
        return record.Headers.Single(header => header.Key == key).GetValueAsString();
    }

    internal sealed record Order(int Id);

    /// <summary>Answers every schema lookup, except the first one for a given ID, which gets HTTP 503.</summary>
    private sealed class UnavailableOnceHandler(int failingSchemaId, string ruleSet = "null") : HttpMessageHandler
    {
        private int _failures;

        public int Failures => Volatile.Read(ref _failures);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith($"/schemas/ids/{failingSchemaId}", StringComparison.Ordinal)
                && Interlocked.CompareExchange(ref _failures, 1, 0) == 0)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$"""{"schemaType":"JSON","schema":"{\"type\":\"object\"}","ruleSet":{{ruleSet}}}""",
                    Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class TokenEndpointHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    /// <summary>Unwraps a key for every record, as the first record with an uncached key does.</summary>
    private sealed class KmsOrderDeserializer(SchemaRegistryKmsProviderRegistry kms) : IDeserializer<Order>
    {
        private static readonly SchemaRegistryKmsKeyReference s_key = new()
        {
            KmsType = AwsKmsProvider.DefaultType,
            KmsKeyId = "alias/orders"
        };

        public Order Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            _ = kms.UnwrapKeyAsync(new byte[] { 1 }, s_key).AsTask().GetAwaiter().GetResult();
            return System.Text.Json.JsonSerializer.Deserialize(data.Span[5..], HostedOrderJsonContext.Default.Order)!;
        }
    }

    /// <summary>Answers the second decrypt request with HTTP 503 and every other one with a key.</summary>
    private sealed class UnavailableOnceKmsHandler : HttpMessageHandler
    {
        private int _requests;

        public int Requests => Volatile.Read(ref _requests);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            bool unavailable = Interlocked.Increment(ref _requests) == 2;
            return Task.FromResult(new HttpResponseMessage(
                unavailable ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
            {
                Content = new StringContent(
                    unavailable ? "{}" : """{"KeyId":"orders","Plaintext":"AQID"}""",
                    Encoding.UTF8, "application/x-amz-json-1.1")
            });
        }
    }

    private sealed class KmsHttpClientFactory(HttpMessageHandler handler) : Amazon.Runtime.HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig)
        {
            return new HttpClient(handler, disposeHandler: false);
        }
    }

    private sealed class FailOncePolicy(string topic) : IDeadLetterPolicy<string, Order>
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public bool ShouldDeadLetter(ConsumeResult<string, Order> result, Exception exception, int failureCount)
        {
            return false;
        }

        public string GetDeadLetterTopic(string sourceTopic)
        {
            return Interlocked.Increment(ref _calls) == 1
                ? throw new InvalidOperationException("The dead-letter topic is not known yet.")
                : topic;
        }
    }

    private sealed class OrderService(
        IKafkaConsumer<string, Order> consumer,
        string topic,
        ConcurrentQueue<int> processed,
        DeadLetterOptions? options,
        IDeadLetterPolicy<string, Order>? policy,
        bool storeOffsets)
        : KafkaConsumerService<string, Order>(
            consumer,
            GlobalTestSetup.GetLoggerFactory().CreateLogger<OrderService>(),
            options,
            retryPolicy: null,
            serviceOptions: null,
            policy)
    {
        private readonly IKafkaConsumer<string, Order> _orders = consumer;

        protected override IEnumerable<string> Topics => [topic];

        public long? GetPosition(TopicPartition partition)
        {
            return _orders.Positions.GetPosition(partition);
        }

        protected override ValueTask ProcessAsync(ConsumeResult<string, Order> result, CancellationToken cancellationToken)
        {
            if (storeOffsets)
            {
                _orders.StoreOffset(result);
            }

            processed.Enqueue(result.Value.Id);
            return ValueTask.CompletedTask;
        }
    }
}

// Source-generated: the tests also run as NativeAOT, where reflection-based JSON is disabled.
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(HostedDeserializationFailureTests.Order))]
internal sealed partial class HostedOrderJsonContext : JsonSerializerContext;
