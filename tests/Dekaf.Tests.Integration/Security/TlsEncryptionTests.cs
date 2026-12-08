using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Security;

namespace Dekaf.Tests.Integration.Security;

/// <summary>
/// Integration tests for SSL/TLS encrypted connections.
/// Verifies that the Dekaf client can produce, consume, and administer
/// topics over SSL/TLS connections with various certificate configurations.
///
/// These tests use a dedicated TLS-enabled Kafka container with
/// auto-generated test certificates (CA, server, client).
/// </summary>
[Category("Tls")]
[ClassDataSource<TlsKafkaContainer>(Shared = SharedType.PerTestSession)]
public class TlsEncryptionTests(TlsKafkaContainer tlsKafka)
{
    // ──────────────────────────────────────────────────────────────
    // Producer with SSL/TLS connection succeeds
    // ──────────────────────────────────────────────────────────────

    [Test]
    public async Task Producer_WithTlsConnection_SuccessfullyProducesMessage()
    {
        // Arrange
        string topic = await tlsKafka.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(tlsKafka.BootstrapServers)
            .WithClientId("test-tls-producer")
            .UseTls(tlsKafka.DefaultTlsConfig)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "tls-key",
            Value = "tls-value"
        }, CancellationToken.None);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Partition).IsGreaterThanOrEqualTo(0);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task Producer_WithTlsMultipleMessages_AllDelivered()
    {
        // Arrange
        string topic = await tlsKafka.CreateTestTopicAsync();
        const int MessageCount = 10;

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(tlsKafka.BootstrapServers)
            .WithClientId("test-tls-producer-multi")
            .UseTls(tlsKafka.DefaultTlsConfig)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act
        var tasks = new List<ValueTask<RecordMetadata>>();
        for (int i = 0; i < MessageCount; i++)
        {
            tasks.Add(producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None));
        }

        var results = new List<RecordMetadata>();
        foreach (ValueTask<RecordMetadata> task in tasks)
        {
            results.Add(await task);
        }

        // Assert
        await Assert.That(results).Count().IsEqualTo(MessageCount);
        await Assert.That(results.Select(r => r.Offset).Distinct().Count()).IsEqualTo(MessageCount);
        foreach (RecordMetadata result in results)
        {
            await Assert.That(result.Topic).IsEqualTo(topic);
            await Assert.That(result.Offset).IsGreaterThanOrEqualTo(0);
        }
    }

    // ──────────────────────────────────────────────────────────────
    // Consumer with SSL/TLS connection succeeds
    // ──────────────────────────────────────────────────────────────

    [Test]
    public async Task Consumer_WithTlsConnection_SuccessfullyConsumesMessages()
    {
        // Arrange
        string topic = await tlsKafka.CreateTestTopicAsync();
        string groupId = $"test-tls-group-{Guid.NewGuid():N}";

        // Produce a message first over TLS
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(tlsKafka.BootstrapServers)
            .WithClientId("test-tls-consumer-producer")
            .UseTls(tlsKafka.DefaultTlsConfig)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "consume-tls-key",
            Value = "consume-tls-value"
        }, CancellationToken.None);

        // Act - consume over TLS
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(tlsKafka.BootstrapServers)
            .WithClientId("test-tls-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .UseTls(tlsKafka.DefaultTlsConfig)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // Assert
        await Assert.That(result).IsNotNull();
        ConsumeResult<string, string> record = result!.Value;
        await Assert.That(record.Topic).IsEqualTo(topic);
        await Assert.That(record.Key).IsEqualTo("consume-tls-key");
        await Assert.That(record.Value).IsEqualTo("consume-tls-value");
    }

    // ──────────────────────────────────────────────────────────────
    // Admin client with SSL/TLS connection succeeds
    // ──────────────────────────────────────────────────────────────

    [Test]
    public async Task AdminClient_WithTlsConnection_CanCreateAndListTopics()
    {
        // Arrange
        string topicName = $"test-tls-admin-{Guid.NewGuid():N}";

        await using Admin.IAdminClient adminClient = Kafka.CreateAdminClient()
            .WithBootstrapServers(tlsKafka.BootstrapServers)
            .WithClientId("test-tls-admin")
            .UseTls(tlsKafka.DefaultTlsConfig)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();

        // Act - create topic
        await adminClient.CreateTopicsAsync([
            new Dekaf.Admin.NewTopic
            {
                Name = topicName,
                NumPartitions = 1,
                ReplicationFactor = 1
            }
        ]);

        // Wait for topic metadata propagation
        await TlsKafkaContainer.WaitForTopicAsync(adminClient, topicName);

        // Act - describe cluster
        Admin.ClusterDescription cluster = await adminClient.DescribeClusterAsync();

        // Assert
        await Assert.That(cluster.Nodes).Count().IsGreaterThan(0);
        await Assert.That(cluster.ClusterId).IsNotNull();
    }

    // ──────────────────────────────────────────────────────────────
    // Connection with invalid/expired certificate fails gracefully
    // ──────────────────────────────────────────────────────────────

    [Test]
    public async Task Producer_WithUntrustedCaCertificate_ThrowsOnConnection()
    {
        // Arrange - use an untrusted CA certificate that did NOT sign the server cert
        using X509Certificate2 untrustedCert = TestCertificateGenerator.GenerateUntrustedCertificate();

        var tlsConfig = new TlsConfig
        {
            CaCertificateObject = untrustedCert,
            ValidateServerCertificate = true,
            TargetHost = "localhost"
        };

        // Act & Assert - certificate validation fails during TLS handshake, which happens when
        // the connection is first established (build or first produce), so both are inside the act.
        Func<Task> act = async () =>
        {
            await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(tlsKafka.BootstrapServers)
                .WithClientId("test-tls-untrusted")
                .UseTls(tlsConfig)
                // The handshake can never succeed; tight budgets stop the client from
                // burning the full default retry/delivery window before failing.
                .WithConnectionTimeout(TimeSpan.FromSeconds(5))
                .WithRequestTimeout(TimeSpan.FromSeconds(5))
                .WithDeliveryTimeout(TimeSpan.FromSeconds(10))
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();

            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = "does-not-matter",
                Key = "key",
                Value = "value"
            }, CancellationToken.None);
        };

        await Assert.That(act).Throws<KafkaException>();
    }

    [Test]
    public async Task Producer_WithServerValidationEnabled_AndNoCaCert_FailsValidation()
    {
        // Arrange - enable validation but do not provide the CA cert
        // The server's self-signed test cert will fail standard validation
        var tlsConfig = new TlsConfig
        {
            ValidateServerCertificate = true,
            TargetHost = "localhost"
        };

        // Act & Assert - should fail because the server cert is signed by our test CA, not a
        // system-trusted CA. The handshake fails when the connection is established (build or
        // first produce), so both are inside the act.
        Func<Task> act = async () =>
        {
            await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(tlsKafka.BootstrapServers)
                .WithClientId("test-tls-no-ca")
                .UseTls(tlsConfig)
                // The handshake can never succeed; tight budgets stop the client from
                // burning the full default retry/delivery window before failing.
                .WithConnectionTimeout(TimeSpan.FromSeconds(5))
                .WithRequestTimeout(TimeSpan.FromSeconds(5))
                .WithDeliveryTimeout(TimeSpan.FromSeconds(10))
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();

            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = "does-not-matter",
                Key = "key",
                Value = "value"
            }, CancellationToken.None);
        };

        await Assert.That(act).Throws<KafkaException>();
    }

    // ──────────────────────────────────────────────────────────────
    // Connection with self-signed certificate (with trust store) succeeds
    // ──────────────────────────────────────────────────────────────

    [Test]
    public async Task Producer_WithSelfSignedCertAndCustomTrustStore_Succeeds()
    {
        // Arrange - our test CA is self-signed, providing it as the trust anchor should work
        string topic = await tlsKafka.CreateTestTopicAsync();

        // Use CA certificate collection as trust store
        var caCertCollection = new X509Certificate2Collection
        {
            tlsKafka.CaCertificate
        };

        var tlsConfig = new TlsConfig
        {
            CaCertificateCollection = caCertCollection,
            ValidateServerCertificate = true,
            TargetHost = "localhost"
        };

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(tlsKafka.BootstrapServers)
            .WithClientId("test-tls-self-signed-trust")
            .UseTls(tlsConfig)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "trust-key",
            Value = "trust-value"
        }, CancellationToken.None);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task Producer_WithSelfSignedCertViaCaCertPath_Succeeds()
    {
        // Arrange - use CA certificate PEM file path as trust store
        string topic = await tlsKafka.CreateTestTopicAsync();

        var tlsConfig = new TlsConfig
        {
            CaCertificatePath = tlsKafka.CaCertPemPath,
            ValidateServerCertificate = true,
            TargetHost = "localhost"
        };

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(tlsKafka.BootstrapServers)
            .WithClientId("test-tls-ca-path")
            .UseTls(tlsConfig)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "ca-path-key",
            Value = "ca-path-value"
        }, CancellationToken.None);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task Producer_WithValidationDisabled_SucceedsWithoutCaCert()
    {
        // Arrange - disable certificate validation entirely
        string topic = await tlsKafka.CreateTestTopicAsync();

        var tlsConfig = new TlsConfig
        {
            ValidateServerCertificate = false
        };

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(tlsKafka.BootstrapServers)
            .WithClientId("test-tls-no-validation")
            .UseTls(tlsConfig)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "no-val-key",
            Value = "no-val-value"
        }, CancellationToken.None);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    // ──────────────────────────────────────────────────────────────
    // Mutual TLS (mTLS) authentication succeeds
    // ──────────────────────────────────────────────────────────────

    [Test]
    public async Task Producer_WithMutualTlsInMemoryCerts_SuccessfullyProduces()
    {
        // Arrange - use mTLS with in-memory certificates
        string topic = await tlsKafka.CreateTestTopicAsync();

        var tlsConfig = new TlsConfig
        {
            ClientCertificate = tlsKafka.ClientCertificate,
            CaCertificateObject = tlsKafka.CaCertificate,
            ValidateServerCertificate = true,
            TargetHost = "localhost"
        };

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(tlsKafka.BootstrapServers)
            .WithClientId("test-mtls-producer-inmemory")
            .UseTls(tlsConfig)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "mtls-key",
            Value = "mtls-value"
        }, CancellationToken.None);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task Producer_WithMutualTlsFilePaths_SuccessfullyProduces()
    {
        // Arrange - use mTLS with PEM file paths
        string topic = await tlsKafka.CreateTestTopicAsync();

        var tlsConfig = new TlsConfig
        {
            CaCertificatePath = tlsKafka.CaCertPemPath,
            ClientCertificatePath = tlsKafka.ClientCertPemPath,
            ClientKeyPath = tlsKafka.ClientKeyPemPath,
            ValidateServerCertificate = true,
            TargetHost = "localhost"
        };

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(tlsKafka.BootstrapServers)
            .WithClientId("test-mtls-producer-files")
            .UseTls(tlsConfig)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "mtls-file-key",
            Value = "mtls-file-value"
        }, CancellationToken.None);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    [Arguments("client.pem")]
    [Arguments("client.pfx")]
    public async Task Producer_WithIntermediateInClientCertificateFile_SuccessfullyProduces(string fileName)
    {
        // Arrange - the broker trusts only the root, so it needs the intermediate from the client
        string topic = await tlsKafka.CreateTestTopicAsync();
        using X509Certificate2 intermediate = tlsKafka.CertificateGenerator.GenerateIntermediateCaCertificate();
        using X509Certificate2 publicIntermediate = TestCertificateGenerator.LoadCertificate(intermediate.RawData);
        using X509Certificate2 client = TestCertificateGenerator.GenerateClientCertificate(intermediate, out string keyPem);

        string directory = Directory.CreateTempSubdirectory("dekaf-mtls-chain-").FullName;
        try
        {
            string certificatePath = Path.Combine(directory, fileName);
            string keyPath = Path.Combine(directory, "client.key");
            bool isPfx = fileName.EndsWith(".pfx", StringComparison.Ordinal);
            if (isPfx)
            {
                X509Certificate2Collection certificates = [client, publicIntermediate];
                await File.WriteAllBytesAsync(
                    certificatePath,
                    certificates.Export(X509ContentType.Pfx, TestCertificateGenerator.StorePassword)!);
            }
            else
            {
                await File.WriteAllTextAsync(
                    certificatePath,
                    client.ExportCertificatePem() + "\n" + publicIntermediate.ExportCertificatePem());
                await File.WriteAllTextAsync(keyPath, keyPem);
            }

            await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(tlsKafka.BootstrapServers)
                .WithClientId("test-mtls-producer-intermediate")
                .UseTls(new TlsConfig
                {
                    CaCertificatePath = tlsKafka.CaCertPemPath,
                    ClientCertificatePath = certificatePath,
                    ClientKeyPath = isPfx ? null : keyPath,
                    ClientKeyPassword = isPfx ? TestCertificateGenerator.StorePassword : null,
                    TargetHost = "localhost"
                })
                .WithAcks(Acks.All)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();

            // Act
            RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "mtls-intermediate-key",
                Value = "mtls-intermediate-value"
            }, CancellationToken.None);

            // Assert
            await Assert.That(metadata.Topic).IsEqualTo(topic);
            await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task Producer_WithMutualTlsFactoryMethod_SuccessfullyProduces()
    {
        // Arrange - use the builder's UseMutualTls convenience method
        string topic = await tlsKafka.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(tlsKafka.BootstrapServers)
            .WithClientId("test-mtls-producer-factory")
            .UseMutualTls(
                tlsKafka.CaCertPemPath,
                tlsKafka.ClientCertPemPath,
                tlsKafka.ClientKeyPemPath)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "mtls-factory-key",
            Value = "mtls-factory-value"
        }, CancellationToken.None);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task Consumer_WithMutualTls_SuccessfullyConsumes()
    {
        // Arrange - produce and consume with mTLS
        string topic = await tlsKafka.CreateTestTopicAsync();
        string groupId = $"test-mtls-group-{Guid.NewGuid():N}";

        var tlsConfig = new TlsConfig
        {
            CaCertificateObject = tlsKafka.CaCertificate,
            ClientCertificate = tlsKafka.ClientCertificate,
            ValidateServerCertificate = true,
            TargetHost = "localhost"
        };

        // Produce a message with mTLS
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(tlsKafka.BootstrapServers)
            .WithClientId("test-mtls-consumer-producer")
            .UseTls(tlsConfig)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "mtls-consume-key",
            Value = "mtls-consume-value"
        }, CancellationToken.None);

        // Act - consume with mTLS
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(tlsKafka.BootstrapServers)
            .WithClientId("test-mtls-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .UseTls(tlsConfig)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // Assert
        await Assert.That(result).IsNotNull();
        ConsumeResult<string, string> record = result!.Value;
        await Assert.That(record.Key).IsEqualTo("mtls-consume-key");
        await Assert.That(record.Value).IsEqualTo("mtls-consume-value");
    }

    // ──────────────────────────────────────────────────────────────
    // TLS protocol version and configuration tests
    // ──────────────────────────────────────────────────────────────

    [Test]
    public async Task Producer_WithExplicitTls12Protocol_SuccessfullyProduces()
    {
        // Arrange - explicitly request TLS 1.2
        string topic = await tlsKafka.CreateTestTopicAsync();

        var tlsConfig = new TlsConfig
        {
            CaCertificateObject = tlsKafka.CaCertificate,
            ValidateServerCertificate = true,
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls12
        };

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(tlsKafka.BootstrapServers)
            .WithClientId("test-tls12-producer")
            .UseTls(tlsConfig)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "tls12-key",
            Value = "tls12-value"
        }, CancellationToken.None);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    [SkipOnMacOS("SslStream on macOS uses SecureTransport, which has no TLS 1.3: a TLS 1.3-only client "
        + "fails the handshake with PlatformNotSupportedException before contacting the broker.")]
    public async Task Producer_WithExplicitTls13Protocol_SuccessfullyProduces()
    {
        // Arrange - explicitly request TLS 1.3
        string topic = await tlsKafka.CreateTestTopicAsync();

        var tlsConfig = new TlsConfig
        {
            CaCertificateObject = tlsKafka.CaCertificate,
            ValidateServerCertificate = true,
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls13
        };

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(tlsKafka.BootstrapServers)
            .WithClientId("test-tls13-producer")
            .UseTls(tlsConfig)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "tls13-key",
            Value = "tls13-value"
        }, CancellationToken.None);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    // ──────────────────────────────────────────────────────────────
    // End-to-end produce and consume over TLS
    // ──────────────────────────────────────────────────────────────

    [Test]
    public async Task ProduceAndConsume_OverTls_MessageRoundTripsSuccessfully()
    {
        // Arrange
        string topic = await tlsKafka.CreateTestTopicAsync();
        string groupId = $"test-tls-roundtrip-{Guid.NewGuid():N}";
        const string ExpectedKey = "roundtrip-key";
        const string ExpectedValue = "roundtrip-value-over-tls";

        // Act - produce
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(tlsKafka.BootstrapServers)
            .WithClientId("test-tls-roundtrip-producer")
            .UseTls(tlsKafka.DefaultTlsConfig)
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        RecordMetadata produceResult = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = ExpectedKey,
            Value = ExpectedValue
        }, CancellationToken.None);

        // Act - consume
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(tlsKafka.BootstrapServers)
            .WithClientId("test-tls-roundtrip-consumer")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .UseTls(tlsKafka.DefaultTlsConfig)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? consumeResult = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // Assert
        await Assert.That(produceResult.Topic).IsEqualTo(topic);
        await Assert.That(produceResult.Offset).IsGreaterThanOrEqualTo(0);

        await Assert.That(consumeResult).IsNotNull();
        ConsumeResult<string, string> record = consumeResult!.Value;
        await Assert.That(record.Key).IsEqualTo(ExpectedKey);
        await Assert.That(record.Value).IsEqualTo(ExpectedValue);
    }
}
