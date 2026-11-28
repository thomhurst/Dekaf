using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration.Security;

/// <summary>
/// Integration tests for SASL authentication over a TLS-encrypted transport (SASL_SSL) —
/// i.e. "not plaintext". Verifies that every SASL mechanism (PLAIN, SCRAM-SHA-256,
/// SCRAM-SHA-512, OAUTHBEARER) can authenticate and round-trip messages over SSL.
///
/// Uses a dedicated SASL_SSL Kafka container shared across the session. Tests use unique
/// topics and consumer groups, so they run in parallel.
/// </summary>
[Category("Authentication")]
[ClassDataSource<SaslSslKafkaContainer>(Shared = SharedType.PerTestSession)]
public class SaslSslAuthenticationTests(SaslSslKafkaContainer saslSsl)
{
    [Test]
    public async Task Producer_WithSaslPlainOverSsl_SuccessfullyProduces()
    {
        string topic = await saslSsl.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(saslSsl.BootstrapServers)
            .WithClientId("saslssl-plain-producer")
            .UseTls(saslSsl.DefaultTlsConfig)
            .WithSaslPlain(SaslSslKafkaContainer.SaslUsername, SaslSslKafkaContainer.SaslPassword)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "k",
            Value = "v"
        }, CancellationToken.None);

        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task Producer_WithSaslScramSha256OverSsl_SuccessfullyProduces()
    {
        string topic = await saslSsl.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(saslSsl.BootstrapServers)
            .WithClientId("saslssl-scram256-producer")
            .UseTls(saslSsl.DefaultTlsConfig)
            .WithSaslScramSha256(SaslSslKafkaContainer.SaslUsername, SaslSslKafkaContainer.SaslPassword)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "k",
            Value = "v"
        }, CancellationToken.None);

        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task Producer_WithSaslScramSha512OverSsl_SuccessfullyProduces()
    {
        string topic = await saslSsl.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(saslSsl.BootstrapServers)
            .WithClientId("saslssl-scram512-producer")
            .UseTls(saslSsl.DefaultTlsConfig)
            .WithSaslScramSha512(SaslSslKafkaContainer.SaslUsername, SaslSslKafkaContainer.SaslPassword)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "k",
            Value = "v"
        }, CancellationToken.None);

        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task Producer_WithOAuthBearerOverSsl_SuccessfullyProduces()
    {
        string topic = await saslSsl.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(saslSsl.BootstrapServers)
            .WithClientId("saslssl-oauth-producer")
            .UseTls(saslSsl.DefaultTlsConfig)
            .WithOAuthBearer(SaslSslKafkaContainer.GetTokenAsync)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "k",
            Value = "v"
        }, CancellationToken.None);

        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task ProduceAndConsume_WithSaslPlainOverSsl_RoundTrips()
    {
        string topic = await saslSsl.CreateTestTopicAsync();
        string groupId = $"saslssl-roundtrip-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(saslSsl.BootstrapServers)
            .WithClientId("saslssl-roundtrip-producer")
            .UseTls(saslSsl.DefaultTlsConfig)
            .WithSaslPlain(SaslSslKafkaContainer.SaslUsername, SaslSslKafkaContainer.SaslPassword)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "rt-key",
            Value = "rt-value"
        }, CancellationToken.None);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(saslSsl.BootstrapServers)
            .WithClientId("saslssl-roundtrip-consumer")
            .WithGroupId(groupId)
            .UseTls(saslSsl.DefaultTlsConfig)
            .WithSaslScramSha512(SaslSslKafkaContainer.SaslUsername, SaslSslKafkaContainer.SaslPassword)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        await Assert.That(result).IsNotNull();
        ConsumeResult<string, string> record = result!.Value;
        await Assert.That(record.Key).IsEqualTo("rt-key");
        await Assert.That(record.Value).IsEqualTo("rt-value");
    }

    [Test]
    public async Task AdminClient_WithSaslScramSha256OverSsl_ListsTopics()
    {
        string topic = await saslSsl.CreateTestTopicAsync();

        await using Admin.IAdminClient adminClient = Kafka.CreateAdminClient()
            .WithBootstrapServers(saslSsl.BootstrapServers)
            .WithClientId("saslssl-admin")
            .UseTls(saslSsl.DefaultTlsConfig)
            .WithSaslScramSha256(SaslSslKafkaContainer.SaslUsername, SaslSslKafkaContainer.SaslPassword)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();

        IReadOnlyList<Admin.TopicListing> topics = await adminClient.ListTopicsAsync();

        await Assert.That(topics.Select(t => t.Name)).Contains(topic);
    }
}
