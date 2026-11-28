using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;

namespace Dekaf.Tests.Integration.Security;

/// <summary>
/// Integration tests for SASL authentication mechanisms (PLAIN, SCRAM-SHA-256, SCRAM-SHA-512).
/// Verifies that producers, consumers, and admin clients can authenticate using each mechanism,
/// and that invalid credentials are properly rejected with AuthenticationException.
///
/// Uses a dedicated SASL-enabled Kafka container shared across all tests in the session.
/// Tests use unique topics and consumer groups, so they run in parallel.
/// </summary>
[Category("Authentication")]
[ClassDataSource<SaslKafkaContainer>(Shared = SharedType.PerTestSession)]
public class SaslAuthenticationTests(SaslKafkaContainer saslKafka)
{
    [Test]
    [Arguments(false, 4096)]
    [Arguments(true, 4096)]
    [Arguments(false, 4095)]
    [Arguments(true, 4095)]
    public async Task ScramIterationLimit_AcceptsBrokerAtLimitAndRejectsAbove(bool sha512, int limit)
    {
        Admin.AdminClientBuilder builder = Kafka.CreateAdminClient()
            .WithBootstrapServers(saslKafka.BootstrapServers)
            .WithSaslScramMaxIterations(limit);
        if (sha512)
        {
            builder.WithSaslScramSha512(SaslKafkaContainer.SaslUsername, SaslKafkaContainer.SaslPassword);
        }
        else
        {
            builder.WithSaslScramSha256(SaslKafkaContainer.SaslUsername, SaslKafkaContainer.SaslPassword);
        }

        await using Admin.IAdminClient admin = builder.Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        if (limit == 4096)
        {
            IReadOnlyList<Admin.TopicListing> topics = await admin.ListTopicsAsync(cancellationToken: timeout.Token);
            await Assert.That(topics).IsNotNull();
        }
        else
        {
            await Assert.That(async () => await admin.ListTopicsAsync(cancellationToken: timeout.Token))
                .Throws<AuthenticationException>().WithMessageContaining("SaslScramMaxIterations");
        }
    }

    // ==========================================
    // SASL/PLAIN Tests
    // ==========================================

