using Dekaf.Producer;

namespace Dekaf.Tests.Unit.Builder;

public class ProducerBuilderValidationTests
{
    private const int DefaultIdempotentMaxInFlight = 5;
    private const int DefaultNonIdempotentMaxInFlight = 100;

    #region Build Validation

    [Test]
    public async Task Build_WithoutBootstrapServers_ThrowsInvalidOperationException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        Func<IKafkaProducer<string, string>> act = () => builder.Build();

        await Assert.That(act).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Build_WithBootstrapServers_Succeeds()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .Build();

        await Assert.That(producer).IsNotNull();
    }

    [Test]
    public async Task WithBootstrapServers_InvalidEndpoint_ThrowsArgumentException()
    {
        Func<ProducerBuilder<string, string>> act = () => Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("not-an-endpoint");

        await Assert.That(act).Throws<ArgumentException>()
            .And.HasMessageContaining("Expected [PROTOCOL://]host:port");
    }

    [Test]
    public async Task Build_WithUnsupportedKeyType_ThrowsInvalidOperationException()
    {
        ProducerBuilder<DateTime, string> builder = Kafka.CreateProducer<DateTime, string>()
            .WithBootstrapServers("localhost:9092");

        Func<IKafkaProducer<DateTime, string>> act = () => builder.Build();

        await Assert.That(act).Throws<InvalidOperationException>()
            .And.HasMessageContaining("key serializer")
            .And.HasMessageContaining("WithKeySerializer");
    }

    [Test]
    public async Task Build_WithUnsupportedValueType_ThrowsInvalidOperationException()
    {
        ProducerBuilder<string, DateTime> builder = Kafka.CreateProducer<string, DateTime>()
            .WithBootstrapServers("localhost:9092");

        Func<IKafkaProducer<string, DateTime>> act = () => builder.Build();

        await Assert.That(act).Throws<InvalidOperationException>()
            .And.HasMessageContaining("value serializer")
            .And.HasMessageContaining("WithValueSerializer");
    }

    [Test]
    public async Task Build_WithBrotliCompression_ThrowsNotSupportedException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .UseCompression(Dekaf.Protocol.Records.CompressionType.Brotli);

        Func<IKafkaProducer<string, string>> act = () => builder.Build();

        await Assert.That(act).Throws<NotSupportedException>()
            .And.HasMessageContaining("Brotli");
    }

    [Test]
    public async Task Build_WithArenaCapacityBelowBatchMinimum_ThrowsInvalidOperationException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithBatchSize(1024)
            .WithArenaCapacity(1024);

        Func<IKafkaProducer<string, string>> act = () => builder.Build();

        await Assert.That(act).Throws<InvalidOperationException>()
            .And.HasMessageContaining("ArenaCapacity")
            .And.HasMessageContaining("BatchSize");
    }

    [Test]
    public async Task WithPartitionerAvailabilityTimeout_WhenNegative_ThrowsArgumentOutOfRangeException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        Func<ProducerBuilder<string, string>> act = () => builder.WithPartitionerAvailabilityTimeout(TimeSpan.FromMilliseconds(-1));

        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task BuildForTopic_WithNullTopic_ThrowsArgumentNullException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092");

        Func<ITopicProducer<string, string>> act = () => builder.BuildForTopic(null!);

        await Assert.That(act).Throws<ArgumentNullException>();
    }

    #endregion

    #region Chaining Tests

    [Test]
    public async Task WithBootstrapServers_String_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.WithBootstrapServers("localhost:9092");
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithBootstrapServers_Array_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.WithBootstrapServers("host1:9092", "host2:9092");
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithClientId_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.WithClientId("my-client");
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithAcks_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.WithAcks(Dekaf.Producer.Acks.Leader);
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithLinger_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.WithLinger(TimeSpan.FromMilliseconds(5));
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithLinger_OutsideMillisecondRange_ThrowsArgumentOutOfRangeException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        await Assert.That(() => builder.WithLinger(TimeSpan.FromMilliseconds(-1)))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => builder.WithLinger(TimeSpan.FromTicks(-1)))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => builder.WithLinger(TimeSpan.FromMilliseconds((double)int.MaxValue + 1)))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task WithLinger_Zero_SetsZeroLinger()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithLinger(TimeSpan.Zero)
            .Build();

        await Assert.That(GetOptions(producer).LingerMs).IsEqualTo(0);
    }

    [Test]
    public async Task Build_DeliveryTimeoutEqualToRequestTimeoutPlusLinger_Succeeds()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithRequestTimeout(TimeSpan.FromMilliseconds(30_000))
            .WithLinger(TimeSpan.FromMilliseconds(5))
            .WithDeliveryTimeout(TimeSpan.FromMilliseconds(30_005))
            .Build();

        await Assert.That(producer).IsNotNull();
    }

    [Test]
    public async Task Build_DeliveryTimeoutGreaterThanRequestTimeoutPlusLinger_Succeeds()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithRequestTimeout(TimeSpan.FromMilliseconds(30_000))
            .WithLinger(TimeSpan.FromMilliseconds(5))
            .WithDeliveryTimeout(TimeSpan.FromMilliseconds(30_006))
            .Build();

        await Assert.That(producer).IsNotNull();
    }

    [Test]
    public async Task Build_DeliveryTimeoutBelowRequestTimeoutPlusLinger_ThrowsWithEffectiveValues()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithRequestTimeout(TimeSpan.FromMilliseconds(30_000))
            .WithLinger(TimeSpan.FromMilliseconds(5))
            .WithDeliveryTimeout(TimeSpan.FromMilliseconds(30_004));

        Func<IKafkaProducer<string, string>> act = () => builder.Build();

        await Assert.That(act).Throws<InvalidOperationException>()
            .And.HasMessageContaining("DeliveryTimeoutMs (30004)")
            .And.HasMessageContaining("RequestTimeoutMs (30000)")
            .And.HasMessageContaining("LingerMs (5)")
            .And.HasMessageContaining("30005");
    }

    [Test]
    public async Task Build_ResponseTimeoutBelowRequestTimeout_AllowsShorterDeliveryTimeout()
    {
        // The broker keeps the default request timeout as its replication wait, while the
        // client gives up on a silent connection sooner and retries within a short delivery timeout.
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithRequestTimeout(TimeSpan.FromSeconds(30))
            .WithResponseTimeout(TimeSpan.FromSeconds(5))
            .WithDeliveryTimeout(TimeSpan.FromSeconds(10))
            .Build();

        ProducerOptions options = GetOptions(producer);
        await Assert.That(options.RequestTimeoutMs).IsEqualTo(30_000);
        await Assert.That(options.ResponseTimeoutMs).IsEqualTo(5_000);
        await Assert.That(options.EffectiveResponseTimeoutMs).IsEqualTo(5_000);
        await Assert.That(options.DeliveryTimeoutMs).IsEqualTo(10_000);
    }

    [Test]
    public async Task Build_DeliveryTimeoutBelowResponseTimeoutPlusLinger_ThrowsNamingResponseTimeout()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithRequestTimeout(TimeSpan.FromSeconds(30))
            .WithResponseTimeout(TimeSpan.FromSeconds(10))
            .WithLinger(TimeSpan.FromMilliseconds(5))
            .WithDeliveryTimeout(TimeSpan.FromMilliseconds(10_004));

        Func<IKafkaProducer<string, string>> act = () => builder.Build();

        await Assert.That(act).Throws<InvalidOperationException>()
            .And.HasMessageContaining("DeliveryTimeoutMs (10004)")
            .And.HasMessageContaining("ResponseTimeoutMs (10000)")
            .And.HasMessageContaining("10005");
    }

    [Test]
    public async Task Build_ResponseTimeoutAboveDefaultDeliveryTimeout_ThrowsInsteadOfRaisingDefault()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithResponseTimeout(TimeSpan.FromMinutes(5));

        Func<IKafkaProducer<string, string>> act = () => builder.Build();

        await Assert.That(act).Throws<InvalidOperationException>()
            .And.HasMessageContaining("ResponseTimeoutMs (300000)");
    }

    [Test]
    public async Task Build_SharedClient_ResponseTimeoutKeepsClientRequestTimeout()
    {
        await using KafkaClient client = Kafka.Connect(
            "localhost:9092", builder => builder.WithRequestTimeout(TimeSpan.FromSeconds(40)));

        await using IKafkaProducer<string, string> producer = client.CreateProducer<string, string>()
            .WithResponseTimeout(TimeSpan.FromSeconds(5))
            .WithDeliveryTimeout(TimeSpan.FromSeconds(10))
            .Build();

        ProducerOptions options = GetOptions(producer);
        await Assert.That(options.RequestTimeoutMs).IsEqualTo(40_000);
        await Assert.That(options.EffectiveResponseTimeoutMs).IsEqualTo(5_000);
    }

    [Test]
    public async Task Build_ResponseTimeout_AppliesToProducerConnections()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithRequestTimeout(TimeSpan.FromSeconds(30))
            .WithResponseTimeout(TimeSpan.FromSeconds(5))
            .Build();

        object pool = GetPrivateField(producer, "_connectionPool");
        var connectionOptions = (Dekaf.Networking.ConnectionOptions)GetPrivateField(pool, "_connectionOptions");

        await Assert.That(connectionOptions.RequestTimeout).IsEqualTo(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task Build_HighThroughputProfileUsesEffectiveLingerForDeliveryTimeoutValidation()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithRequestTimeout(TimeSpan.FromMilliseconds(30_000))
            .WithDeliveryTimeout(TimeSpan.FromMilliseconds(30_099))
            .ForHighThroughput();

        Func<IKafkaProducer<string, string>> act = () => builder.Build();

        await Assert.That(act).Throws<InvalidOperationException>()
            .And.HasMessageContaining("LingerMs (100)")
            .And.HasMessageContaining("30100");
    }

    [Test]
    public async Task Build_DefaultTimeouts()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .Build();

        ProducerOptions options = GetOptions(producer);

        await Assert.That(options.DeliveryTimeoutMs).IsEqualTo(120_000);
        await Assert.That(options.RequestTimeoutMs).IsEqualTo(15_000);
        await Assert.That(options.ResponseTimeoutMs).IsNull();
        await Assert.That(options.EffectiveResponseTimeoutMs).IsEqualTo(15_000);
        await Assert.That(options.LingerMs).IsEqualTo(0);
    }

    [Test]
    public async Task Build_SharedClient_RequestTimeoutDefaultsToClientRequestTimeout()
    {
        await using KafkaClient defaultClient = Kafka.Connect("localhost:9092");
        await using KafkaClient configuredClient = Kafka.Connect(
            "localhost:9092", builder => builder.WithRequestTimeout(TimeSpan.FromSeconds(20)));

        await using IKafkaProducer<string, string> defaultProducer = defaultClient.CreateProducer<string, string>().Build();
        await using IKafkaProducer<string, string> configuredProducer = configuredClient.CreateProducer<string, string>().Build();

        await Assert.That(GetOptions(defaultProducer).RequestTimeoutMs).IsEqualTo(30_000);
        await Assert.That(GetOptions(configuredProducer).RequestTimeoutMs).IsEqualTo(20_000);
    }

    [Test]
    public async Task Build_SharedClient_LongClientRequestTimeout_RaisesDefaultDeliveryTimeout()
    {
        await using KafkaClient client = Kafka.Connect(
            "localhost:9092", builder => builder.WithRequestTimeout(TimeSpan.FromMinutes(5)));

        await using IKafkaProducer<string, string> producer = client.CreateProducer<string, string>()
            .WithLinger(TimeSpan.FromMilliseconds(5))
            .Build();

        ProducerOptions options = GetOptions(producer);
        await Assert.That(options.RequestTimeoutMs).IsEqualTo(300_000);
        await Assert.That(options.DeliveryTimeoutMs).IsEqualTo(300_005);
    }

    [Test]
    public async Task Build_SharedClient_LongClientRequestTimeout_ExplicitDeliveryTimeoutStillValidated()
    {
        await using KafkaClient client = Kafka.Connect(
            "localhost:9092", builder => builder.WithRequestTimeout(TimeSpan.FromMinutes(5)));

        Func<IKafkaProducer<string, string>> act = () => client.CreateProducer<string, string>()
            .WithDeliveryTimeout(TimeSpan.FromMinutes(2))
            .Build();

        await Assert.That(act).Throws<InvalidOperationException>()
            .And.HasMessageContaining("RequestTimeoutMs (300000)");
    }

    [Test]
    public async Task Build_SharedClient_ExplicitRequestTimeoutWins()
    {
        await using KafkaClient client = Kafka.Connect("localhost:9092");

        await using IKafkaProducer<string, string> producer = client.CreateProducer<string, string>()
            .WithRequestTimeout(TimeSpan.FromSeconds(10))
            .Build();

        await Assert.That(GetOptions(producer).RequestTimeoutMs).IsEqualTo(10_000);
    }

    [Test]
    public async Task Build_LargeTimeoutsAtValidBoundary_Succeeds()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithRequestTimeout(TimeSpan.FromMilliseconds(int.MaxValue - 1L))
            .WithLinger(TimeSpan.FromMilliseconds(1))
            .WithDeliveryTimeout(TimeSpan.FromMilliseconds(int.MaxValue))
            .Build();

        await Assert.That(producer).IsNotNull();
    }

    [Test]
    public async Task Build_LargeTimeoutSum_DoesNotOverflow()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithRequestTimeout(TimeSpan.FromMilliseconds(int.MaxValue))
            .WithLinger(TimeSpan.FromMilliseconds(int.MaxValue))
            .WithDeliveryTimeout(TimeSpan.FromMilliseconds(int.MaxValue));

        Func<IKafkaProducer<string, string>> act = () => builder.Build();

        await Assert.That(act).Throws<InvalidOperationException>()
            .And.HasMessageContaining("4294967294");
    }

    [Test]
    public async Task WithBatchSize_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.WithBatchSize(2048);
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithBufferMemory_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.WithBufferMemory(1024);
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithBufferMemoryAllocationStrategy_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.WithBufferMemoryAllocationStrategy(
            BufferMemoryAllocationStrategy.Incremental);
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithBufferMemoryAllocationStrategy_InvalidValue_Throws()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        await Assert.That(() => builder.WithBufferMemoryAllocationStrategy(
                (BufferMemoryAllocationStrategy)42))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task WithTransactionalId_Null_ThrowsArgumentNullException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        ArgumentNullException? exception = await Assert.That(() => builder.WithTransactionalId(null!))
            .Throws<ArgumentNullException>();

        await Assert.That(exception!.ParamName).IsEqualTo("transactionalId");
    }

    [Test]
    [Arguments("")]
    [Arguments(" ")]
    [Arguments("\t\r\n")]
    [Arguments("\u2003")]
    public async Task WithTransactionalId_Blank_ThrowsArgumentException(string transactionalId)
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        ArgumentException? exception = await Assert.That(() => builder.WithTransactionalId(transactionalId))
            .Throws<ArgumentException>();

        await Assert.That(exception!.ParamName).IsEqualTo("transactionalId");
    }

    [Test]
    public async Task WithTransactionalId_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.WithTransactionalId("txn-1");
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithInlineTransactionCompletions_Disabled_WiresProducerOption()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithTransactionalId("txn-1")
            .WithInlineTransactionCompletions(false)
            .Build();

        ProducerOptions options = GetOptions(producer);

        await Assert.That(options.InlineTransactionCompletions).IsFalse();
    }

    [Test]
    public async Task UseGzipCompression_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.UseGzipCompression();
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task UseCompression_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.UseCompression(Dekaf.Protocol.Records.CompressionType.Zstd);
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithPartitioner_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.WithPartitioner(Dekaf.Producer.PartitionerType.RoundRobin);
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithAdaptivePartitioning_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.WithAdaptivePartitioning(false);
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithPartitionerAvailabilityTimeout_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.WithPartitionerAvailabilityTimeout(TimeSpan.FromMilliseconds(5));
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithPartitionerIgnoreKeys_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.WithPartitionerIgnoreKeys();
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithClientRackAndRackAwarePartitioning_SetOptions()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithClientRack("rack-a")
            .WithRackAwarePartitioning()
            .Build();

        ProducerOptions options = GetOptions(producer);

        await Assert.That(options.ClientRack).IsEqualTo("rack-a");
        await Assert.That(options.EnableRackAwarePartitioning).IsTrue();
    }

    [Test]
    public async Task WithClientRack_WhenNull_ThrowsArgumentNullException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        await Assert.That(() => builder.WithClientRack(null!)).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task UseTls_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.UseTls();
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithSaslPlain_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.WithSaslPlain("user", "pass");
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithSaslScramSha256_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.WithSaslScramSha256("user", "pass");
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithSaslScramSha512_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.WithSaslScramSha512("user", "pass");
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    #endregion

    #region Preset Methods

    [Test]
    public async Task ForHighThroughput_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.ForHighThroughput();
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task ForLowLatency_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.ForLowLatency();
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task ForReliability_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.ForReliability();
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task ForHighThroughput_ThenBuild_Succeeds()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .ForHighThroughput()
            .Build();

        await Assert.That(producer).IsNotNull();
    }

    [Test]
    public async Task ForLowLatency_ThenBuild_Succeeds()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .ForLowLatency()
            .Build();

        await Assert.That(producer).IsNotNull();
    }

    [Test]
    public async Task ForReliability_ThenBuild_Succeeds()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .ForReliability()
            .Build();

        await Assert.That(producer).IsNotNull();
    }

    #endregion

    #region Idempotence Validation

    [Test]
    public async Task Build_WithTransactionalIdAndIdempotenceDisabled_ThrowsInvalidOperationException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithTransactionalId("txn-1")
            .WithIdempotence(false);

        Func<IKafkaProducer<string, string>> act = () => builder.Build();

        await Assert.That(act).Throws<InvalidOperationException>()
            .And.HasMessageContaining("Idempotence cannot be disabled when TransactionalId is set");
    }

    [Test]
    public async Task Build_WithIdempotenceEnabledAndAcksNone_ThrowsInvalidOperationException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithIdempotence(true)
            .WithAcks(Dekaf.Producer.Acks.None);

        Func<IKafkaProducer<string, string>> act = () => builder.Build();

        await Assert.That(act).Throws<InvalidOperationException>()
            .And.HasMessageContaining("Acks.None is incompatible");
    }

    [Test]
    public async Task Build_WithDefaultIdempotenceAndAcksNone_ThrowsInvalidOperationException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithAcks(Dekaf.Producer.Acks.None);

        Func<IKafkaProducer<string, string>> act = () => builder.Build();

        await Assert.That(act).Throws<InvalidOperationException>()
            .And.HasMessageContaining("Acks.None is incompatible");
    }

    [Test]
    public async Task Build_WithIdempotenceAndZeroRetries_ThrowsInvalidOperationException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithRetries(0);

        Func<IKafkaProducer<string, string>> act = () => builder.Build();

        await Assert.That(act).Throws<InvalidOperationException>()
            .And.HasMessageContaining("Retries must be at least 1 when idempotence is enabled");
    }

    [Test]
    public async Task Constructor_WithIdempotenceAndZeroRetries_ThrowsInvalidOperationException()
    {
        var options = new Dekaf.Producer.ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            Retries = 0
        };

        Func<KafkaProducer<string, string>> act = () => new Dekaf.Producer.KafkaProducer<string, string>(
            options, Dekaf.Serialization.Serializers.String, Dekaf.Serialization.Serializers.String);

        await Assert.That(act).Throws<InvalidOperationException>()
            .And.HasMessageContaining("Retries must be at least 1 when idempotence is enabled");
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    [Arguments(-2)]
    public async Task Constructor_WithNonPositiveResponseTimeout_ThrowsArgumentOutOfRangeException(int responseTimeoutMs)
    {
        var options = new Dekaf.Producer.ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ResponseTimeoutMs = responseTimeoutMs
        };

        Func<KafkaProducer<string, string>> act = () => new Dekaf.Producer.KafkaProducer<string, string>(
            options, Dekaf.Serialization.Serializers.String, Dekaf.Serialization.Serializers.String);

        await Assert.That(act).Throws<ArgumentOutOfRangeException>()
            .And.HasMessageContaining("ResponseTimeoutMs");
    }

    [Test]
    public async Task Build_WithIdempotenceDisabledAndZeroRetries_Succeeds()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithIdempotence(false)
            .WithRetries(0)
            .Build();

        await Assert.That(producer).IsNotNull();
    }

    [Test]
    public async Task WithRequestLimitsAndCloseTimeout_SetOptions()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithMaxInFlightRequestsPerConnection(3)
            .WithRetries(7)
            .WithCloseTimeout(TimeSpan.FromSeconds(5))
            .WithMaxRequestSize(8 * 1024 * 1024)
            .Build();

        ProducerOptions options = GetOptions(producer);

        await Assert.That(options.MaxInFlightRequestsPerConnection).IsEqualTo(3);
        await Assert.That(options.Retries).IsEqualTo(7);
        await Assert.That(options.CloseTimeoutMs).IsEqualTo(5000);
        await Assert.That(options.MaxRequestSize).IsEqualTo(8 * 1024 * 1024);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(int.MaxValue)]
    public async Task WithCloseTimeout_ValidBoundary_SetsOption(int milliseconds)
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithCloseTimeout(TimeSpan.FromMilliseconds(milliseconds))
            .Build();

        await Assert.That(GetOptions(producer).CloseTimeoutMs).IsEqualTo(milliseconds);
    }

    [Test]
    [Arguments(-TimeSpan.TicksPerMillisecond)]
    [Arguments(1L)]
    [Arguments(TimeSpan.TicksPerMillisecond - 1)]
    [Arguments((int.MaxValue + 1L) * TimeSpan.TicksPerMillisecond)]
    public async Task WithCloseTimeout_OutOfRange_ThrowsArgumentOutOfRangeException(long ticks)
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        await Assert.That(() => builder.WithCloseTimeout(TimeSpan.FromTicks(ticks)))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(0)]
    [Arguments(1_000_001)]
    public async Task WithMaxInFlightRequestsPerConnection_OutOfRange_ThrowsArgumentOutOfRangeException(int value)
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        await Assert.That(() => builder.WithMaxInFlightRequestsPerConnection(value))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task WithMaxInFlightRequestsPerConnection_SharedClient_ThrowsInvalidOperationException()
    {
        await using KafkaClient client = Kafka.Connect("localhost:9092");
        ProducerBuilder<string, string> builder = client.CreateProducer<string, string>();

        await Assert.That(() => builder.WithMaxInFlightRequestsPerConnection(1))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task WithRetriesAndMaxRequestSize_OutOfRange_ThrowArgumentOutOfRangeException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        await Assert.That(() => builder.WithRetries(-1)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => builder.WithMaxRequestSize(0)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Build_WithIdempotenceDisabledAndAcksNone_Succeeds()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithIdempotence(false)
            .WithAcks(Dekaf.Producer.Acks.None)
            .Build();

        await Assert.That(producer).IsNotNull();
    }

    [Test]
    public async Task Build_WithIdempotenceDisabled_Succeeds()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithIdempotence(false)
            .Build();

        await Assert.That(producer).IsNotNull();
    }

    [Test]
    public async Task Build_WithIdempotenceEnabled_Succeeds()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithIdempotence(true)
            .Build();

        await Assert.That(producer).IsNotNull();
    }

    [Test]
    public async Task Build_IdempotentAcksOverride_DoesNotChangeSubsequentBuilds()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithAcks(Acks.Leader);

        await using IKafkaProducer<string, string> first = builder.Build();
        await using IKafkaProducer<string, string> repeated = builder.Build();
        await using IKafkaProducer<string, string> nonIdempotent = builder.WithIdempotence(false).Build();
        await using IKafkaProducer<string, string> idempotentAgain = builder.WithIdempotence(true).Build();

        await Assert.That(GetOptions(first).Acks).IsEqualTo(Acks.All);
        await Assert.That(GetOptions(repeated).Acks).IsEqualTo(Acks.All);
        await Assert.That(GetOptions(nonIdempotent).Acks).IsEqualTo(Acks.Leader);
        await Assert.That(GetOptions(idempotentAgain).Acks).IsEqualTo(Acks.All);
        await Assert.That(GetOptions(nonIdempotent).EnableIdempotence).IsFalse();
    }

    [Test]
    public async Task Build_FailedAfterIdempotentAcksOverride_DoesNotChangeSubsequentBuild()
    {
        ProducerBuilder<DateTime, string> builder = Kafka.CreateProducer<DateTime, string>()
            .WithBootstrapServers("localhost:9092")
            .WithAcks(Acks.Leader);

        await Assert.That(() => builder.Build()).Throws<InvalidOperationException>();

        await using IKafkaProducer<DateTime, string> producer = builder
            .WithKeySerializer(NSubstitute.Substitute.For<Dekaf.Serialization.ISerializer<DateTime>>())
            .WithIdempotence(false)
            .Build();

        await Assert.That(GetOptions(producer).Acks).IsEqualTo(Acks.Leader);
    }

    [Test]
    public async Task ForReliability_WithIdempotenceDisabled_PreservesIdempotenceSetting()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithIdempotence(false)
            .WithAcks(Acks.Leader)
            .ForReliability()
            .Build();

        ProducerOptions options = GetOptions(producer);
        await Assert.That(options.Acks).IsEqualTo(Acks.All);
        await Assert.That(options.EnableIdempotence).IsFalse();
    }

    [Test]
    public async Task Build_WithDefaultIdempotence_DefaultsMaxInFlightTo5()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .Build();

        ProducerOptions options = GetOptions(producer);

        await Assert.That(options.MaxInFlightRequestsPerConnection).IsEqualTo(DefaultIdempotentMaxInFlight);
    }

    [Test]
    public async Task Build_WithIdempotenceDisabled_DefaultsMaxInFlightTo100()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithIdempotence(false)
            .Build();

        ProducerOptions options = GetOptions(producer);

        await Assert.That(options.MaxInFlightRequestsPerConnection).IsEqualTo(DefaultNonIdempotentMaxInFlight);
    }

    [Test]
    public async Task Build_WithIdempotenceDisabledAndExplicitMaxInFlight_PreservesValue()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithIdempotence(false)
            .WithMaxInFlightRequestsPerConnection(12)
            .Build();

        ProducerOptions options = GetOptions(producer);

        await Assert.That(options.MaxInFlightRequestsPerConnection).IsEqualTo(12);
    }

    [Test]
    public async Task Build_WithIdempotenceEnabledAndHighMaxInFlight_CapsAt5()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithMaxInFlightRequestsPerConnection(100)
            .Build();

        ProducerOptions options = GetOptions(producer);

        await Assert.That(options.MaxInFlightRequestsPerConnection).IsEqualTo(DefaultIdempotentMaxInFlight);
    }

    [Test]
    public async Task WithIdempotence_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.WithIdempotence(false);
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task WithDeliveryDiagnostics_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.WithDeliveryDiagnostics();
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task Build_WithDeliveryDiagnostics_EnablesDiagnosticsOption()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithDeliveryDiagnostics()
            .Build();

        ProducerOptions options = GetOptions(producer);

        await Assert.That(options.EnableDeliveryDiagnostics).IsTrue();
    }

    #endregion

    #region ConnectionsPerBroker Validation

    [Test]
    public async Task Build_WithIdempotenceAndConnectionsPerBrokerGreaterThan1_Succeeds()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithIdempotence(true)
            .WithConnectionsPerBroker(4)
            .Build();

        await Assert.That(producer).IsNotNull();
    }

    [Test]
    public async Task Build_WithDefaultIdempotenceAndConnectionsPerBrokerGreaterThan1_Succeeds()
    {
        // Default idempotence is true — partition affinity makes multi-connection safe
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithConnectionsPerBroker(2)
            .Build();

        await Assert.That(producer).IsNotNull();
    }

    [Test]
    public async Task Build_WithIdempotenceDisabledAndConnectionsPerBrokerGreaterThan1_Succeeds()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithIdempotence(false)
            .WithConnectionsPerBroker(4)
            .Build();

        await Assert.That(producer).IsNotNull();
    }

    [Test]
    public async Task Build_WithIdempotenceAndConnectionsPerBroker1_Succeeds()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithIdempotence(true)
            .WithConnectionsPerBroker(1)
            .Build();

        await Assert.That(producer).IsNotNull();
    }

    [Test]
    public async Task WithConnectionsPerBroker_Zero_ThrowsArgumentOutOfRangeException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        Func<ProducerBuilder<string, string>> act = () => builder.WithConnectionsPerBroker(0);

        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task WithConnectionsPerBroker_Negative_ThrowsArgumentOutOfRangeException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        Func<ProducerBuilder<string, string>> act = () => builder.WithConnectionsPerBroker(-1);

        await Assert.That(act).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task WithConnectionsPerBroker_ReturnsSameBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();
        ProducerBuilder<string, string> result = builder.WithConnectionsPerBroker(3);
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    #endregion

    #region Multi-Connection Validation

    [Test]
    public async Task Build_IdempotentWithMultipleConnectionsPerBroker_Succeeds()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithIdempotence(true)
            .WithConnectionsPerBroker(3)
            .Build();

        await Assert.That(producer).IsNotNull();
    }

    [Test]
    public async Task Build_TransactionalWithMultipleConnectionsPerBroker_ThrowsInvalidOperationException()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithTransactionalId("test-txn")
            .WithConnectionsPerBroker(3);

        Func<IKafkaProducer<string, string>> act = () => builder.Build();

        await Assert.That(act).Throws<InvalidOperationException>()
            .And.HasMessageContaining("ConnectionsPerBroker");
    }

    [Test]
    public async Task Build_NonIdempotentWithMultipleConnectionsPerBroker_Succeeds()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithIdempotence(false)
            .WithConnectionsPerBroker(3)
            .Build();

        await Assert.That(producer).IsNotNull();
    }

    #endregion

    private static object GetPrivateField(object instance, string name)
    {
        System.Reflection.FieldInfo field = instance.GetType().GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Could not find {name} field");
        return field.GetValue(instance)!;
    }

    private static Dekaf.Producer.ProducerOptions GetOptions<TKey, TValue>(
        Dekaf.Producer.IKafkaProducer<TKey, TValue> producer)
    {
        System.Reflection.FieldInfo field = producer.GetType().GetField("_options", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find _options field");
        return (Dekaf.Producer.ProducerOptions)field.GetValue(producer)!;
    }
}
