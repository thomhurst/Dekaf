using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for protocol version negotiation and compatibility.
/// </summary>
[Category("Admin")]
public class ProtocolVersionTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    private static (string Host, int Port) ParseBootstrapEndpoint(string bootstrapServers)
    {
        BootstrapServerList.Endpoint endpoint = BootstrapServerList.Parse(bootstrapServers);
        return (endpoint.Host, endpoint.Port);
    }

    private static async Task<ApiVersionsResponse> SendApiVersionsAsync(IKafkaConnection connection)
    {
        var request = new ApiVersionsRequest
        {
            ClientSoftwareName = "dekaf-test",
            ClientSoftwareVersion = "1.0.0"
        };
        short version = ((IKafkaCapabilityProvider)connection).Capabilities.NegotiateVersion(
            ApiKey.ApiVersions,
            ApiVersionsRequest.LowestSupportedVersion,
            ApiVersionsRequest.HighestSupportedVersion);
        return await connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
            request,
            version,
            CancellationToken.None);
    }

    [Test]
    public async Task ApiVersions_ExposesZeroMinimumSupportedFeature()
    {
        await using var pool = new ConnectionPool(
            "api-versions-test",
            new ConnectionOptions { RequestTimeout = TimeSpan.FromSeconds(30) },
            loggerFactory: null);
        (string host, int port) = ParseBootstrapEndpoint(KafkaContainer.BootstrapServers);
        IKafkaConnection connection = await pool.GetConnectionAsync(
            host,
            port,
            CancellationToken.None);

        ApiVersionsResponse response = await SendApiVersionsAsync(connection);
        ApiVersion apiVersionsRange = response.ApiKeys.Single(version => version.ApiKey == ApiKey.ApiVersions);

        await Assert.That(response.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(apiVersionsRange.MaxVersion).IsGreaterThanOrEqualTo((short)4);
        await Assert.That(response.SupportedFeatures).IsNotNull();
        await Assert.That(response.SupportedFeatures!.Any(feature => feature.MinVersion == 0)).IsTrue();
    }

    [Test]
    public async Task Connection_NegotiatesCapabilitySnapshotBeforeUse()
    {
        // This test verifies that ApiVersions request works and returns supported API versions
        var connectionOptions = new ConnectionOptions
        {
            RequestTimeout = TimeSpan.FromSeconds(30)
        };

        var pool = new ConnectionPool("test-client", connectionOptions, null);
        (string host, int port) = ParseBootstrapEndpoint(KafkaContainer.BootstrapServers);

        try
        {
            IKafkaConnection connection = await pool.GetConnectionAsync(host, port, CancellationToken.None);
            KafkaConnectionCapabilities capabilities = ((IKafkaCapabilityProvider)connection).Capabilities;

            ApiVersionsResponse response = await SendApiVersionsAsync(connection);

            // Assert
            await Assert.That(response.ErrorCode).IsEqualTo(ErrorCode.None);
            await Assert.That(response.ApiKeys.Count).IsGreaterThan(0);

            // Verify key APIs are present
            var apiKeyIds = response.ApiKeys.Select(k => k.ApiKey).ToHashSet();
            await Assert.That(apiKeyIds.Contains(ApiKey.Produce)).IsTrue();
            await Assert.That(apiKeyIds.Contains(ApiKey.Fetch)).IsTrue();
            await Assert.That(apiKeyIds.Contains(ApiKey.Metadata)).IsTrue();
            await Assert.That(apiKeyIds.Contains(ApiKey.FindCoordinator)).IsTrue();
            await Assert.That(apiKeyIds.Contains(ApiKey.ConsumerGroupHeartbeat)).IsTrue();

            // The physical connection is not exposed until this immutable snapshot exists.
            await Assert.That(capabilities.HasApi(ApiKey.Produce)).IsTrue();
            await Assert.That(capabilities.HasApi(ApiKey.Fetch)).IsTrue();
            await Assert.That(capabilities.HasApi(ApiKey.Metadata)).IsTrue();
            ApiVersion brokerMetadata = response.ApiKeys.Single(api => api.ApiKey == ApiKey.Metadata);
            short expectedMetadataVersion = Math.Min(
                brokerMetadata.MaxVersion,
                MetadataRequest.HighestSupportedVersion);
            await Assert.That(capabilities.NegotiateVersion(
                    ApiKey.Metadata,
                    MetadataRequest.LowestSupportedVersion,
                    MetadataRequest.HighestSupportedVersion))
                .IsEqualTo(expectedMetadataVersion);
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    [Test]
    [SupportsKafka(440)]
    public async Task Connection_MetadataClusterCheck_RejectsMisrouteAndRecovers()
    {
        await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
        Admin.ClusterDescription cluster = await admin.DescribeClusterAsync();
        string clusterId = cluster.ClusterId
            ?? throw new InvalidOperationException("Broker did not return a cluster ID.");
        Metadata.BrokerNode broker = cluster.Nodes[0];
        (string host, int port) = ParseBootstrapEndpoint(KafkaContainer.BootstrapServers);

        await using var pool = new ConnectionPool(
            "metadata-cluster-check-test",
            new ConnectionOptions
            {
                RequestTimeout = TimeSpan.FromSeconds(30),
                ReconnectBackoff = TimeSpan.Zero,
                ReconnectBackoffMax = TimeSpan.Zero
            },
            loggerFactory: null);
        var identityPool = (IMetadataClusterIdentityPool)pool;
        identityPool.ConfigureMetadataClusterCheck(enabled: true);
        identityPool.UpdateMetadataClusterId("unexpected-cluster-id");
        pool.RegisterBroker(broker.NodeId, host, port);

        Func<Task> connectToMisroutedBroker = () =>
            pool.GetConnectionAsync(broker.NodeId).AsTask();
        KafkaException? exception = await Assert.That(connectToMisroutedBroker)
            .Throws<KafkaException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.RebootstrapRequired);
        await Assert.That(identityPool.TryConsumeMetadataRebootstrapRequest()).IsTrue();

        identityPool.UpdateMetadataClusterId(clusterId);
        IKafkaConnection connection = await pool.GetConnectionAsync(broker.NodeId);

        await Assert.That(connection.IsConnected).IsTrue();
    }

    [Test]
    public async Task Connection_MetadataClusterCheck_BrokerLookupDoesNotReuseBootstrapConnection()
    {
        await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
        Admin.ClusterDescription cluster = await admin.DescribeClusterAsync();
        string clusterId = cluster.ClusterId
            ?? throw new InvalidOperationException("Broker did not return a cluster ID.");
        Metadata.BrokerNode broker = cluster.Nodes[0];
        (string host, int port) = ParseBootstrapEndpoint(KafkaContainer.BootstrapServers);

        await using var pool = new ConnectionPool(
            "bootstrap-reuse-test",
            new ConnectionOptions
            {
                RequestTimeout = TimeSpan.FromSeconds(30),
                ReconnectBackoff = TimeSpan.Zero,
                ReconnectBackoffMax = TimeSpan.Zero
            },
            loggerFactory: null);
        var identityPool = (IMetadataClusterIdentityPool)pool;
        identityPool.ConfigureMetadataClusterCheck(enabled: true);

        IKafkaConnection bootstrap = await pool.GetConnectionAsync(host, port, CancellationToken.None);
        identityPool.UpdateMetadataClusterId(clusterId);
        pool.RegisterBroker(broker.NodeId, host, port);

        IKafkaConnection connection = await pool.GetConnectionAsync(broker.NodeId);

        await Assert.That(connection).IsNotSameReferenceAs(bootstrap);
        await Assert.That(connection.BrokerId).IsEqualTo(broker.NodeId);
        await Assert.That(connection.IsConnected).IsTrue();
        // Later bootstrap lookups share the broker connection instead of opening another socket.
        await Assert.That(await pool.GetConnectionAsync(host, port, CancellationToken.None))
            .IsSameReferenceAs(connection);
    }

    [Test]
    public async Task Connection_BrokerEndpointChange_ReplacesLiveConnection()
    {
        await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();
        Admin.ClusterDescription cluster = await admin.DescribeClusterAsync();
        Metadata.BrokerNode broker = cluster.Nodes[0];
        (string host, int port) = ParseBootstrapEndpoint(KafkaContainer.BootstrapServers);
        string replacementHost = host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            ? "127.0.0.1"
            : "localhost";

        await using var pool = new ConnectionPool(
            "endpoint-change-test",
            new ConnectionOptions
            {
                RequestTimeout = TimeSpan.FromSeconds(30),
                ReconnectBackoff = TimeSpan.Zero,
                ReconnectBackoffMax = TimeSpan.Zero
            },
            loggerFactory: null);
        pool.RegisterBroker(broker.NodeId, host, port);
        IKafkaConnection staleConnection = await pool.GetConnectionAsync(broker.NodeId);

        pool.RegisterBroker(broker.NodeId, replacementHost, port);
        IKafkaConnection replacement = await pool.GetConnectionAsync(broker.NodeId);

        await Assert.That(replacement).IsNotSameReferenceAs(staleConnection);
        await Assert.That(replacement.Host).IsEqualTo(replacementHost);
        await Assert.That(replacement.IsConnected).IsTrue();
    }

    [Test]
    public async Task Metadata_SupportsExpectedVersions()
    {
        var connectionOptions = new ConnectionOptions
        {
            RequestTimeout = TimeSpan.FromSeconds(30)
        };

        var pool = new ConnectionPool("test-client", connectionOptions, null);
        (string host, int port) = ParseBootstrapEndpoint(KafkaContainer.BootstrapServers);

        try
        {
            IKafkaConnection connection = await pool.GetConnectionAsync(host, port, CancellationToken.None);

            ApiVersionsResponse apiResponse = await SendApiVersionsAsync(connection);

            ApiVersion metadataApi = apiResponse.ApiKeys.FirstOrDefault(k => k.ApiKey == ApiKey.Metadata);

            // Assert - Metadata should support at least v0-v9 (modern Kafka)
            await Assert.That((int)metadataApi.MinVersion).IsLessThanOrEqualTo(0);
            await Assert.That((int)metadataApi.MaxVersion).IsGreaterThanOrEqualTo(9);
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task Produce_SupportsExpectedVersions()
    {
        var connectionOptions = new ConnectionOptions
        {
            RequestTimeout = TimeSpan.FromSeconds(30)
        };

        var pool = new ConnectionPool("test-client", connectionOptions, null);
        (string host, int port) = ParseBootstrapEndpoint(KafkaContainer.BootstrapServers);

        try
        {
            IKafkaConnection connection = await pool.GetConnectionAsync(host, port, CancellationToken.None);

            ApiVersionsResponse apiResponse = await SendApiVersionsAsync(connection);

            ApiVersion produceApi = apiResponse.ApiKeys.FirstOrDefault(k => k.ApiKey == ApiKey.Produce);

            // Assert - Produce should support RecordBatch v2 format (v3+)
            await Assert.That((int)produceApi.MaxVersion).IsGreaterThanOrEqualTo(3);
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task Fetch_SupportsExpectedVersions()
    {
        var connectionOptions = new ConnectionOptions
        {
            RequestTimeout = TimeSpan.FromSeconds(30)
        };

        var pool = new ConnectionPool("test-client", connectionOptions, null);
        (string host, int port) = ParseBootstrapEndpoint(KafkaContainer.BootstrapServers);

        try
        {
            IKafkaConnection connection = await pool.GetConnectionAsync(host, port, CancellationToken.None);

            ApiVersionsResponse apiResponse = await SendApiVersionsAsync(connection);

            ApiVersion fetchApi = apiResponse.ApiKeys.FirstOrDefault(k => k.ApiKey == ApiKey.Fetch);
            short negotiatedVersion = ((IKafkaCapabilityProvider)connection).Capabilities.NegotiateVersion(
                ApiKey.Fetch,
                FetchRequest.LowestSupportedVersion,
                FetchRequest.HighestSupportedVersion);

            // The client selects the newest mutually supported consumer Fetch schema.
            await Assert.That((int)fetchApi.MaxVersion).IsGreaterThanOrEqualTo(4);
            await Assert.That(negotiatedVersion)
                .IsEqualTo(Math.Min(fetchApi.MaxVersion, FetchRequest.HighestSupportedVersion));
            if (KafkaContainer.Version >= 431)
            {
                await Assert.That(negotiatedVersion).IsEqualTo((short)18);
            }
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task GroupProtocol_SupportsKip848ConsumerGroupHeartbeat()
    {
        var connectionOptions = new ConnectionOptions
        {
            RequestTimeout = TimeSpan.FromSeconds(30)
        };

        var pool = new ConnectionPool("test-client", connectionOptions, null);
        (string host, int port) = ParseBootstrapEndpoint(KafkaContainer.BootstrapServers);

        try
        {
            IKafkaConnection connection = await pool.GetConnectionAsync(host, port, CancellationToken.None);

            ApiVersionsResponse apiResponse = await SendApiVersionsAsync(connection);

            // Kafka 4.0+ must support ConsumerGroupHeartbeat (KIP-848)
            await Assert.That(apiResponse.ApiKeys.Any(k => k.ApiKey == ApiKey.ConsumerGroupHeartbeat)).IsTrue();
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task Producer_NegotiatesCompatibleVersion_AndProduces()
    {
        // This test verifies that the producer correctly negotiates API versions
        // and can produce messages using the negotiated version
        string topic = await KafkaContainer.CreateTestTopicAsync();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-version")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act - producing should negotiate version automatically
        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value"
        }, CancellationToken.None);

        // Assert
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task Consumer_NegotiatesCompatibleVersion_AndConsumes()
    {
        // This test verifies that the consumer correctly negotiates API versions
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value"
        }, CancellationToken.None);

        // Act - consumer should negotiate versions automatically
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-version")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // Assert
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Value).IsEqualTo("value");
    }

    [Test]
    public async Task FlexibleProtocol_WorksWithTaggedFields()
    {
        // Tests that flexible protocol versions (with tagged fields) work correctly
        // Flexible versions use COMPACT_ types and support tagged fields
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-flexible")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce with headers (uses flexible protocol features)
        var headers = new Headers
        {
            { "header1", "value1"u8.ToArray() }
        };

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value",
            Headers = headers
        }, CancellationToken.None);

        // Consume
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-flexible")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token);

        // Assert
        await Assert.That(result).IsNotNull();
        ConsumeResult<string, string> r = result!.Value;
        await Assert.That(r.Headers.Count).IsGreaterThanOrEqualTo(1);
    }

    [Test]
    public async Task RecordBatchV2_CorrectlyEncodesAndDecodes()
    {
        // Tests that RecordBatch v2 format (used in Kafka 0.11+) works correctly
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"test-group-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-batch")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Produce multiple messages (will be batched)
        int messagesToProduce = 5;
        for (int i = 0; i < messagesToProduce; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None);
        }

        // Consume all
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-consumer-batch")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        var messages = new List<ConsumeResult<string, string>>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
        {
            messages.Add(msg);
            if (messages.Count >= messagesToProduce)
            {
                break;
            }
        }

        // Assert
        await Assert.That(messages).Count().IsEqualTo(messagesToProduce);
        for (int i = 0; i < messagesToProduce; i++)
        {
            await Assert.That(messages[i].Key).IsEqualTo($"key-{i}");
            await Assert.That(messages[i].Value).IsEqualTo($"value-{i}");
        }
    }

    [Test]
    public async Task FindCoordinator_SupportsV6Format()
    {
        var connectionOptions = new ConnectionOptions
        {
            RequestTimeout = TimeSpan.FromSeconds(30)
        };

        var pool = new ConnectionPool("test-client", connectionOptions, null);
        (string host, int port) = ParseBootstrapEndpoint(KafkaContainer.BootstrapServers);

        try
        {
            IKafkaConnection connection = await pool.GetConnectionAsync(host, port, CancellationToken.None);

            var request = new FindCoordinatorRequest
            {
                Key = "test-group",
                KeyType = CoordinatorType.Group
            };

            FindCoordinatorResponse response = await connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                request,
                FindCoordinatorRequest.HighestSupportedVersion,
                CancellationToken.None);

            await Assert.That(response.Coordinators.Count).IsGreaterThan(0);
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    [Test]
    public async Task Metadata_SupportsV12FlexibleFormat()
    {
        // Tests that Metadata v12 (flexible) format works correctly
        string topic = await KafkaContainer.CreateTestTopicAsync();

        var connectionOptions = new ConnectionOptions
        {
            RequestTimeout = TimeSpan.FromSeconds(30)
        };

        var pool = new ConnectionPool("test-client", connectionOptions, null);
        (string host, int port) = ParseBootstrapEndpoint(KafkaContainer.BootstrapServers);

        try
        {
            IKafkaConnection connection = await pool.GetConnectionAsync(host, port, CancellationToken.None);

            // Get API versions first
            var apiRequest = new ApiVersionsRequest();
            ApiVersionsResponse apiResponse = await connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                apiRequest,
                0,
                CancellationToken.None);

            ApiVersion metadataApi = apiResponse.ApiKeys.FirstOrDefault(k => k.ApiKey == ApiKey.Metadata);

            // Test with v12 if supported
            short version = Math.Min((short)12, metadataApi.MaxVersion);
            if (version >= 9) // v9+ is flexible
            {
                var request = MetadataRequest.ForTopics(topic);

                MetadataResponse response = await connection.SendAsync<MetadataRequest, MetadataResponse>(
                    request,
                    version,
                    CancellationToken.None);

                await Assert.That(response.Brokers.Count).IsGreaterThan(0);
                await Assert.That(response.Topics.Count).IsGreaterThan(0);

                TopicMetadata? topicInfo = response.Topics.FirstOrDefault(t => t.Name == topic);
                await Assert.That(topicInfo).IsNotNull();
            }
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }
}