    [Test]
    public async Task Producer_WithSaslPlain_SuccessfullyProduces()
    {
        // Arrange
        string topic = await saslKafka.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(saslKafka.BootstrapServers)
            .WithClientId("sasl-plain-producer")
            .WithSaslPlain(SaslKafkaContainer.SaslUsername, SaslKafkaContainer.SaslPassword)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "plain-key",
            Value = "plain-value"
        }, CancellationToken.None);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Partition).IsGreaterThanOrEqualTo(0);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task Consumer_WithSaslPlain_SuccessfullyConsumes()
    {
        // Arrange
        string topic = await saslKafka.CreateTestTopicAsync();
        string groupId = $"sasl-plain-consumer-group-{Guid.NewGuid():N}";

        // Produce a message first
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(saslKafka.BootstrapServers)
            .WithClientId("sasl-plain-producer-for-consumer")
            .WithSaslPlain(SaslKafkaContainer.SaslUsername, SaslKafkaContainer.SaslPassword)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "plain-consumer-key",
            Value = "plain-consumer-value"
        }, CancellationToken.None);

        // Act - consume with SASL/PLAIN
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(saslKafka.BootstrapServers)
            .WithClientId("sasl-plain-consumer")
            .WithGroupId(groupId)
            .WithSaslPlain(SaslKafkaContainer.SaslUsername, SaslKafkaContainer.SaslPassword)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // Assert
        await Assert.That(result).IsNotNull();
        ConsumeResult<string, string> r = result!.Value;
        await Assert.That(r.Topic).IsEqualTo(topic);
        await Assert.That(r.Key).IsEqualTo("plain-consumer-key");
        await Assert.That(r.Value).IsEqualTo("plain-consumer-value");
    }

    // ==========================================
    // SASL/SCRAM-SHA-256 Tests
    // ==========================================

    [Test]
    public async Task Producer_WithSaslScramSha256_SuccessfullyProduces()
    {
        // Arrange
        string topic = await saslKafka.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(saslKafka.BootstrapServers)
            .WithClientId("sasl-scram256-producer")
            .WithSaslScramSha256(SaslKafkaContainer.SaslUsername, SaslKafkaContainer.SaslPassword)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "scram256-key",
            Value = "scram256-value"
        }, CancellationToken.None);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Partition).IsGreaterThanOrEqualTo(0);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task Consumer_WithSaslScramSha256_SuccessfullyConsumes()
    {
        // Arrange
        string topic = await saslKafka.CreateTestTopicAsync();
        string groupId = $"sasl-scram256-consumer-group-{Guid.NewGuid():N}";

        // Produce a message first
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(saslKafka.BootstrapServers)
            .WithClientId("sasl-scram256-producer-for-consumer")
            .WithSaslScramSha256(SaslKafkaContainer.SaslUsername, SaslKafkaContainer.SaslPassword)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "scram256-consumer-key",
            Value = "scram256-consumer-value"
        }, CancellationToken.None);

        // Act - consume with SCRAM-SHA-256
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(saslKafka.BootstrapServers)
            .WithClientId("sasl-scram256-consumer")
            .WithGroupId(groupId)
            .WithSaslScramSha256(SaslKafkaContainer.SaslUsername, SaslKafkaContainer.SaslPassword)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // Assert
        await Assert.That(result).IsNotNull();
        ConsumeResult<string, string> r = result!.Value;
        await Assert.That(r.Topic).IsEqualTo(topic);
        await Assert.That(r.Key).IsEqualTo("scram256-consumer-key");
        await Assert.That(r.Value).IsEqualTo("scram256-consumer-value");
    }

    // ==========================================
    // SASL/SCRAM-SHA-512 Tests
    // ==========================================

    [Test]
    public async Task Producer_WithSaslScramSha512_SuccessfullyProduces()
    {
        // Arrange
        string topic = await saslKafka.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(saslKafka.BootstrapServers)
            .WithClientId("sasl-scram512-producer")
            .WithSaslScramSha512(SaslKafkaContainer.SaslUsername, SaslKafkaContainer.SaslPassword)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "scram512-key",
            Value = "scram512-value"
        }, CancellationToken.None);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Partition).IsGreaterThanOrEqualTo(0);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task Consumer_WithSaslScramSha512_SuccessfullyConsumes()
    {
        // Arrange
        string topic = await saslKafka.CreateTestTopicAsync();
        string groupId = $"sasl-scram512-consumer-group-{Guid.NewGuid():N}";

        // Produce a message first
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(saslKafka.BootstrapServers)
            .WithClientId("sasl-scram512-producer-for-consumer")
            .WithSaslScramSha512(SaslKafkaContainer.SaslUsername, SaslKafkaContainer.SaslPassword)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "scram512-consumer-key",
            Value = "scram512-consumer-value"
        }, CancellationToken.None);

        // Act - consume with SCRAM-SHA-512
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(saslKafka.BootstrapServers)
            .WithClientId("sasl-scram512-consumer")
            .WithGroupId(groupId)
            .WithSaslScramSha512(SaslKafkaContainer.SaslUsername, SaslKafkaContainer.SaslPassword)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // Assert
        await Assert.That(result).IsNotNull();
        ConsumeResult<string, string> r = result!.Value;
        await Assert.That(r.Topic).IsEqualTo(topic);
        await Assert.That(r.Key).IsEqualTo("scram512-consumer-key");
        await Assert.That(r.Value).IsEqualTo("scram512-consumer-value");
    }

    // ==========================================
    // Invalid Credentials Tests
    // ==========================================

    [Test]
    public async Task Producer_WithInvalidSaslCredentials_ThrowsAuthenticationException()
    {
        // Arrange & Act & Assert
        // The authentication failure should happen during BuildAsync (connection establishment)
        // or during the first ProduceAsync call when the connection is established lazily.
        await Assert.ThrowsAsync<AuthenticationException>(async () =>
        {
            await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(saslKafka.BootstrapServers)
                .WithClientId("sasl-invalid-producer")
                .WithSaslPlain("wronguser", "wrongpassword")
                .WithAcks(Acks.All)
                // Authentication can never succeed; tight budgets stop the client from
                // burning the full default retry/delivery window before failing.
                .WithConnectionTimeout(TimeSpan.FromSeconds(5))
                .WithRequestTimeout(TimeSpan.FromSeconds(5))
                .WithDeliveryTimeout(TimeSpan.FromSeconds(10))
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();

            // If BuildAsync doesn't fail (lazy connection), the produce call should fail
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = "any-topic",
                Key = "key",
                Value = "value"
            }, CancellationToken.None);
        });
    }

    [Test]
    public async Task Consumer_WithInvalidSaslCredentials_ThrowsAuthenticationException()
    {
        // Arrange & Act & Assert
        // The authentication failure should happen during BuildAsync (connection establishment)
        // or when the consumer tries to join the group / fetch metadata.
        await Assert.ThrowsAsync<AuthenticationException>(async () =>
        {
            await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
                .WithBootstrapServers(saslKafka.BootstrapServers)
                .WithClientId("sasl-invalid-consumer")
                .WithGroupId($"sasl-invalid-group-{Guid.NewGuid():N}")
                .WithSaslPlain("wronguser", "wrongpassword")
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                // Authentication can never succeed; fail fast instead of retrying
                // connections for the full 15s consume window.
                .WithConnectionTimeout(TimeSpan.FromSeconds(5))
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

            consumer.Subscribe("any-topic");

            // If BuildAsync doesn't fail (lazy connection), consuming should fail
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync(cts.Token))
            {
                break; // Should not reach here
            }
        });
    }

    // ==========================================
    // Admin Client Tests
    // ==========================================

    [Test]
    public async Task AdminClient_WithSaslPlain_SuccessfullyListsTopics()
    {
        // Arrange - create a topic first so we have something to list
        string topic = await saslKafka.CreateTestTopicAsync();

        await using Admin.IAdminClient adminClient = Kafka.CreateAdminClient()
            .WithBootstrapServers(saslKafka.BootstrapServers)
            .WithClientId("sasl-admin-client")
            .WithSaslPlain(SaslKafkaContainer.SaslUsername, SaslKafkaContainer.SaslPassword)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();

        // Act
        IReadOnlyList<Admin.TopicListing> topics = await adminClient.ListTopicsAsync();

        // Assert
        await Assert.That(topics.Count).IsGreaterThan(0);
        await Assert.That(topics.Select(t => t.Name)).Contains(topic);
    }

    [Test]
    public async Task AdminClient_WithSaslScramSha256_SuccessfullyCreatesTopic()
    {
        // Arrange
        string topicName = $"sasl-admin-scram256-{Guid.NewGuid():N}";

        await using Admin.IAdminClient adminClient = Kafka.CreateAdminClient()
            .WithBootstrapServers(saslKafka.BootstrapServers)
            .WithClientId("sasl-admin-scram256")
            .WithSaslScramSha256(SaslKafkaContainer.SaslUsername, SaslKafkaContainer.SaslPassword)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();

        // Act
        await adminClient.CreateTopicsAsync([
            new Admin.NewTopic
            {
                Name = topicName,
                NumPartitions = 1,
                ReplicationFactor = 1
            }
        ]);

        // Assert - poll until topic appears in metadata
        await saslKafka.WaitForTopicReadyAsync(topicName);
    }

    [Test]
    public async Task AdminClient_WithSaslScramSha512_SuccessfullyCreatesTopic()
    {
        // Arrange
        string topicName = $"sasl-admin-scram512-{Guid.NewGuid():N}";

        await using Admin.IAdminClient adminClient = Kafka.CreateAdminClient()
            .WithBootstrapServers(saslKafka.BootstrapServers)
            .WithClientId("sasl-admin-scram512")
            .WithSaslScramSha512(SaslKafkaContainer.SaslUsername, SaslKafkaContainer.SaslPassword)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();

        // Act
        await adminClient.CreateTopicsAsync([
            new Admin.NewTopic
            {
                Name = topicName,
                NumPartitions = 1,
                ReplicationFactor = 1
            }
        ]);

        // Assert - poll until topic appears in metadata
        await saslKafka.WaitForTopicReadyAsync(topicName);
    }

    [Test]
    public async Task AdminClient_WithSaslPlain_ManagesDelegationTokens()
    {
        var renewer = new Admin.DelegationTokenPrincipal("User", SaslKafkaContainer.SaslUsername);

        await using Admin.IAdminClient adminClient = Kafka.CreateAdminClient()
            .WithBootstrapServers(saslKafka.BootstrapServers)
            .WithClientId("sasl-admin-delegation-token")
            .WithSaslPlain(SaslKafkaContainer.SaslUsername, SaslKafkaContainer.SaslPassword)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();

        Admin.DelegationToken token = await adminClient.CreateDelegationTokenAsync(
            renewers: [renewer],
            maxLifetime: TimeSpan.FromMinutes(30));

        try
        {
            await Assert.That(token.TokenId).IsNotEmpty();
            await Assert.That(token.Hmac).IsNotEmpty();
            await Assert.That(token.Renewers.Single()).IsEqualTo(renewer);

            Admin.DelegationToken describedToken = await WaitForDescribedDelegationTokenAsync(adminClient, token.TokenId);
            await Assert.That(describedToken.Renewers.Select(r => r.PrincipalName))
                .Contains(SaslKafkaContainer.SaslUsername);

            DateTimeOffset expiry = await adminClient.RenewDelegationTokenAsync(token.Hmac, TimeSpan.FromMinutes(10));
            await Assert.That(expiry).IsGreaterThan(DateTimeOffset.UtcNow);
        }
        finally
        {
            await ExpireTokenIgnoringNotFoundAsync(adminClient, token.Hmac);
        }
    }

    [Test]
    public async Task Producer_WithSaslScramSha256DelegationToken_SuccessfullyProduces()
    {
        await ProduceWithDelegationTokenAsync(useSha512: false);
    }

    [Test]
    public async Task Producer_WithSaslScramSha512DelegationToken_SuccessfullyProduces()
    {
        await ProduceWithDelegationTokenAsync(useSha512: true);
    }

    // ==========================================
    // Cross-Mechanism Round-Trip Tests
    // ==========================================

    [Test]
    public async Task ProduceWithPlain_ConsumeWithScramSha256_RoundTripSucceeds()
    {
        // Verifies that messages produced with one SASL mechanism can be consumed with another.
        // Authentication is per-connection, not per-message, so this should work.
        string topic = await saslKafka.CreateTestTopicAsync();
        string groupId = $"sasl-cross-mech-group-{Guid.NewGuid():N}";

        // Produce with PLAIN
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(saslKafka.BootstrapServers)
            .WithClientId("sasl-cross-producer")
            .WithSaslPlain(SaslKafkaContainer.SaslUsername, SaslKafkaContainer.SaslPassword)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "cross-key",
            Value = "cross-value"
        }, CancellationToken.None);

        // Consume with SCRAM-SHA-256
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(saslKafka.BootstrapServers)
            .WithClientId("sasl-cross-consumer")
            .WithGroupId(groupId)
            .WithSaslScramSha256(SaslKafkaContainer.SaslUsername, SaslKafkaContainer.SaslPassword)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // Assert
        await Assert.That(result).IsNotNull();
        ConsumeResult<string, string> r = result!.Value;
        await Assert.That(r.Key).IsEqualTo("cross-key");
        await Assert.That(r.Value).IsEqualTo("cross-value");
    }

    private async Task ProduceWithDelegationTokenAsync(bool useSha512)
    {
        string topic = await saslKafka.CreateTestTopicAsync();
        string mechanismName = useSha512 ? "sha512" : "sha256";

        await using Admin.IAdminClient adminClient = Kafka.CreateAdminClient()
            .WithBootstrapServers(saslKafka.BootstrapServers)
            .WithClientId($"sasl-token-admin-{mechanismName}")
            .WithSaslPlain(SaslKafkaContainer.SaslUsername, SaslKafkaContainer.SaslPassword)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();

        Admin.DelegationToken token = await adminClient.CreateDelegationTokenAsync(maxLifetime: TimeSpan.FromMinutes(30));

        try
        {
            await using IKafkaProducer<string, string> producer = await BuildDelegationTokenProducerAsync(useSha512, mechanismName, token);

            RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"token-{mechanismName}-key",
                Value = $"token-{mechanismName}-value"
            }, CancellationToken.None);

            await Assert.That(metadata.Topic).IsEqualTo(topic);
            await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
        }
        finally
        {
            await ExpireTokenIgnoringNotFoundAsync(adminClient, token.Hmac);
        }
    }

    private async Task<IKafkaProducer<string, string>> BuildDelegationTokenProducerAsync(
        bool useSha512,
        string mechanismName,
        Admin.DelegationToken token)
    {
        string tokenHmac = Convert.ToBase64String(token.Hmac);
        AuthenticationException? lastError = null;

        for (int attempt = 0; attempt < 30; attempt++)
        {
            ProducerBuilder<string, string> producerBuilder = Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(saslKafka.BootstrapServers)
                .WithClientId($"sasl-token-producer-{mechanismName}-{attempt}")
                .WithAcks(Acks.All)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory());

            producerBuilder = useSha512
                ? producerBuilder.WithSaslScramSha512DelegationToken(token.TokenId, tokenHmac)
                : producerBuilder.WithSaslScramSha256DelegationToken(token.TokenId, tokenHmac);

            try
            {
                return await producerBuilder.BuildAsync();
            }
            catch (AuthenticationException ex)
            {
                lastError = ex;
                await Task.Delay(TimeSpan.FromSeconds(1));
            }
        }

        throw new InvalidOperationException("Delegation token authentication did not become ready.", lastError);
    }

    private static async Task<Admin.DelegationToken> WaitForDescribedDelegationTokenAsync(
        Admin.IAdminClient adminClient,
        string tokenId)
    {
        for (int attempt = 0; attempt < 30; attempt++)
        {
            IReadOnlyList<Admin.DelegationToken> described = await adminClient.DescribeDelegationTokensAsync();
            Admin.DelegationToken? token = described.SingleOrDefault(t => t.TokenId == tokenId);
            if (token is not null)
            {
                return token;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500));
        }

        throw new InvalidOperationException($"Delegation token '{tokenId}' did not appear in describe results.");
    }

    private static async Task ExpireTokenIgnoringNotFoundAsync(Admin.IAdminClient adminClient, byte[] hmac)
    {
        try
        {
            await adminClient.ExpireDelegationTokenAsync(hmac, TimeSpan.Zero);
        }
        catch (KafkaException ex) when (ex.ErrorCode == ErrorCode.DelegationTokenNotFound)
        {
        }
    }
}
