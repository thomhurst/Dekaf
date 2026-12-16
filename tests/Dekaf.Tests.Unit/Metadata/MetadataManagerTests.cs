using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Dekaf.Tests.Unit.Metadata;

/// <summary>
/// Unit tests for MetadataManager, focusing on endpoint caching behavior.
/// These tests verify that the endpoint cache is properly invalidated when broker
/// topology changes, including both count changes and membership changes.
/// </summary>
public class MetadataManagerTests
{
    /// <summary>
    /// Creates a minimal MetadataManager for testing.
    /// Uses a null connection pool since we're only testing the caching logic.
    /// </summary>
    private static MetadataManager CreateTestManager()
    {
        // MetadataManager requires a connection pool, but we won't call methods that use it
        // We're only testing GetEndpointsToTry which uses ClusterMetadata
        return new MetadataManager(
            connectionPool: null!,
            bootstrapServers: ["localhost:9092"]);
    }

    private static void SetTrustedClusterId(MetadataManager manager, string clusterId)
    {
        typeof(MetadataManager).GetMethod(
            "UpdateMetadataClusterId",
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            types: [typeof(string)],
            modifiers: null)!.Invoke(manager, [clusterId]);
    }

    [Test]
    [Arguments((short)0, (short)3, (short)2, (short)6, (short)3)]
    [Arguments((short)2, (short)6, (short)0, (short)3, (short)3)]
    [Arguments((short)4, (short)4, (short)4, (short)4, (short)4)]
    public async Task GetNegotiatedApiVersion_OverlappingRanges_ReturnsHighestCommonVersion(
        short brokerMinVersion,
        short brokerMaxVersion,
        short clientMinVersion,
        short clientMaxVersion,
        short expectedVersion)
    {
        await using MetadataManager manager = CreateTestManager();
        manager.SetApiVersion(ApiKey.Fetch, brokerMinVersion, brokerMaxVersion);

        short version = manager.GetNegotiatedApiVersion(ApiKey.Fetch, clientMinVersion, clientMaxVersion);

        await Assert.That(version).IsEqualTo(expectedVersion);
    }

    [Test]
    [Arguments((short)0, (short)3, (short)5, (short)6)]
    [Arguments((short)5, (short)6, (short)0, (short)3)]
    public async Task GetNegotiatedApiVersion_DisjointRanges_ThrowsBrokerVersionException(
        short brokerMinVersion,
        short brokerMaxVersion,
        short clientMinVersion,
        short clientMaxVersion)
    {
        await using MetadataManager manager = CreateTestManager();
        manager.SetApiVersion(ApiKey.Fetch, brokerMinVersion, brokerMaxVersion);

        BrokerVersionException exception = Assert.Throws<BrokerVersionException>(() =>
            manager.GetNegotiatedApiVersion(ApiKey.Fetch, clientMinVersion, clientMaxVersion));

        await Assert.That(exception).IsNotNull();
        await Assert.That(exception!.Message).Contains("Fetch");
        await Assert.That(exception.Message).Contains($"client [{clientMinVersion}, {clientMaxVersion}]");
        await Assert.That(exception.Message).Contains($"broker [{brokerMinVersion}, {brokerMaxVersion}]");
    }

    [Test]
    public async Task GetNegotiatedApiVersion_MissingApiKey_ThrowsBrokerVersionException()
    {
        await using MetadataManager manager = CreateTestManager();

        BrokerVersionException exception = Assert.Throws<BrokerVersionException>(() =>
            manager.GetNegotiatedApiVersion(ApiKey.Fetch, 0, 18));

        await Assert.That(exception).IsNotNull();
        await Assert.That(exception!.Message).Contains("Fetch");
        await Assert.That(exception.Message).Contains("client [0, 18]");
        await Assert.That(exception.Message).Contains("API absent");
    }

    [Test]
    public async Task GetNegotiatedApiVersion_InvalidClientRange_ThrowsArgumentOutOfRangeException()
    {
        await using MetadataManager manager = CreateTestManager();
        manager.SetApiVersion(ApiKey.Fetch, 0, 18);

        ArgumentOutOfRangeException exception = Assert.Throws<ArgumentOutOfRangeException>(() =>
            manager.GetNegotiatedApiVersion(ApiKey.Fetch, 5, 4));

        await Assert.That(exception).IsNotNull();
    }

    [Test]
    public async Task TryGetNegotiatedApiVersion_ReturnsFalseForMissingOrDisjointApi()
    {
        await using MetadataManager manager = CreateTestManager();
        manager.SetApiVersion(ApiKey.Fetch, 0, 3);

        bool disjoint = manager.TryGetNegotiatedApiVersion(ApiKey.Fetch, 5, 6, out short disjointVersion);
        bool missing = manager.TryGetNegotiatedApiVersion(ApiKey.Produce, 0, 12, out short missingVersion);

        await Assert.That(disjoint).IsFalse();
        await Assert.That(disjointVersion).IsEqualTo(default(short));
        await Assert.That(missing).IsFalse();
        await Assert.That(missingVersion).IsEqualTo(default(short));
    }

    [Test]
    public async Task TryGetNegotiatedApiVersion_OverlappingRange_ReturnsHighestCommonVersion()
    {
        await using MetadataManager manager = CreateTestManager();
        manager.SetApiVersion(ApiKey.Fetch, 2, 6);

        bool supported = manager.TryGetNegotiatedApiVersion(ApiKey.Fetch, 0, 3, out short version);

        await Assert.That(supported).IsTrue();
        await Assert.That(version).IsEqualTo((short)3);
    }

    /// <summary>
    /// Helper to create a test MetadataResponse with the specified brokers.
    /// </summary>
    private static MetadataResponse CreateMetadataResponse(params (int nodeId, string host, int port)[] brokers)
    {
        var brokerList = new List<BrokerMetadata>();
        foreach ((int nodeId, string host, int port) in brokers)
        {
            brokerList.Add(new BrokerMetadata
            {
                NodeId = nodeId,
                Host = host,
                Port = port
            });
        }

        return new MetadataResponse
        {
            Brokers = brokerList,
            Topics = Array.Empty<TopicMetadata>()
        };
    }

    [Test]
    public async Task GetEndpointsToTry_InitialState_ReturnsBootstrapServers()
    {
        MetadataManager manager = CreateTestManager();

        IReadOnlyList<(int BrokerId, string Host, int Port)> endpoints = manager.GetEndpointsToTry();

        await Assert.That(endpoints.Count).IsEqualTo(1);
        await Assert.That(endpoints[0]).IsEquivalentTo((-1, "localhost", 9092));
    }

    [Test]
    public async Task GetEndpointsToTry_AfterMetadataUpdate_RetainsBootstrapFallback()
    {
        MetadataManager manager = CreateTestManager();

        // Update with broker metadata
        MetadataResponse response = CreateMetadataResponse(
            (1, "broker1", 9092),
            (2, "broker2", 9092),
            (3, "broker3", 9092));
        manager.Metadata.Update(response);
        SetTrustedClusterId(manager, "cluster-a");

        IReadOnlyList<(int BrokerId, string Host, int Port)> endpoints = manager.GetEndpointsToTry();

        await Assert.That(endpoints.Count).IsEqualTo(4);

        // First 3 should be known brokers
        await Assert.That(endpoints[0]).IsEquivalentTo((1, "broker1", 9092));
        await Assert.That(endpoints[1]).IsEquivalentTo((2, "broker2", 9092));
        await Assert.That(endpoints[2]).IsEquivalentTo((3, "broker3", 9092));
        await Assert.That(endpoints[3]).IsEquivalentTo((-1, "localhost", 9092));
    }

    [Test]
    public async Task GetEndpointsToTry_CacheHit_ReturnsSameCachedInstance()
    {
        MetadataManager manager = CreateTestManager();

        // Update with broker metadata
        MetadataResponse response = CreateMetadataResponse(
            (1, "broker1", 9092),
            (2, "broker2", 9092));
        manager.Metadata.Update(response);

        // First call builds cache
        IReadOnlyList<(int BrokerId, string Host, int Port)> endpoints1 = manager.GetEndpointsToTry();

        // Second call should return the same cached list (zero allocation)
        IReadOnlyList<(int BrokerId, string Host, int Port)> endpoints2 = manager.GetEndpointsToTry();

        // Verify endpoints are equal
        await Assert.That(endpoints1.Count).IsEqualTo(endpoints2.Count);
        for (int i = 0; i < endpoints1.Count; i++)
        {
            await Assert.That(endpoints1[i]).IsEquivalentTo(endpoints2[i]);
        }

        // IReadOnlyList return type prevents modification, so same instance is safe
        await Assert.That(ReferenceEquals(endpoints1, endpoints2)).IsTrue();
    }

    [Test]
    public async Task GetEndpointsToTry_BrokerCountChanges_InvalidatesCache()
    {
        MetadataManager manager = CreateTestManager();

        // Initial: 2 brokers
        MetadataResponse response1 = CreateMetadataResponse(
            (1, "broker1", 9092),
            (2, "broker2", 9092));
        manager.Metadata.Update(response1);
        IReadOnlyList<(int BrokerId, string Host, int Port)> endpoints1 = manager.GetEndpointsToTry();

        // Update: 3 brokers (count increased)
        MetadataResponse response2 = CreateMetadataResponse(
            (1, "broker1", 9092),
            (2, "broker2", 9092),
            (3, "broker3", 9092));
        manager.Metadata.Update(response2);
        IReadOnlyList<(int BrokerId, string Host, int Port)> endpoints2 = manager.GetEndpointsToTry();

        // Verify cache was invalidated and new broker appears
        await Assert.That(endpoints1.Count).IsEqualTo(3); // 2 brokers + 1 bootstrap
        await Assert.That(endpoints2.Count).IsEqualTo(4); // 3 brokers + 1 bootstrap

        // Verify new broker is in the list
        await Assert.That(endpoints2.Any(e => e.Host == "broker3" && e.Port == 9092)).IsTrue();
    }

    [Test]
    public async Task GetEndpointsToTry_BrokerMembershipChanges_InvalidatesCache()
    {
        MetadataManager manager = CreateTestManager();

        // Initial: brokers 1, 2, 3
        MetadataResponse response1 = CreateMetadataResponse(
            (1, "broker1", 9092),
            (2, "broker2", 9092),
            (3, "broker3", 9092));
        manager.Metadata.Update(response1);
        IReadOnlyList<(int BrokerId, string Host, int Port)> endpoints1 = manager.GetEndpointsToTry();

        // Update: broker 3 replaced by broker 4 (same count, different membership)
        // This is the critical scenario fixed by PR #86
        MetadataResponse response2 = CreateMetadataResponse(
            (1, "broker1", 9092),
            (2, "broker2", 9092),
            (4, "broker4", 9092));  // broker3 replaced by broker4
        manager.Metadata.Update(response2);
        IReadOnlyList<(int BrokerId, string Host, int Port)> endpoints2 = manager.GetEndpointsToTry();

        // Count should be the same
        await Assert.That(endpoints1.Count).IsEqualTo(endpoints2.Count);

        // But broker3 should be gone and broker4 should be present
        await Assert.That(endpoints1.Any(e => e.Host == "broker3")).IsTrue();
        await Assert.That(endpoints1.Any(e => e.Host == "broker4")).IsFalse();

        await Assert.That(endpoints2.Any(e => e.Host == "broker3")).IsFalse();
        await Assert.That(endpoints2.Any(e => e.Host == "broker4")).IsTrue();
    }

    [Test]
    public async Task GetEndpointsToTry_BrokerHostOrPortChanges_InvalidatesCache()
    {
        MetadataManager manager = CreateTestManager();

        // Initial: brokers on port 9092
        MetadataResponse response1 = CreateMetadataResponse(
            (1, "broker1", 9092),
            (2, "broker2", 9092));
        manager.Metadata.Update(response1);
        IReadOnlyList<(int BrokerId, string Host, int Port)> endpoints1 = manager.GetEndpointsToTry();

        // Update: broker2's port changed (same node ID, different port)
        MetadataResponse response2 = CreateMetadataResponse(
            (1, "broker1", 9092),
            (2, "broker2", 9093));  // port changed
        manager.Metadata.Update(response2);
        IReadOnlyList<(int BrokerId, string Host, int Port)> endpoints2 = manager.GetEndpointsToTry();

        // Verify endpoints changed
        int broker2Port1 = endpoints1.FirstOrDefault(e => e.Host == "broker2").Port;
        int broker2Port2 = endpoints2.FirstOrDefault(e => e.Host == "broker2").Port;

        await Assert.That(broker2Port1).IsEqualTo(9092);
        await Assert.That(broker2Port2).IsEqualTo(9093);
    }

    [Test]
    public async Task GetEndpointsToTry_MultipleCalls_ReturnsCachedReadOnlyList()
    {
        MetadataManager manager = CreateTestManager();

        MetadataResponse response = CreateMetadataResponse((1, "broker1", 9092));
        manager.Metadata.Update(response);

        IReadOnlyList<(int BrokerId, string Host, int Port)> endpoints1 = manager.GetEndpointsToTry();
        IReadOnlyList<(int BrokerId, string Host, int Port)> endpoints2 = manager.GetEndpointsToTry();

        // Both calls should return the same cached content (IReadOnlyList prevents modification)
        await Assert.That(endpoints1.Count).IsEqualTo(endpoints2.Count);
        await Assert.That(endpoints1[0]).IsEqualTo(endpoints2[0]);
    }

    [Test]
    public async Task GetEndpointsToTry_ThreadSafety_ConcurrentCallsDontCrash()
    {
        MetadataManager manager = CreateTestManager();

        MetadataResponse response = CreateMetadataResponse(
            (1, "broker1", 9092),
            (2, "broker2", 9092));
        manager.Metadata.Update(response);

        // Call GetEndpointsToTry concurrently from multiple threads
        var tasks = new List<Task>();
        for (int i = 0; i < 10; i++)
        {
            tasks.Add(Task.Run(() =>
            {
                for (int j = 0; j < 100; j++)
                {
                    IReadOnlyList<(int BrokerId, string Host, int Port)> _ = manager.GetEndpointsToTry();
                }
            }));
        }

        await Task.WhenAll(tasks);

        // If we get here without exceptions, thread-safety is working
        // No assertion needed - successful completion proves thread-safety
    }

    [Test]
    public async Task InitializeAsync_ConcurrentCalls_StartsOnce()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        int metadataRequests = 0;

        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(connection));

        connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                Arg.Any<ApiVersionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<ApiVersionsResponse>(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys =
                [
                    new ApiVersion(
                        ApiKey.Metadata,
                        MetadataRequest.LowestSupportedVersion,
                        MetadataRequest.HighestSupportedVersion)
                ]
            }));

        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref metadataRequests);
                return new ValueTask<MetadataResponse>(CreateMetadataResponse((1, "localhost", 9092)));
            });

        await using var manager = new MetadataManager(
            pool,
            ["localhost:9092"],
            new MetadataOptions { MetadataRefreshInterval = TimeSpan.FromHours(1) });

        await Task.WhenAll(
            manager.InitializeAsync().AsTask(),
            manager.InitializeAsync().AsTask());

        await Assert.That(metadataRequests).IsEqualTo(1);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task KnownTopicsRefresh_RequestsOnlyCachedNamesWithoutCreatingTopics(
        bool rebootstrap, bool expireIdle, CancellationToken cancellationToken)
    {
        const string Host = "127.0.0.1";
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = CreateSuccessfulMetadataConnection(Host, 9092);
        pool.GetConnectionAsync(Host, 9092, Arg.Any<CancellationToken>()).Returns(connection);
        pool.GetConnectionAsync(1, Arg.Any<CancellationToken>()).Returns(connection);

        var requests = new List<MetadataRequest>();
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                MetadataRequest request = call.Arg<MetadataRequest>();
                requests.Add(request);
                return ValueTask.FromResult(new MetadataResponse
                {
                    Brokers = [new BrokerMetadata { NodeId = 1, Host = Host, Port = 9092 }],
                    Topics = (request.Topics ?? []).Select(static topic => new TopicMetadata
                    {
                        Name = topic.Name!,
                        ErrorCode = ErrorCode.None,
                        Partitions = []
                    }).ToArray()
                });
            });

        await using var manager = new MetadataManager(pool, [Host + ":9092"],
            new MetadataOptions { EnableBackgroundRefresh = false })
        {
            ProducerTopicIdleMs = expireIdle ? 10 : 300_000,
            HasPendingDelivery = static (name, _) => name == "payments"
        };
        await manager.InitializeAsync(cancellationToken);
        await manager.RefreshMetadataAsync(["orders"], forceRefresh: true, cancellationToken);
        await manager.RefreshMetadataAsync(["payments"], forceRefresh: true, cancellationToken);

        if (expireIdle)
        {
            await Task.Delay(50, cancellationToken);
        }

        if (rebootstrap)
        {
            bool recovered = await manager.TryRebootstrapImmediateAsync(null, cancellationToken);
            await Assert.That(recovered).IsTrue();
        }
        else
        {
            await manager.RefreshMetadataAsync(cancellationToken);
        }

        await Assert.That(requests.Count).IsEqualTo(4);
        await Assert.That(requests[0].Topics).IsNotNull();
        await Assert.That(requests[0].Topics!).IsEmpty();
        await Assert.That(requests[1].AllowAutoTopicCreation).IsTrue();
        string[] expectedTopics = expireIdle ? ["payments"] : ["orders", "payments"];
        await Assert.That(requests[3].Topics!.Select(static topic => topic.Name!)).IsEquivalentTo(expectedTopics);
        await Assert.That(manager.Metadata.GetTopic("orders") is null).IsEqualTo(expireIdle);
        await Assert.That(requests[3].AllowAutoTopicCreation).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SharedRefresh_CombinesLiveChildrenAndReleasesFullDiscovery(bool rebootstrap, CancellationToken cancellationToken)
    {
        const string Host = "127.0.0.1";
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = CreateSuccessfulMetadataConnection(Host, 9092);
        pool.GetConnectionAsync(Host, 9092, Arg.Any<CancellationToken>()).Returns(connection);
        pool.GetConnectionAsync(1, Arg.Any<CancellationToken>()).Returns(connection);
        string[]? subscription = ["orders", "payments"];
        Action? changeDuringRequest = null;
        var requests = new List<MetadataRequest>();
        connection.SendAsync<MetadataRequest, MetadataResponse>(Arg.Any<MetadataRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                MetadataRequest request = call.Arg<MetadataRequest>();
                requests.Add(request);
                changeDuringRequest?.Invoke();
                return ValueTask.FromResult(new MetadataResponse
                {
                    Brokers = [new BrokerMetadata { NodeId = 1, Host = Host, Port = 9092 }],
                    Topics = (request.Topics?.Select(static t => t.Name!) ?? ["unrelated", "orders", "payments"])
                        .Select(static name => new TopicMetadata { Name = name, ErrorCode = ErrorCode.None, Partitions = [] }).ToArray()
                });
            });
        var interests = new SharedTopicInterests();
        await using var manager = new MetadataManager(pool, [$"{Host}:9092"], new MetadataOptions { EnableBackgroundRefresh = false })
        {
            SharedTopics = interests
        };
        await manager.InitializeAsync(cancellationToken);
        await Assert.That(requests.Single().Topics!).IsEmpty();

        using IDisposable consumer = interests.Register(() => subscription);
        using IDisposable producer = interests.Retain(["orders"]);
        await RefreshAsync();
        await Assert.That(manager.Metadata.CaptureSnapshot().Topics.Keys).IsEquivalentTo(["orders", "payments"]);
        await Assert.That(requests[^1].Topics!.Count).IsEqualTo(2);

        subscription = null;
        await RefreshAsync();
        await Assert.That(requests[^1].Topics).IsNull();

        // Adopt an already cached topic after the request has left. The response may prune
        // unrelated routes but must preserve the new subscription until it can refresh it.
        subscription = ["payments"];
        changeDuringRequest = () => subscription = ["unrelated"];
        await RefreshAsync();
        await Assert.That(requests[^1].Topics!.Select(t => t.Name!)).IsEquivalentTo(["orders", "payments"]);
        await Assert.That(manager.Metadata.GetTopic("unrelated")).IsNotNull();
        changeDuringRequest = null;

        subscription = ["shipments"];
        using (interests.Retain(["audit"]))
        {
            await RefreshAsync();
            await Assert.That(manager.Metadata.CaptureSnapshot().Topics.Keys).IsEquivalentTo(["orders", "shipments", "audit"]);
        }

        consumer.Dispose();
        await RefreshAsync();
        await Assert.That(manager.Metadata.CaptureSnapshot().Topics.Keys).IsEquivalentTo(["orders"]);
        await Assert.That(requests[^1].AllowAutoTopicCreation).IsFalse();

        async Task RefreshAsync()
        {
            if (rebootstrap)
            {
                await Assert.That(await manager.TryRebootstrapImmediateAsync(null, cancellationToken)).IsTrue();
            }
            else
            {
                await manager.RefreshMetadataAsync(cancellationToken);
            }
        }
    }

    [Test]
    public async Task SharedProducerTopics_ExpiresIdleChildrenIndependentlyAndRetainsPendingDeliveries()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(new MetadataResponse
        {
            Brokers = [],
            Topics = [new TopicMetadata { Name = "orders", ErrorCode = ErrorCode.None, Partitions = [] }]
        });
        bool pending = true;
        var first = new SharedProducerTopics(1, metadata, (_, _) => pending);
        var second = new SharedProducerTopics(300_000, metadata, static (_, _) => false);
        long now = MonotonicClock.GetMilliseconds();
        ProducerTopicActivity old = first.RecordUse("orders", now - 10_000);
        second.RecordUse("orders", now);

        await Assert.That(first.GetActiveTopics().ToArray()).IsEquivalentTo(["orders"]);
        pending = false;
        await Assert.That(first.GetActiveTopics().ToArray()).IsEmpty();
        await Assert.That(old.TryUse(now)).IsFalse();
        await Assert.That(second.GetActiveTopics().ToArray()).IsEquivalentTo(["orders"]);
        await Assert.That(first.RecordUse("orders", now)).IsNotSameReferenceAs(old);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SharedProducerTopics_MissingRouteKeepsInterestUntilDeliveryCompletes(bool includeTopicError)
    {
        var metadata = new ClusterMetadata();
        await using var accumulator = new RecordAccumulator(new ProducerOptions { BootstrapServers = ["localhost:9092"] });
        var topics = new SharedProducerTopics(1, metadata, accumulator.HasPendingDelivery);
        topics.RecordUse("orders", MonotonicClock.GetMilliseconds() - 10_000);
        accumulator.SetPartitionQueueBytesForTest("orders", 2, 64);
        accumulator.SetPartitionQueueBytesForTest("payments", 2, 64);
        metadata.Update(new MetadataResponse
        {
            Brokers = [],
            Topics = includeTopicError
                ? [new TopicMetadata { Name = "orders", ErrorCode = ErrorCode.UnknownTopicOrPartition, Partitions = [] }]
                : []
        });

        await Assert.That(topics.GetActiveTopics().ToArray()).IsEquivalentTo(["orders"]);

        accumulator.SetPartitionQueueBytesForTest("orders", 2, 0);
        await Assert.That(topics.GetActiveTopics().ToArray()).IsEmpty();
    }

    [Test]
    public async Task ProducerTopicActivity_ExpiresOnlyIdleGeneration()
    {
        var topic = new TopicInfo { Name = "orders", Partitions = [] };
        var activity = new ProducerTopicActivity(1000, 0);
        await Assert.That(activity.TryUse(950)).IsTrue();
        await Assert.That(activity.TryExpire(1100, null, topic.Name, topic)).IsFalse();
        await Assert.That(activity.TryExpire(2100, static (_, _) => true, topic.Name, topic)).IsFalse();

        // A sender renews the topic between the maintenance scan and the retirement CAS.
        await Assert.That(activity.TryExpire(2100, (_, _) =>
        {
            activity.TryUse(2100);
            return false;
        }, topic.Name, topic)).IsFalse();
        await Assert.That(activity.TryExpire(3300, null, topic.Name, topic)).IsTrue();
        await Assert.That(activity.TryUse(3301)).IsFalse();
    }

    [Test]
    public async Task InitializeAsync_PublishesAuthoritativeBrokerStatusSnapshot()
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        connection.IsConnected.Returns(true);
        connection.BrokerId.Returns(-1);
        connection.Host.Returns("localhost");
        connection.Port.Returns(9092);
        connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                Arg.Any<ApiVersionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys =
                [
                    new ApiVersion(
                        ApiKey.Metadata,
                        MetadataRequest.LowestSupportedVersion,
                        MetadataRequest.HighestSupportedVersion)
                ]
            });
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(
                CreateMetadataResponse((1, "broker-1", 9092), (3, "broker-3", 9094)),
                CreateMetadataResponse((3, "broker-3", 9094)));
        await using var pool = new ConnectionPool(
            "metadata-status-test",
            new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) => ValueTask.FromResult(connection));
        await using var manager = new MetadataManager(
            pool,
            ["localhost:9092"],
            new MetadataOptions { EnableBackgroundRefresh = false });

        await manager.InitializeAsync();
        IReadOnlyList<Dekaf.Diagnostics.BrokerConnectionStatus> initial = ((IConnectionPoolStatusSource)pool).GetBrokerConnectionStatus();
        await manager.RefreshMetadataAsync();
        IReadOnlyList<Dekaf.Diagnostics.BrokerConnectionStatus> refreshed = ((IConnectionPoolStatusSource)pool).GetBrokerConnectionStatus();

        await Assert.That(initial.Select(static broker => broker.BrokerId)).IsEquivalentTo([1, 3]);
        await Assert.That(refreshed.Select(static broker => broker.BrokerId)).IsEquivalentTo([3]);
    }

    // KIP-1102: a REBOOTSTRAP_REQUIRED response is untrusted. Applying its brokers would retire
    // healthy connections and route partitions to a stale topology, so it is never applied,
    // whether or not the immediate rebootstrap succeeds.
    [Test]
    [Arguments(MetadataRecoveryStrategy.None)]
    [Arguments(MetadataRecoveryStrategy.Rebootstrap)]
    public async Task RefreshMetadataAsync_RebootstrapRequired_NeverAppliesBrokersOrSnapshot(
        MetadataRecoveryStrategy recoveryStrategy)
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        connection.IsConnected.Returns(true);
        connection.BrokerId.Returns(-1);
        connection.Host.Returns("127.0.0.1");
        connection.Port.Returns(9092);
        await using var pool = new ConnectionPool(
            "metadata-status-test",
            new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) => ValueTask.FromResult(connection));
        connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                Arg.Any<ApiVersionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys =
                [
                    new ApiVersion(
                        ApiKey.Metadata,
                        MetadataRequest.LowestSupportedVersion,
                        MetadataRequest.HighestSupportedVersion)
                ]
            });
        var rejected = new MetadataResponse
        {
            ErrorCode = ErrorCode.RebootstrapRequired,
            Brokers =
            [
                new BrokerMetadata { NodeId = 99, Host = "untrusted", Port = 9199 }
            ],
            Topics = Array.Empty<TopicMetadata>()
        };
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(
                CreateMetadataResponse((1, "trusted", 9092)),
                rejected);
        await using var manager = new MetadataManager(
            pool,
            ["127.0.0.1:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                MetadataRecoveryStrategy = recoveryStrategy
            });

        await manager.InitializeAsync();
        IReadOnlyList<Dekaf.Diagnostics.BrokerConnectionStatus> trustedStatus = ((IConnectionPoolStatusSource)pool).GetBrokerConnectionStatus();
        await Assert.That(async () => await manager.RefreshMetadataAsync()).ThrowsException();
        IReadOnlyList<Dekaf.Diagnostics.BrokerConnectionStatus> rejectedStatus = ((IConnectionPoolStatusSource)pool).GetBrokerConnectionStatus();

        await Assert.That(trustedStatus.Select(static broker => broker.BrokerId)).IsEquivalentTo([1]);
        await Assert.That(rejectedStatus.Select(static broker => broker.BrokerId)).IsEquivalentTo([1]);
        await Assert.That(manager.Metadata.GetBroker(99)).IsNull();
        await Assert.That(manager.Metadata.GetBroker(1)).IsNotNull();
        await Assert.That(async () => await pool.GetConnectionAsync(99)).Throws<UnknownBrokerException>();
    }

    [Test]
    public async Task InitializeAsync_VersionlessConnection_UsesCompatibleApiVersionsV3()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        short? requestedVersion = null;

        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(connection));
        connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                Arg.Any<ApiVersionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                requestedVersion = call.ArgAt<short>(1);
                return new ValueTask<ApiVersionsResponse>(new ApiVersionsResponse
                {
                    ErrorCode = ErrorCode.None,
                    ApiKeys =
                    [
                        new ApiVersion(
                            ApiKey.Metadata,
                            MetadataRequest.LowestSupportedVersion,
                            MetadataRequest.HighestSupportedVersion)
                    ]
                });
            });
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<MetadataResponse>(CreateMetadataResponse((1, "localhost", 9092))));

        await using var manager = new MetadataManager(
            pool,
            ["localhost:9092"],
            new MetadataOptions { EnableBackgroundRefresh = false });

        await manager.InitializeAsync();

        await Assert.That(requestedVersion).IsEqualTo((short)3);
    }

    [Test]
    public async Task InitializeAsync_HoldsConnectionLeaseAcrossNegotiationAndMetadataRequest()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        var connection = new LeaseTrackingConnection();
        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IKafkaConnection>(connection));

        await using var manager = new MetadataManager(
            pool,
            ["localhost:9092"],
            new MetadataOptions { EnableBackgroundRefresh = false });

        await manager.InitializeAsync();

        await Assert.That(connection.AllRequestsLeased).IsTrue();
        await Assert.That(connection.LeaseCount).IsEqualTo(0);
    }

    [Test]
    public async Task InitializeAsync_AttemptCapped_LogEarlyDebugAndTerminalWarning()
    {
        IConnectionPool pool = CreateFailingConnectionPool();
        var logger = new CapturingLogger<MetadataManager>();
        await using var manager = new MetadataManager(
            pool,
            ["localhost:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                MaxInitRetries = 3,
                RetryBackoffMs = 0,
                RetryBackoffMaxMs = 0
            },
            logger);

        Func<Task> act = () => manager.InitializeAsync().AsTask();
        await Assert.That(act).Throws<InvalidOperationException>();

        for (int attempt = 1; attempt <= 3; attempt++)
        {
            string expectedMessage = $"attempt {attempt} failed";
            await Assert.That(logger.Entries.Any(entry =>
                entry.Level == LogLevel.Debug &&
                entry.Message.Contains(expectedMessage, StringComparison.Ordinal))).IsTrue();
        }

        await Assert.That(logger.Entries.Any(entry =>
            entry.Level == LogLevel.Warning &&
            entry.Message.Contains("failed after 4 attempts", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task GetTopicMetadataAsync_TransportFailure_RetriesUntilCancelledAndReportsCause(
        CancellationToken cancellationToken)
    {
        // A produce to an uncached topic waits on this path for max.block.ms. A broker that
        // refuses connections used to fault it on the first attempt with a raw
        // InvalidOperationException instead of retrying for the caller's budget.
        int attempts = 0;
        var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref attempts) == 2)
                {
                    retried.TrySetResult();
                }

                return ValueTask.FromException<IKafkaConnection>(
                    new SocketException((int)SocketError.ConnectionRefused));
            });
        await using var manager = new MetadataManager(
            pool,
            ["localhost:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                RetryBackoffMs = 5,
                RetryBackoffMaxMs = 10
            });
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<TopicInfo?> pending = manager.GetTopicMetadataAsync("orders", budget.Token).AsTask();
        await retried.Task.WaitAsync(cancellationToken);
        budget.Cancel();

        OperationCanceledException? exception = await Assert.That(() => pending)
            .Throws<OperationCanceledException>();

        await Assert.That(exception!.InnerException).IsTypeOf<SocketException>();
        await Assert.That(attempts).IsGreaterThan(1);
    }

    [Test]
    public async Task GetTopicMetadataAsync_UnresolvedBootstrapHostname_RetriesUntilCancelledAndReportsCause(
        CancellationToken cancellationToken)
    {
        // Before the first successful refresh, a DNS miss on every bootstrap endpoint is the
        // "bootstrap resolution pending" state. The public RefreshMetadataAsync reports it as a
        // fatal BootstrapResolutionException; the metadata wait must keep retrying instead, so
        // a producer's first produce during a DNS outage waits for max.block.ms.
        int attempts = 0;
        var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref attempts) == 2)
                {
                    retried.TrySetResult();
                }

                return ValueTask.FromException<IKafkaConnection>(CreateDnsFailure("localhost", 9092));
            });
        await using var manager = new MetadataManager(
            pool,
            ["localhost:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                RetryBackoffMs = 5,
                RetryBackoffMaxMs = 10
            });
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<TopicInfo?> pending = manager.GetTopicMetadataAsync("orders", budget.Token).AsTask();
        await retried.Task.WaitAsync(cancellationToken);
        budget.Cancel();

        OperationCanceledException? exception = await Assert.That(() => pending)
            .Throws<OperationCanceledException>();

        await Assert.That(exception!.InnerException).IsTypeOf<DnsResolutionException>();
        await Assert.That(attempts).IsGreaterThan(1);
    }

    [Test]
    public async Task GetTopicMetadataAsync_FatalFailure_PropagatesWithoutRetry(CancellationToken cancellationToken)
    {
        int attempts = 0;
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref attempts);
                return ValueTask.FromException<IKafkaConnection>(
                    new AuthenticationException("Invalid credentials"));
            });
        await using var manager = new MetadataManager(
            pool,
            ["localhost:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                RetryBackoffMs = 5,
                RetryBackoffMaxMs = 10
            });

        await Assert.That(() => manager.GetTopicMetadataAsync("orders", cancellationToken).AsTask())
            .Throws<AuthenticationException>();

        await Assert.That(attempts).IsEqualTo(1);
    }

    [Test]
    [Arguments("absent", false)]
    [Arguments("empty", false)]
    [Arguments("unavailable", false)]
    [Arguments("orders", true)]
    public async Task TryGetCachedTopicMetadata_OnlyAcceptsUsableTopics_WithoutBrokerRequests(
        string topicName, bool expected)
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using var manager = new MetadataManager(
            pool, ["localhost:9092"], new MetadataOptions { EnableBackgroundRefresh = false });
        var partition = new PartitionMetadata
        {
            PartitionIndex = 0,
            LeaderId = 1,
            ErrorCode = ErrorCode.None,
            ReplicaNodes = [1],
            IsrNodes = [1]
        };
        manager.Metadata.Update(new MetadataResponse
        {
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }],
            Topics =
            [
                new TopicMetadata { Name = "empty", ErrorCode = ErrorCode.None, Partitions = [] },
                new TopicMetadata { Name = "unavailable", ErrorCode = ErrorCode.LeaderNotAvailable, Partitions = [partition] },
                new TopicMetadata { Name = "orders", ErrorCode = ErrorCode.None, Partitions = [partition] }
            ]
        });
        pool.ClearReceivedCalls();

        bool found = manager.TryGetCachedTopicMetadata(topicName, out TopicInfo? topic);

        await Assert.That(pool.ReceivedCalls()).IsEmpty();
        await Assert.That(found).IsEqualTo(expected);
        if (expected)
        {
            await Assert.That(topic).IsNotNull();
            await Assert.That(topic!.Name).IsEqualTo(topicName);
            await Assert.That(topic.PartitionCount).IsEqualTo(1);
        }
    }

    [Test]
    public async Task GetTopicMetadataAsync_TransportFailuresThenRecovery_ReturnsTheTopic(
        CancellationToken cancellationToken)
    {
        // Only the timeout side of the retry was covered: a cluster that comes back inside the
        // caller's budget must hand the topic to the waiting produce.
        int attempts = 0;
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = CreateTopicMetadataConnection("orders");
        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Increment(ref attempts) <= 3
                ? ValueTask.FromException<IKafkaConnection>(new SocketException((int)SocketError.ConnectionRefused))
                : new ValueTask<IKafkaConnection>(connection));
        await using var manager = new MetadataManager(
            pool,
            ["localhost:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                RetryBackoffMs = 1,
                RetryBackoffMaxMs = 2
            });

        TopicInfo? topic = await manager.GetTopicMetadataAsync("orders", cancellationToken);

        await Assert.That(topic).IsNotNull();
        await Assert.That(topic!.PartitionCount).IsEqualTo(1);
        await Assert.That(attempts).IsEqualTo(4);
    }

    [Test]
    public async Task GetTopicMetadataAsync_ConcurrentWaitersDuringOutage_ShareOneFetch(
        CancellationToken cancellationToken)
    {
        // 50 producers hit an uncached topic while no broker is reachable. They used to queue on
        // the refresh lock and run 50 back-to-back endpoint sweeps, each with its own Warning;
        // a waiter whose budget ended while still queued had no cause to report.
        const int Waiters = 50;
        int attempts = 0;
        int joined = 0;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(call => Interlocked.Increment(ref attempts) switch
            {
                1 => RefuseAfterRoundTripAsync(),
                2 => EndBudgetOnceAllJoinedAsync(),
                _ => WaitForAbandonAsync(call.Arg<CancellationToken>()),
            });

        // A refused connection still costs a round trip.
        static async ValueTask<IKafkaConnection> RefuseAfterRoundTripAsync()
        {
            await Task.Delay(10, CancellationToken.None).ConfigureAwait(false);
            throw new SocketException((int)SocketError.ConnectionRefused);
        }

        // The first attempt has failed, so the shared fetch has a cause to report. End the
        // budget only once every waiter has joined, rather than racing a wall-clock budget
        // against waiters that a starved thread pool has not started yet.
        async ValueTask<IKafkaConnection> EndBudgetOnceAllJoinedAsync()
        {
            await TestWait.UntilAsync(() => Volatile.Read(ref joined) == Waiters, CancellationToken.None)
                .ConfigureAwait(false);
            await budget.CancelAsync().ConfigureAwait(false);
            throw new SocketException((int)SocketError.ConnectionRefused);
        }

        // Later attempts only end when the last waiter abandons the fetch.
        static async ValueTask<IKafkaConnection> WaitForAbandonAsync(CancellationToken token)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            throw new UnreachableException();
        }

        var logger = new CapturingLogger<MetadataManager>();
        await using var manager = new MetadataManager(
            pool,
            ["localhost:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                RetryBackoffMs = 20,
                RetryBackoffMaxMs = 20
            },
            logger);

        var waits = new Task<Exception?>[Waiters];
        for (int i = 0; i < Waiters; i++)
        {
            waits[i] = Task.Run(async () =>
            {
                try
                {
                    // The synchronous part of the call joins the shared fetch.
                    ValueTask<TopicInfo?> wait = manager.GetTopicMetadataAsync("orders", budget.Token);
                    Interlocked.Increment(ref joined);
                    await wait.ConfigureAwait(false);
                    return (Exception?)null;
                }
                catch (Exception ex)
                {
                    return ex;
                }
            }, CancellationToken.None);
        }

        Exception?[] failures = await Task.WhenAll(waits);

        foreach (Exception? failure in failures)
        {
            await Assert.That(failure).IsTypeOf<OperationCanceledException>();
            await Assert.That(failure!.InnerException).IsTypeOf<SocketException>();
        }

        // One shared fetch: the failed attempt, the budget-ending attempt, and at most one more
        // before the last waiter leaves. Fifty independent loops would make at least fifty.
        await Assert.That(Volatile.Read(ref attempts)).IsLessThanOrEqualTo(3);
        int topicWarnings = logger.Entries.Count(entry =>
            entry.Level == LogLevel.Warning &&
            entry.Message.Contains("orders", StringComparison.Ordinal));
        await Assert.That(topicWarnings).IsEqualTo(1);
    }

    [Test]
    public async Task GetTopicMetadataAsync_LastWaiterLeaves_StopsTheSharedFetch(CancellationToken cancellationToken)
    {
        // The shared fetch must not keep probing an unreachable cluster after everyone who
        // wanted the topic gave up.
        int attempts = 0;
        int fetchAttempts = 0;
        CancellationTokenSource? endBudget = null;
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                Interlocked.Increment(ref attempts);
                // End the waiter's budget on the fetch's second attempt: the first has failed,
                // so the fetch has a cause to report, whatever the scheduling delays.
                if (!call.Arg<CancellationToken>().IsCancellationRequested
                    && Interlocked.Increment(ref fetchAttempts) == 2)
                {
                    _ = Volatile.Read(ref endBudget)!.CancelAsync();
                }

                return ValueTask.FromException<IKafkaConnection>(
                    new SocketException((int)SocketError.ConnectionRefused));
            });
        await using var manager = new MetadataManager(
            pool,
            ["localhost:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                RetryBackoffMs = 5,
                RetryBackoffMaxMs = 5
            });
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Volatile.Write(ref endBudget, budget);

        await Assert.That(() => manager.GetTopicMetadataAsync("orders", budget.Token).AsTask())
            .Throws<OperationCanceledException>();

        // Only an attempt already past its cancellation check may still start. A fetch that kept
        // probing would start one every 5 ms; load only slows such a loop down, so this window
        // cannot fail a correct fetch.
        int settled = Volatile.Read(ref attempts);
        await Task.Delay(200, cancellationToken);
        await Assert.That(Volatile.Read(ref attempts) - settled).IsLessThanOrEqualTo(1);

        // A later caller starts a fresh fetch rather than joining the cancelled one.
        settled = Volatile.Read(ref attempts);
        using var secondBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Volatile.Write(ref endBudget, secondBudget);
        Volatile.Write(ref fetchAttempts, 0);
        OperationCanceledException? second = await Assert.That(() => manager.GetTopicMetadataAsync("orders", secondBudget.Token).AsTask())
            .Throws<OperationCanceledException>();
        await Assert.That(second!.InnerException).IsTypeOf<SocketException>();
        await Assert.That(Volatile.Read(ref attempts)).IsGreaterThan(settled);
    }

    private static IKafkaConnection CreateTopicMetadataConnection(string topicName)
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                Arg.Any<ApiVersionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<ApiVersionsResponse>(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys =
                [
                    new ApiVersion(
                        ApiKey.Metadata,
                        MetadataRequest.LowestSupportedVersion,
                        MetadataRequest.HighestSupportedVersion)
                ]
            }));
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<MetadataResponse>(new MetadataResponse
            {
                Brokers = [new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }],
                Topics =
                [
                    new TopicMetadata
                    {
                        Name = topicName,
                        ErrorCode = ErrorCode.None,
                        Partitions =
                        [
                            new PartitionMetadata
                            {
                                PartitionIndex = 0,
                                LeaderId = 1,
                                ErrorCode = ErrorCode.None,
                                ReplicaNodes = [1],
                                IsrNodes = [1]
                            }
                        ]
                    }
                ]
            }));
        return connection;
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task TopicLookups_SendAllowAutoTopicCreationFromOptions(bool allow, CancellationToken cancellationToken)
    {
        // Every topic lookup used to hardcode allowAutoTopicCreation: true, so a client with the
        // option off still created mistyped topics on brokers with auto.create.topics.enable=true.
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = CreateTopicMetadataConnection("orders");
        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(connection));
        var options = new MetadataOptions { EnableBackgroundRefresh = false, AllowAutoTopicCreation = allow };

        // Each lookup path needs a cold cache, so each gets its own manager.
        await using (var manager = new MetadataManager(pool, ["localhost:9092"], options))
        {
            await Assert.That(await manager.GetTopicMetadataAsync("orders", cancellationToken)).IsNotNull();
        }

        await using (var manager = new MetadataManager(pool, ["localhost:9092"], options))
        {
            await Assert.That(manager.WaitForTopicMetadataSync("orders", 30_000)).IsNotNull();
        }

        await using (var manager = new MetadataManager(pool, ["localhost:9092"], options))
        {
            await manager.RefreshMetadataAsync(["orders"], cancellationToken: cancellationToken);
        }

        var topicRequests = connection.ReceivedCalls()
            .Select(call => call.GetArguments()[0])
            .OfType<MetadataRequest>()
            .Where(request => request.Topics is not null)
            .ToList();
        await Assert.That(topicRequests.Count).IsEqualTo(3);
        await Assert.That(topicRequests.All(request => request.AllowAutoTopicCreation == allow)).IsTrue();
    }

    [Test]
    public async Task GetPartitionLeaderAsync_CachedTopicWithoutLeader_RefreshesAndCachesElectedBroker(
        CancellationToken cancellationToken)
    {
        // A cached topic whose partition reports LeaderId = -1 (election in progress) must not
        // short-circuit the refresh: otherwise the elected broker is never discovered.
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = CreateSuccessfulMetadataConnection("localhost", 9092);
        pool.GetConnectionAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(connection));
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(connection));

        int leaderId = -1;
        var topicRequests = new List<MetadataRequest>();
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                MetadataRequest request = call.Arg<MetadataRequest>();
                if (request.Topics is not { Count: > 0 })
                {
                    return ValueTask.FromResult(CreateMetadataResponse((1, "localhost", 9092)));
                }

                topicRequests.Add(request);
                return ValueTask.FromResult(new MetadataResponse
                {
                    Brokers =
                    [
                        new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 },
                        new BrokerMetadata { NodeId = 2, Host = "elected-host", Port = 9093 }
                    ],
                    Topics =
                    [
                        new TopicMetadata
                        {
                            Name = "orders",
                            ErrorCode = ErrorCode.None,
                            Partitions =
                            [
                                new PartitionMetadata
                                {
                                    PartitionIndex = 0,
                                    LeaderId = leaderId,
                                    ErrorCode = leaderId < 0 ? ErrorCode.LeaderNotAvailable : ErrorCode.None,
                                    ReplicaNodes = [1, 2],
                                    IsrNodes = [1, 2]
                                }
                            ]
                        }
                    ]
                });
            });

        await using var manager = new MetadataManager(
            pool,
            ["localhost:9092"],
            new MetadataOptions { EnableBackgroundRefresh = false });
        await manager.InitializeAsync(cancellationToken);
        await manager.RefreshMetadataAsync(["orders"], forceRefresh: true, cancellationToken);

        await Assert.That(topicRequests.Count).IsEqualTo(1);
        await Assert.That(manager.Metadata.GetTopic("orders")).IsNotNull();
        await Assert.That(manager.TryGetCachedPartitionLeader("orders", 0)).IsNull();
        await Assert.That(topicRequests.Count).IsEqualTo(1);

        leaderId = 2;
        BrokerNode? elected = await manager.GetPartitionLeaderAsync("orders", 0, cancellationToken);

        await Assert.That(topicRequests.Count).IsEqualTo(2);
        await Assert.That(topicRequests[1].Topics!.Select(static topic => topic.Name!)).IsEquivalentTo(["orders"]);
        await Assert.That(elected).IsNotNull();
        await Assert.That(elected!.NodeId).IsEqualTo(2);
        await Assert.That(elected.Host).IsEqualTo("elected-host");
        await Assert.That(elected.Port).IsEqualTo(9093);

        BrokerNode? cached = manager.TryGetCachedPartitionLeader("orders", 0);
        BrokerNode? asyncCached = await manager.GetPartitionLeaderAsync("orders", 0, cancellationToken);

        await Assert.That(cached?.NodeId).IsEqualTo(2);
        await Assert.That(asyncCached?.NodeId).IsEqualTo(2);
        await Assert.That(topicRequests.Count).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConsumerRefresh_ReplacesScopeAndMergesAssignedIds(bool rebootstrap, CancellationToken cancellationToken)
    {
        const string Host = "127.0.0.1";
        var assignedId = Guid.NewGuid();
        var missingId = Guid.NewGuid();
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = CreateSuccessfulMetadataConnection(Host, 9092);
        pool.GetConnectionAsync(Host, 9092, Arg.Any<CancellationToken>()).Returns(connection);
        pool.GetConnectionAsync(1, Arg.Any<CancellationToken>()).Returns(connection);
        var requests = new List<MetadataRequest>();
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                MetadataRequest request = call.Arg<MetadataRequest>();
                requests.Add(request);
                return ValueTask.FromResult(new MetadataResponse
                {
                    Brokers = [new BrokerMetadata { NodeId = 1, Host = Host, Port = 9092 }],
                    Topics = request.Topics!.Select(topic => new TopicMetadata
                    {
                        Name = topic.Name ?? (topic.TopicId == assignedId ? "assigned" : string.Empty),
                        TopicId = topic.TopicId ?? Guid.Empty,
                        ErrorCode = topic.TopicId == missingId ? ErrorCode.UnknownTopicId : ErrorCode.None,
                        Partitions = []
                    }).ToArray()
                });
            });
        await using var manager = new MetadataManager(pool, [$"{Host}:9092"], new MetadataOptions
        {
            EnableBackgroundRefresh = false,
            AllowAutoTopicCreation = false
        });
        string[] subscription = ["initial"];
        manager.SetConsumerTopicProvider(() => subscription);

        await manager.InitializeAsync(cancellationToken);
        await manager.RefreshAssignmentMetadataAsync([assignedId, missingId], cancellationToken);

        await Assert.That(requests[0].Topics!.Select(static topic => topic.Name!)).IsEquivalentTo(["initial"]);
        await Assert.That(requests[0].AllowAutoTopicCreation).IsFalse();
        await Assert.That(requests[1].Topics!.Select(static topic => topic.TopicId!.Value)).IsEquivalentTo([assignedId, missingId]);
        await Assert.That(requests[1].AllowAutoTopicCreation).IsFalse();
        await Assert.That(manager.Metadata.CaptureSnapshot().Topics.Keys).IsEquivalentTo(["initial", "assigned"]);
        await Assert.That(manager.Metadata.CaptureSnapshot().TopicsById.ContainsKey(missingId)).IsFalse();

        subscription = ["replacement"];
        if (rebootstrap)
        {
            await Assert.That(await manager.TryRebootstrapImmediateAsync(null, cancellationToken)).IsTrue();
        }
        else
        {
            await Dekaf.Retry.RetryHelper.RefreshMetadataForRetryAsync(manager, cancellationToken);
        }

        await Assert.That(requests[2].Topics!.Select(static topic => topic.Name!)).IsEquivalentTo(["replacement"]);
        await Assert.That(manager.Metadata.CaptureSnapshot().Topics.Keys).IsEquivalentTo(["replacement"]);
        await Assert.That(manager.Metadata.CaptureSnapshot().TopicsById).IsEmpty();
    }

    [Test]
    public async Task MetadataOptions_AllowAutoTopicCreation_DefaultsToTrue()
    {
        await Assert.That(new MetadataOptions().AllowAutoTopicCreation).IsTrue();
    }

    [Test]
    public async Task InitializeAsync_DefaultRetries_TimeBounded_ThrowsKafkaTimeoutException()
    {
        IConnectionPool pool = CreateFailingConnectionPool();
        var logger = new CapturingLogger<MetadataManager>();
        await using var manager = new MetadataManager(
            pool,
            ["localhost:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                InitTimeoutMs = 100,
                RetryBackoffMs = 10,
                RetryBackoffMaxMs = 20
            },
            logger);

        long startedAt = Stopwatch.GetTimestamp();
        Func<Task> act = () => manager.InitializeAsync().AsTask();
        KafkaTimeoutException? exception = await Assert.That(act).Throws<KafkaTimeoutException>();
        TimeSpan elapsed = Stopwatch.GetElapsedTime(startedAt);

        // Retries until the time budget is exhausted, then surfaces a timeout
        // carrying the last underlying failure.
        await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Metadata);
        await Assert.That(exception.InnerException).IsNotNull();
        await Assert.That(elapsed).IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(100));
        await Assert.That(logger.Entries.Any(entry =>
            entry.Level == LogLevel.Warning &&
            entry.Message.Contains("Metadata initialization failed after", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task InitializeAsync_TemporaryTokenEndpointFailure_RetriesUntilItRecovers()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = CreateSuccessfulMetadataConnection("localhost", 9092);
        int attempts = 0;
        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Increment(ref attempts) <= 2
                ? ValueTask.FromException<IKafkaConnection>(CreateTokenEndpointFailure())
                : ValueTask.FromResult(connection));
        await using var manager = new MetadataManager(
            pool,
            ["localhost:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                RetryBackoffMs = 1,
                RetryBackoffMaxMs = 1
            });

        await manager.InitializeAsync();

        await Assert.That(attempts).IsEqualTo(3);
    }

    [Test]
    public async Task InitializeAsync_TokenEndpointOutageOutlastsTheBudget_KeepsTheHttpStatus()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException<IKafkaConnection>(CreateTokenEndpointFailure()));
        await using var manager = new MetadataManager(
            pool,
            ["localhost:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                InitTimeoutMs = 50,
                RetryBackoffMs = 10,
                RetryBackoffMaxMs = 10
            });

        KafkaTimeoutException? exception = await Assert.That(() => manager.InitializeAsync().AsTask())
            .Throws<KafkaTimeoutException>();

        await Assert.That(exception!.GetBaseException()).IsTypeOf<AuthenticationException>();
        await Assert.That(exception.ToString()).Contains("ServiceUnavailable");
    }

    [Test]
    public async Task InitializeAsync_TransientBootstrapDnsFailure_RecoversWithinDedicatedDeadline()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = CreateSuccessfulMetadataConnection("recovering-host", 9092);
        int attempts = 0;
        pool.GetConnectionAsync("recovering-host", 9092, Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Increment(ref attempts) <= 2
                ? ValueTask.FromException<IKafkaConnection>(CreateDnsFailure("recovering-host", 9092))
                : ValueTask.FromResult<IKafkaConnection>(connection));

        await using var manager = new MetadataManager(
            pool,
            ["recovering-host:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                InitTimeoutMs = 1000,
                MaxInitRetries = 0,
                BootstrapResolveTimeoutMs = 1000,
                RetryBackoffMs = 0,
                RetryBackoffMaxMs = 0
            });

        await manager.InitializeAsync();

        await Assert.That(attempts).IsEqualTo(3);
        await Assert.That(manager.Metadata.LastRefreshed).IsNotEqualTo(default(DateTimeOffset));
    }

    [Test]
    public async Task InitializeAsync_MetadataDeadlineDoesNotCapBootstrapDnsRecovery()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = CreateSuccessfulMetadataConnection("recovering-host", 9092);
        int attempts = 0;
        pool.GetConnectionAsync("missing-host", 9092, Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Increment(ref attempts) == 1
                ? ValueTask.FromException<IKafkaConnection>(CreateDnsFailure("missing-host", 9092))
                : ValueTask.FromResult(connection));

        await using var manager = new MetadataManager(
            pool,
            ["missing-host:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                InitTimeoutMs = 0,
                BootstrapResolveTimeoutMs = 1000,
                RetryBackoffMs = 0,
                RetryBackoffMaxMs = 0
            });

        await manager.InitializeAsync();

        await Assert.That(attempts).IsEqualTo(2);
        await Assert.That(manager.Metadata.LastRefreshed).IsNotEqualTo(default(DateTimeOffset));
    }

    [Test]
    public async Task InitializeAsync_BootstrapDnsDeadlineExpires_ThrowsDedicatedException()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync("missing-host", 9092, Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException<IKafkaConnection>(CreateDnsFailure("missing-host", 9092)));

        await using var manager = new MetadataManager(
            pool,
            ["missing-host:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                BootstrapResolveTimeoutMs = 0,
                RetryBackoffMs = 0,
                RetryBackoffMaxMs = 0
            });

        BootstrapResolutionException? exception = await Assert.That(() => manager.InitializeAsync().AsTask())
            .Throws<BootstrapResolutionException>();

        await Assert.That(exception!.IsRetriable).IsFalse();
        await Assert.That(exception.Timeout).IsEqualTo(TimeSpan.Zero);
        await Assert.That(exception.UnresolvedBootstrapServers).IsEquivalentTo(["missing-host:9092"]);
        await Assert.That(exception.InnerException).IsTypeOf<DnsResolutionException>();
    }

    [Test]
    public async Task InitializeAsync_FirstBootstrapDnsAttempt_RespectsDedicatedDeadline(
        CancellationToken cancellationToken)
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync("slow-host", 9092, Arg.Any<CancellationToken>())
            .Returns(call => WaitForDnsCancellationAsync(
                "slow-host",
                9092,
                call.Arg<CancellationToken>()));

        await using var manager = new MetadataManager(
            pool,
            ["slow-host:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                // Far beyond any scheduling delay: only the dedicated 20 ms deadline can end the
                // attempt with a BootstrapResolutionException, so the outcome proves which fired.
                InitTimeoutMs = 60_000,
                BootstrapResolveTimeoutMs = 20,
                RetryBackoffMs = 0,
                RetryBackoffMaxMs = 0
            });

        BootstrapResolutionException? exception = await Assert.That(() => manager.InitializeAsync(cancellationToken).AsTask())
            .Throws<BootstrapResolutionException>();

        await Assert.That(exception!.Timeout).IsEqualTo(TimeSpan.FromMilliseconds(20));
        await Assert.That(exception.UnresolvedBootstrapServers).IsEquivalentTo(["slow-host:9092"]);
    }

    [Test]
    public async Task InitializeAsync_AfterBootstrapDeadlineFailure_GetsFreshDeadline()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = CreateSuccessfulMetadataConnection("recovering-host", 9092);
        int resolve = 0;
        pool.GetConnectionAsync("recovering-host", 9092, Arg.Any<CancellationToken>())
            .Returns(call => Volatile.Read(ref resolve) != 0
                ? YieldSuccessfulConnectionAsync(connection, call.Arg<CancellationToken>())
                : ValueTask.FromException<IKafkaConnection>(CreateDnsFailure("recovering-host", 9092)));

        await using var manager = new MetadataManager(
            pool,
            ["recovering-host:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                BootstrapResolveTimeoutMs = 100,
                RetryBackoffMs = 100,
                RetryBackoffMaxMs = 100
            });

        await Assert.That(() => manager.InitializeAsync().AsTask())
            .Throws<BootstrapResolutionException>();

        Volatile.Write(ref resolve, 1);
        await manager.InitializeAsync();

        await Assert.That(manager.Metadata.LastRefreshed).IsNotEqualTo(default(DateTimeOffset));
    }

    [Test]
    public async Task InitializeAsync_AfterConnectionPhase_DnsFailureUsesMetadataRetryPolicy()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        int attempts = 0;
        pool.GetConnectionAsync("intermittent-host", 9092, Arg.Any<CancellationToken>())
            .Returns(call => Interlocked.Increment(ref attempts) == 1
                ? WaitForCancellationAsync(call.Arg<CancellationToken>())
                : ValueTask.FromException<IKafkaConnection>(CreateDnsFailure("intermittent-host", 9092)));

        await using var manager = new MetadataManager(
            pool,
            ["intermittent-host:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                InitTimeoutMs = 1000,
                MaxInitRetries = 1,
                BootstrapResolveTimeoutMs = 10,
                RetryBackoffMs = 0,
                RetryBackoffMaxMs = 0
            });

        await Assert.That(() => manager.InitializeAsync().AsTask())
            .Throws<InvalidOperationException>();
        await Assert.That(attempts).IsEqualTo(2);
    }

    [Test]
    public async Task InitializeAsync_OneResolvableBootstrapHost_Succeeds()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = CreateSuccessfulMetadataConnection("available-host", 9093);
        pool.GetConnectionAsync("missing-host", 9092, Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException<IKafkaConnection>(CreateDnsFailure("missing-host", 9092)));
        pool.GetConnectionAsync("available-host", 9093, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IKafkaConnection>(connection));

        await using var manager = new MetadataManager(
            pool,
            ["missing-host:9092", "available-host:9093"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                BootstrapResolveTimeoutMs = 0
            });

        await manager.InitializeAsync();

        await Assert.That(manager.Metadata.LastRefreshed).IsNotEqualTo(default(DateTimeOffset));
    }

    [Test]
    [Timeout(10_000)]
    public async Task InitializeAsync_ZeroBootstrapResolveTimeout_WaitsForSlowAsynchronousResolution(
        CancellationToken cancellationToken)
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = CreateSuccessfulMetadataConnection("slow-host", 9092);
        pool.GetConnectionAsync("slow-host", 9092, Arg.Any<CancellationToken>())
            .Returns(call => ResolveSlowlyAsync(call.Arg<CancellationToken>()));

        await using var manager = new MetadataManager(
            pool,
            ["slow-host:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                BootstrapResolveTimeoutMs = 0,
                RetryBackoffMs = 0,
                RetryBackoffMaxMs = 0
            });

        await manager.InitializeAsync(cancellationToken);

        await Assert.That(manager.Metadata.LastRefreshed).IsNotEqualTo(default(DateTimeOffset));

        async ValueTask<IKafkaConnection> ResolveSlowlyAsync(CancellationToken token)
        {
            // Far longer than the 1 ms probe zero once meant: zero has no artificial deadline.
            // A cancelled lookup fails as DNS, which would make initialization fatal.
            try
            {
                await Task.Delay(200, token);
            }
            catch (OperationCanceledException ex)
            {
                throw new DnsResolutionException("slow-host", 9092, ex);
            }

            return connection;
        }
    }

    [Test]
    public async Task InitializeAsync_BootstrapDnsRetry_CancellationStopsPromptly()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pool.GetConnectionAsync("missing-host", 9092, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                attempted.TrySetResult();
                return ValueTask.FromException<IKafkaConnection>(CreateDnsFailure("missing-host", 9092));
            });

        await using var manager = new MetadataManager(
            pool,
            ["missing-host:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                BootstrapResolveTimeoutMs = 120000,
                RetryBackoffMs = 1000,
                RetryBackoffMaxMs = 1000
            });
        using var cts = new CancellationTokenSource();
        Task initialization = manager.InitializeAsync(cts.Token).AsTask();
        await attempted.Task;

        cts.Cancel();

        await Assert.That(initialization).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task InitializeAsync_BootstrapDnsRetry_DisposalStopsPromptly(CancellationToken cancellationToken)
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pool.GetConnectionAsync("missing-host", 9092, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                attempted.TrySetResult();
                return ValueTask.FromException<IKafkaConnection>(CreateDnsFailure("missing-host", 9092));
            });

        var manager = new MetadataManager(
            pool,
            ["missing-host:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                BootstrapResolveTimeoutMs = 120000,
                RetryBackoffMs = 1000,
                RetryBackoffMaxMs = 1000
            });
        Task initialization = manager.InitializeAsync(CancellationToken.None).AsTask();
        await attempted.Task.WaitAsync(cancellationToken);

        await manager.DisposeAsync().AsTask().WaitAsync(cancellationToken);

        await Assert.That(initialization).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task InitializeAsync_SixthBootstrapFailure_LogsWarning()
    {
        IConnectionPool pool = CreateFailingConnectionPool();
        var logger = new CapturingLogger<MetadataManager>();
        await using var manager = new MetadataManager(
            pool,
            ["localhost:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                MaxInitRetries = 6,
                RetryBackoffMs = 0,
                RetryBackoffMaxMs = 0
            },
            logger);

        Func<Task> act = () => manager.InitializeAsync().AsTask();
        await Assert.That(act).Throws<InvalidOperationException>();

        for (int attempt = 1; attempt <= 5; attempt++)
        {
            string expectedMessage = $"attempt {attempt} failed";
            await Assert.That(logger.Entries.Any(entry =>
                entry.Level == LogLevel.Debug &&
                entry.Message.Contains(expectedMessage, StringComparison.Ordinal))).IsTrue();
        }

        await Assert.That(logger.Entries.Any(entry =>
            entry.Level == LogLevel.Warning &&
            entry.Message.Contains("attempt 6 failed", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task FirstBootstrapOutage_RemainsDebugRegardlessOfAttemptCounter()
    {
        var logger = new CapturingLogger<MetadataManager>();
        await using var manager = new MetadataManager(
            CreateFailingConnectionPool(),
            ["localhost:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                MetadataRecoveryStrategy = MetadataRecoveryStrategy.Rebootstrap
            },
            logger);
        SetInstanceField(manager, "_initializationAttempt", 6);

        bool rebootstrapped = await manager.TryRebootstrapAsync(null, CancellationToken.None);

        await Assert.That(rebootstrapped).IsFalse();
        await Assert.That(logger.Entries.Any(entry =>
            entry.Level == LogLevel.Debug &&
            entry.Message.Contains("All known brokers are unavailable", StringComparison.Ordinal))).IsTrue();
        await Assert.That(logger.Entries.Any(entry =>
            entry.Level == LogLevel.Warning &&
            entry.Message.Contains("All known brokers are unavailable", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task RefreshMetadataAsync_AfterSuccessfulRefreshFailure_LogsWarning()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        bool failConnections = false;
        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(_ => failConnections
                ? ValueTask.FromException<IKafkaConnection>(new SocketException())
                : new ValueTask<IKafkaConnection>(connection));
        connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                Arg.Any<ApiVersionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<ApiVersionsResponse>(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys =
                [
                    new ApiVersion(
                        ApiKey.Metadata,
                        MetadataRequest.LowestSupportedVersion,
                        MetadataRequest.HighestSupportedVersion)
                ]
            }));
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<MetadataResponse>(CreateMetadataResponse((1, "localhost", 9092))));
        var logger = new CapturingLogger<MetadataManager>();
        await using var manager = new MetadataManager(
            pool,
            ["localhost:9092"],
            new MetadataOptions { EnableBackgroundRefresh = false },
            logger);
        await manager.InitializeAsync();
        failConnections = true;

        Func<Task> act = () => manager.RefreshMetadataAsync().AsTask();
        await Assert.That(act).Throws<InvalidOperationException>();

        await Assert.That(logger.Entries.Any(entry =>
            entry.Level == LogLevel.Warning &&
            entry.Message.Contains("Failed to refresh metadata", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task RefreshMetadataAsync_OneEndpointFailsAndAnotherAnswers_LogsDebugOnly()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        bool failFirstBroker = false;
        pool.GetConnectionAsync("localhost", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(connection));
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => failFirstBroker && call.ArgAt<int>(0) == 1
                ? ValueTask.FromException<IKafkaConnection>(new SocketException((int)SocketError.ConnectionReset))
                : new ValueTask<IKafkaConnection>(connection));
        connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                Arg.Any<ApiVersionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<ApiVersionsResponse>(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys =
                [
                    new ApiVersion(
                        ApiKey.Metadata,
                        MetadataRequest.LowestSupportedVersion,
                        MetadataRequest.HighestSupportedVersion)
                ]
            }));
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<MetadataResponse>(
                CreateMetadataResponse((1, "localhost", 9092), (2, "localhost", 9093))));
        var logger = new CapturingLogger<MetadataManager>();
        await using var manager = new MetadataManager(
            pool,
            ["localhost:9092"],
            new MetadataOptions { EnableBackgroundRefresh = false },
            logger);
        await manager.InitializeAsync();
        failFirstBroker = true;

        await manager.RefreshMetadataAsync();

        await Assert.That(logger.Entries.Any(entry =>
            entry.Level == LogLevel.Debug &&
            entry.Message.Contains("Failed to refresh metadata from localhost:9092", StringComparison.Ordinal))).IsTrue();
        await Assert.That(logger.Entries.Any(entry =>
            entry.Level >= LogLevel.Warning &&
            entry.Message.Contains("Failed to refresh metadata", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task InitializeAsync_DisposeDuringRefresh_DoesNotStartBackgroundRefresh()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource<MetadataResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(connection));

        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                refreshStarted.TrySetResult();
                return new ValueTask<MetadataResponse>(releaseRefresh.Task);
            });

        var manager = new MetadataManager(
            pool,
            ["localhost:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = true,
                MetadataRefreshInterval = TimeSpan.FromHours(1)
            });
        SetMetadataApiVersion(manager);

        Task initializeTask = manager.InitializeAsync().AsTask();
        await refreshStarted.Task;

        Task disposeTask = manager.DisposeAsync().AsTask();
        releaseRefresh.SetResult(CreateMetadataResponse((1, "broker1", 9092)));

        Func<Task> act = () => initializeTask;
        await Assert.That(act).Throws<ObjectDisposedException>();

        await disposeTask;
        object? backgroundRefreshTask = GetInstanceField<Task?>(manager, "_backgroundRefreshTask");
        await Assert.That(backgroundRefreshTask).IsNull();
    }

    [Test]
    public async Task DisposeAsync_CancelsBackgroundRefreshCtsCreatedWhileInitializationDrains()
    {
        var timeout = TimeSpan.FromSeconds(15);
        var manager = new MetadataManager(
            Substitute.For<IConnectionPool>(),
            ["localhost:9092"],
            new MetadataOptions { MetadataRefreshInterval = TimeSpan.FromHours(1) });
        SemaphoreSlim initializeLock = GetInstanceField<SemaphoreSlim>(manager, "_initializeLock");
        await initializeLock.WaitAsync();
        var firstCancelObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var firstCts = new CancellationTokenSource();
        using CancellationTokenRegistration registration = firstCts.Token.Register(
            static state => ((TaskCompletionSource)state!).TrySetResult(),
            firstCancelObserved);
        SetInstanceField(manager, "_backgroundRefreshCts", firstCts);

        Task disposeTask = manager.DisposeAsync().AsTask();
        await firstCancelObserved.Task.WaitAsync(timeout);
        await Assert.That(disposeTask.IsCompleted).IsFalse();

        var racedCts = new CancellationTokenSource();
        SetInstanceField(manager, "_backgroundRefreshCts", racedCts);
        initializeLock.Release();

        await disposeTask.WaitAsync(timeout);

        await Assert.That(racedCts.IsCancellationRequested).IsTrue();
    }

    [Test]
    public async Task RefreshMetadataAsync_ObjectDisposedConnection_TriesNextEndpoint()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        int firstEndpointAttempts = 0;
        int secondEndpointAttempts = 0;

        pool.GetConnectionAsync("broker1", 9092, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref firstEndpointAttempts);
                return ValueTask.FromException<IKafkaConnection>(new ObjectDisposedException("KafkaConnection"));
            });

        pool.GetConnectionAsync("broker2", 9093, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref secondEndpointAttempts);
                return new ValueTask<IKafkaConnection>(connection);
            });

        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<MetadataResponse>(CreateMetadataResponse((2, "broker2", 9093))));

        await using var manager = new MetadataManager(
            pool,
            ["broker1:9092", "broker2:9093"],
            new MetadataOptions { EnableBackgroundRefresh = false });
        SetMetadataApiVersion(manager);

        await manager.RefreshMetadataAsync();

        await Assert.That(firstEndpointAttempts).IsEqualTo(1);
        await Assert.That(secondEndpointAttempts).IsEqualTo(1);
    }

    [Test]
    public async Task RefreshMetadataAsync_KnownBroker_ConnectsByNodeId()
    {
        const int BrokerId = 7;
        const string Host = "known-broker";
        const int Port = 9093;
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        pool.GetConnectionAsync(BrokerId, Arg.Any<CancellationToken>())
            .Returns(connection);
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(CreateMetadataResponse((BrokerId, Host, Port)));

        await using var manager = new MetadataManager(
            pool,
            ["bootstrap:9092"],
            new MetadataOptions { EnableBackgroundRefresh = false });
        manager.Metadata.Update(CreateMetadataResponse((BrokerId, Host, Port)));
        SetMetadataApiVersion(manager);

        await manager.RefreshMetadataAsync();

        await pool.Received(1).GetConnectionAsync(BrokerId, Arg.Any<CancellationToken>());
        await pool.DidNotReceive().GetConnectionAsync(Host, Port, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RefreshMetadataAsync_CallerCancellation_PreservesOperationCanceledException()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        using var cts = new CancellationTokenSource();
        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                cts.Cancel();
                return ValueTask.FromException<IKafkaConnection>(
                    new OperationCanceledException(call.Arg<CancellationToken>()));
            });

        await using var manager = new MetadataManager(
            pool,
            ["localhost:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                MetadataRecoveryStrategy = MetadataRecoveryStrategy.None
            });

        await Assert.That(async () => await manager.RefreshMetadataAsync(cts.Token))
            .Throws<OperationCanceledException>();
    }

    [Test]
    public async Task RefreshMetadataAsync_BootstrapDnsFailure_ThrowsPublicException()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync("missing-host", 9092, Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException<IKafkaConnection>(CreateDnsFailure("missing-host", 9092)));

        await using var manager = new MetadataManager(
            pool,
            ["missing-host:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                BootstrapResolveTimeoutMs = 1000
            });

        BootstrapResolutionException? exception = await Assert.That(() => manager.RefreshMetadataAsync().AsTask())
            .Throws<BootstrapResolutionException>();

        await Assert.That(exception!.UnresolvedBootstrapServers)
            .IsEquivalentTo(["missing-host:9092"]);
        await Assert.That(exception.InnerException).IsTypeOf<DnsResolutionException>();
    }

    [Test]
    public async Task BackgroundRefreshLoop_ObjectDisposedConnection_DoesNotResetInitialized()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        using var cts = new CancellationTokenSource();

        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                cts.Cancel();
                return ValueTask.FromException<IKafkaConnection>(new ObjectDisposedException("KafkaConnection"));
            });

        var manager = new MetadataManager(
            pool,
            ["localhost:9092"],
            new MetadataOptions { MetadataRefreshInterval = TimeSpan.FromMilliseconds(1) });
        SetMetadataApiVersion(manager);
        SetInstanceField(manager, "_initialized", true);

        Task loop = InvokeBackgroundRefreshLoop(manager, cts.Token);
        await loop;

        await Assert.That(GetInstanceField<bool>(manager, "_initialized")).IsTrue();
        await manager.DisposeAsync();
    }

    [Test]
    public async Task ObjectDisposedException_IsFatalMetadataErrorOnlyWhenManagerDisposed()
    {
        MetadataManager manager = CreateTestManager();
        await Assert.That(IsFatalMetadataError(manager, new ObjectDisposedException("KafkaConnection"))).IsFalse();

        await manager.DisposeAsync();

        await Assert.That(IsFatalMetadataError(manager, new ObjectDisposedException(nameof(MetadataManager)))).IsTrue();
    }

    [Test]
    public async Task BackgroundRefreshLoop_FatalError_ResetsInitialized()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException<IKafkaConnection>(new AuthenticationException("auth failed")));

        var manager = new MetadataManager(
            pool,
            ["localhost:9092"],
            new MetadataOptions { MetadataRefreshInterval = TimeSpan.FromMilliseconds(1) });
        SetInstanceField(manager, "_initialized", true);

        Task loop = InvokeBackgroundRefreshLoop(manager, CancellationToken.None);
        await loop;

        await Assert.That(GetInstanceField<bool>(manager, "_initialized")).IsFalse();
        await manager.DisposeAsync();
    }

    [Test]
    public async Task StartBackgroundRefresh_CompletedTask_AllowsRestart()
    {
        var manager = new MetadataManager(
            Substitute.For<IConnectionPool>(),
            ["localhost:9092"],
            new MetadataOptions { MetadataRefreshInterval = TimeSpan.FromHours(1) });
        SetInstanceField<Task?>(manager, "_backgroundRefreshTask", Task.CompletedTask);

        InvokeStartBackgroundRefresh(manager);

        Task? backgroundTask = GetInstanceField<Task?>(manager, "_backgroundRefreshTask");
        await Assert.That((object?)backgroundTask).IsNotNull();
        await Assert.That(backgroundTask!.IsCompleted).IsFalse();
        await manager.DisposeAsync();
    }

    private static void SetMetadataApiVersion(MetadataManager metadataManager)
    {
        FieldInfo field = typeof(MetadataManager)
            .GetField("_metadataApiVersion", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_metadataApiVersion field not found");

        field.SetValue(metadataManager, MetadataRequest.HighestSupportedVersion);
    }

    private static IConnectionPool CreateFailingConnectionPool()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException<IKafkaConnection>(new SocketException()));
        return pool;
    }

    private static AuthenticationException CreateTokenEndpointFailure()
    {
        return AuthenticationException.FromTemporaryTokenEndpointFailure(
            "OAuth token request failed with status ServiceUnavailable: ");
    }

    private static DnsResolutionException CreateDnsFailure(string host, int port)
    {
        return new(host, port, new SocketException((int)SocketError.HostNotFound));
    }

    private static async ValueTask<IKafkaConnection> WaitForDnsCancellationAsync(
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The DNS deadline did not cancel the lookup.");
        }
        catch (OperationCanceledException ex)
        {
            throw new DnsResolutionException(host, port, ex);
        }
    }

    private static async ValueTask<IKafkaConnection> YieldSuccessfulConnectionAsync(
        IKafkaConnection connection,
        CancellationToken cancellationToken)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        return connection;
    }

    private static async ValueTask<IKafkaConnection> WaitForCancellationAsync(
        CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        throw new InvalidOperationException("The bootstrap deadline did not cancel the connection attempt.");
    }

    private static IKafkaConnection CreateSuccessfulMetadataConnection(string host, int port)
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                Arg.Any<ApiVersionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys =
                [
                    new ApiVersion(
                        ApiKey.Metadata,
                        MetadataRequest.LowestSupportedVersion,
                        MetadataRequest.HighestSupportedVersion)
                ]
            }));
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CreateMetadataResponse((1, host, port))));
        return connection;
    }

    private static bool IsFatalMetadataError(MetadataManager metadataManager, Exception exception)
    {
        MethodInfo method = typeof(MetadataManager)
            .GetMethod("IsFatalMetadataError", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("IsFatalMetadataError method not found");

        return (bool)method.Invoke(metadataManager, [exception])!;
    }

    private static Task InvokeBackgroundRefreshLoop(MetadataManager metadataManager, CancellationToken cancellationToken)
    {
        MethodInfo method = typeof(MetadataManager)
            .GetMethod("BackgroundRefreshLoopAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("BackgroundRefreshLoopAsync method not found");

        return (Task)method.Invoke(metadataManager, [cancellationToken])!;
    }

    private static void InvokeStartBackgroundRefresh(MetadataManager metadataManager)
    {
        MethodInfo method = typeof(MetadataManager)
            .GetMethod("StartBackgroundRefresh", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("StartBackgroundRefresh method not found");

        method.Invoke(metadataManager, null);
    }

    private static T GetInstanceField<T>(object instance, string name)
    {
        FieldInfo field = instance.GetType()
            .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{name} field not found");

        return (T)field.GetValue(instance)!;
    }

    private static void SetInstanceField<T>(object instance, string name, T value)
    {
        FieldInfo field = instance.GetType()
            .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{name} field not found");

        field.SetValue(instance, value);
    }

    private sealed class LeaseTrackingConnection : IKafkaConnection, IRetirableKafkaConnection
    {
        private int _leaseCount;

        public int BrokerId => -1;
        public string Host => "localhost";
        public int Port => 9092;
        public bool IsConnected => true;
        public bool AllRequestsLeased
        {
            get; private set;
        } = true;
        public int LeaseCount => Volatile.Read(ref _leaseCount);
        int IRetirableKafkaConnection.ActiveOperationCount => 0;

        public ValueTask<TResponse> SendAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            AllRequestsLeased &= LeaseCount == 1;
            object response = request switch
            {
                ApiVersionsRequest => new ApiVersionsResponse
                {
                    ErrorCode = ErrorCode.None,
                    ApiKeys =
                    [
                        new ApiVersion(
                            ApiKey.Metadata,
                            MetadataRequest.LowestSupportedVersion,
                            MetadataRequest.HighestSupportedVersion)
                    ]
                },
                MetadataRequest => CreateMetadataResponse((1, "localhost", 9092)),
                _ => throw new NotSupportedException()
            };

            return ValueTask.FromResult((TResponse)response);
        }

        public ValueTask ConnectAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask SendFireAndForgetAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            return ValueTask.FromException(new NotSupportedException());
        }

        public ValueTask SendFireAndForgetWithCallerTimeoutAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            return ValueTask.FromException(new NotSupportedException());
        }

        public Task<TResponse> SendPipelinedAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            return Task.FromException<TResponse>(new NotSupportedException());
        }

        public Task<TResponse> SendPipelinedWithCallerTimeoutAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            return Task.FromException<TResponse>(new NotSupportedException());
        }

        bool IRetirableKafkaConnection.TryAcquireLease()
        {
            Interlocked.Increment(ref _leaseCount);
            return true;
        }

        void IRetirableKafkaConnection.ReleaseLease()
        {
            Interlocked.Decrement(ref _leaseCount);
        }
        void IRetirableKafkaConnection.BeginRetirement()
        {
        }
        void IRetirableKafkaConnection.CompleteRetirement()
        {
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly object _gate = new();
        private readonly List<LogEntry> _entries = [];

        public IReadOnlyList<LogEntry> Entries
        {
            get
            {
                lock (_gate)
                {
                    return _entries.ToArray();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_gate)
            {
                _entries.Add(new LogEntry(logLevel, formatter(state, exception)));
            }
        }
    }

    private sealed record LogEntry(LogLevel Level, string Message);

    // A broker that accepts TCP and then says nothing (a hung JVM, a black-holed route) costs a
    // full connection setup timeout per attempt. The refresh must not pay that on every pass
    // when another broker is known to answer: the endpoint that answered last goes first.
    [Test]
    public async Task RefreshMetadataAsync_SilentFirstBroker_LaterRefreshesGoStraightToTheBrokerThatAnswered(
        CancellationToken cancellationToken)
    {
        var setupTimeout = TimeSpan.FromMilliseconds(600);
        int silentAttempts = 0;
        IKafkaConnection healthy = Substitute.For<IKafkaConnection>();
        healthy.IsConnected.Returns(true);
        healthy.BrokerId.Returns(1);
        healthy.Host.Returns("broker-1");
        healthy.Port.Returns(9093);
        healthy.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                Arg.Any<ApiVersionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys =
                [
                    new ApiVersion(
                        ApiKey.Metadata,
                        MetadataRequest.LowestSupportedVersion,
                        MetadataRequest.HighestSupportedVersion)
                ]
            });
        healthy.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => CreateMetadataResponse((0, "broker-0", 9092), (1, "broker-1", 9093)));
        await using var pool = new ConnectionPool(
            "metadata-silent-broker-test",
            new ConnectionOptions
            {
                ConnectionTimeout = setupTimeout,
                ConnectionTimeoutMax = setupTimeout,
                ReconnectBackoff = TimeSpan.Zero,
                ReconnectBackoffMax = TimeSpan.Zero
            },
            connectionsPerBroker: 1,
            connectionFactory: async (_, host, _, _, ct) =>
            {
                if (host == "broker-1")
                {
                    return healthy;
                }

                Interlocked.Increment(ref silentAttempts);
                await Task.Delay(Timeout.Infinite, ct);
                throw new InvalidOperationException("unreachable");
            });
        await using var manager = new MetadataManager(
            pool,
            ["broker-0:9092", "broker-1:9093"],
            new MetadataOptions { EnableBackgroundRefresh = false });

        // The first refresh cannot know broker 0 is silent; it pays one setup timeout.
        await manager.InitializeAsync(cancellationToken);
        int attemptsAfterInitialize = Volatile.Read(ref silentAttempts);

        for (int i = 0; i < 3; i++)
        {
            await manager.RefreshMetadataAsync(cancellationToken);
        }

        // No new attempt on the silent broker means no refresh paid its setup timeout.
        await Assert.That(attemptsAfterInitialize).IsEqualTo(1);
        await Assert.That(Volatile.Read(ref silentAttempts)).IsEqualTo(attemptsAfterInitialize);
    }

    // A rebootstrap that succeeds through another endpoint must move the preference there.
    // Otherwise the endpoint that asked for the rebootstrap stays first, and every later
    // refresh asks it again and triggers another rebootstrap.
    [Test]
    public async Task RefreshMetadataAsync_AfterRebootstrapThroughAnotherBroker_LaterRefreshesStartThere(
        CancellationToken cancellationToken)
    {
        int misroutedBrokerRequests = 0;
        bool brokerZeroMisrouted = false;
        IKafkaConnection brokerZero = CreateRespondingConnection(0, "10.0.0.1", 9092, () =>
        {
            Interlocked.Increment(ref misroutedBrokerRequests);
            return Volatile.Read(ref brokerZeroMisrouted)
                ? new MetadataResponse
                {
                    ErrorCode = ErrorCode.RebootstrapRequired,
                    Brokers = [],
                    Topics = []
                }
                : CreateMetadataResponse((0, "10.0.0.1", 9092), (1, "10.0.0.2", 9093));
        });
        IKafkaConnection brokerOne = CreateRespondingConnection(1, "10.0.0.2", 9093,
            () => CreateMetadataResponse((0, "10.0.0.1", 9092), (1, "10.0.0.2", 9093)));
        await using var pool = new ConnectionPool(
            "metadata-rebootstrap-preference-test",
            new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: (_, host, _, _, _) =>
                ValueTask.FromResult(host == "10.0.0.1" ? brokerZero : brokerOne));
        await using var manager = new MetadataManager(
            pool,
            ["10.0.0.1:9092", "10.0.0.2:9093"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                MetadataRecoveryStrategy = MetadataRecoveryStrategy.Rebootstrap
            });

        await manager.InitializeAsync(cancellationToken);
        Volatile.Write(ref brokerZeroMisrouted, true);

        // Broker 0 answered last, so it is asked first; it requests a rebootstrap, which it
        // refuses again, and broker 1 completes the rebootstrap.
        await manager.RefreshMetadataAsync(cancellationToken);
        int requestsAfterRebootstrap = Volatile.Read(ref misroutedBrokerRequests);

        await manager.RefreshMetadataAsync(cancellationToken);

        await Assert.That(Volatile.Read(ref misroutedBrokerRequests)).IsEqualTo(requestsAfterRebootstrap);
    }

    // In a misroute every endpoint can answer REBOOTSTRAP_REQUIRED. Each immediate rebootstrap
    // re-resolves and re-dials the whole bootstrap list, so one refresh runs it at most once
    // instead of once per rejecting endpoint. A trigger of 0 ms means the first failed refresh
    // starts an already-expired timer, which must not add a second rebootstrap to the next one.
    [Test]
    [Timeout(30_000)]
    [Arguments(300_000)]
    [Arguments(0)]
    public async Task RefreshMetadataAsync_EveryEndpointRequiresRebootstrap_RebootstrapsOncePerRefresh(
        int rebootstrapTriggerMs,
        CancellationToken cancellationToken)
    {
        bool misrouted = false;

        MetadataResponse Respond()
        {
            return Volatile.Read(ref misrouted)
                ? new MetadataResponse { ErrorCode = ErrorCode.RebootstrapRequired, Brokers = [], Topics = [] }
                : CreateMetadataResponse((0, "broker-0", 9092), (1, "broker-1", 9093));
        }

        IKafkaConnection bootstrap = CreateRespondingConnection(-1, "kafka.example", 9092, Respond);
        IKafkaConnection brokerZero = CreateRespondingConnection(0, "broker-0", 9092, Respond);
        IKafkaConnection brokerOne = CreateRespondingConnection(1, "broker-1", 9093, Respond);
        IKafkaConnection resolvedAddress = CreateRespondingConnection(-1, "10.0.0.1", 9092, Respond);
        await using var pool = new ConnectionPool(
            "metadata-rebootstrap-once-test",
            new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: (_, host, _, _, _) => ValueTask.FromResult(host switch
            {
                "kafka.example" => bootstrap,
                "broker-0" => brokerZero,
                "broker-1" => brokerOne,
                _ => resolvedAddress
            }));
        var dnsLookup = new CountingDnsLookup(IPAddress.Parse("10.0.0.1"));
        await using var manager = new MetadataManager(
            pool,
            ["kafka.example:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                MetadataRecoveryStrategy = MetadataRecoveryStrategy.Rebootstrap,
                MetadataRecoveryRebootstrapTriggerMs = rebootstrapTriggerMs,
                DnsResolver = new ClientDnsEndpointResolver(dnsLookup)
            });

        await manager.InitializeAsync(cancellationToken);
        Volatile.Write(ref misrouted, true);

        for (int refresh = 0; refresh < 2; refresh++)
        {
            int lookupsBeforeRefresh = dnsLookup.Lookups;

            await Assert.That(async () => await manager.RefreshMetadataAsync(cancellationToken))
                .Throws<MetadataRefreshFailedException>();

            await Assert.That(dnsLookup.Lookups - lookupsBeforeRefresh).IsEqualTo(1);
        }
    }

    // A shared client's consumer pool opens broker connections only, so it never hears a
    // bootstrap handshake. It must still learn the ApiVersions version the cluster reported:
    // a server that drops the connection on v5 never answers UNSUPPORTED_VERSION.
    [Test]
    public async Task RefreshMetadataAsync_SharesApiVersionsHintWithAdditionalPool(
        CancellationToken cancellationToken)
    {
        IKafkaConnection bootstrap = CreateRespondingConnection(-1, "kafka.example", 9092,
            () => CreateMetadataResponse((0, "broker-0", 9092)));
        await using var primaryPool = new ConnectionPool(
            "metadata-shared-hint-test",
            new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) => ValueTask.FromResult(bootstrap));
        await using var additionalPool = new ConnectionPool();
        await using var manager = new MetadataManager(
            primaryPool,
            ["kafka.example:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                MetadataRecoveryStrategy = MetadataRecoveryStrategy.Rebootstrap,
                MetadataClusterCheckEnabled = true
            });
        manager.SetAdditionalBrokerRegistrationTarget(additionalPool);

        // Substitute connections do not record their handshake, so record the bootstrap's report.
        GetClusterIdentity(primaryPool).RecordApiVersionsMaxVersion(-1, 3);

        await manager.InitializeAsync(cancellationToken);

        bool shared = GetClusterIdentity(additionalPool).TryGetApiVersionsMaxVersion(0, out short maxVersion);
        await Assert.That(shared).IsTrue();
        await Assert.That(maxVersion).IsEqualTo((short)3);
    }

    private static MetadataClusterIdentity GetClusterIdentity(ConnectionPool pool)
    {
        return (MetadataClusterIdentity)typeof(ConnectionPool)
            .GetField("_metadataClusterIdentity", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(pool)!;
    }

    // With a hostname bootstrap server, a rebootstrap connects to the addresses it resolves to.
    // The refresh endpoint list holds only broker and bootstrap hosts, so the preference must
    // name the bootstrap server the answering address came from, not the address itself.
    [Test]
    public async Task RefreshMetadataAsync_AfterRebootstrapThroughAResolvedAddress_LaterRefreshesStartAtTheBootstrapServer(
        CancellationToken cancellationToken)
    {
        const int Initializing = 0, BootstrapUnavailable = 1, BrokerZeroMisrouted = 2;
        int phase = Initializing;
        int brokerZeroRequests = 0;

        MetadataResponse ClusterMetadata()
        {
            return CreateMetadataResponse((0, "broker-0", 9092), (1, "broker-1", 9093));
        }

        IKafkaConnection bootstrap = CreateRespondingConnection(-1, "kafka.example", 9092, () =>
            Volatile.Read(ref phase) == BootstrapUnavailable
                ? throw new SocketException((int)SocketError.ConnectionReset)
                : ClusterMetadata());
        IKafkaConnection brokerZero = CreateRespondingConnection(0, "broker-0", 9092, () =>
        {
            Interlocked.Increment(ref brokerZeroRequests);
            return Volatile.Read(ref phase) == BrokerZeroMisrouted
                ? new MetadataResponse { ErrorCode = ErrorCode.RebootstrapRequired, Brokers = [], Topics = [] }
                : ClusterMetadata();
        });
        IKafkaConnection brokerOne = CreateRespondingConnection(1, "broker-1", 9093,
            () => throw new SocketException((int)SocketError.ConnectionRefused));
        IKafkaConnection firstAddress = CreateRespondingConnection(-1, "10.0.0.1", 9092,
            () => throw new SocketException((int)SocketError.ConnectionRefused));
        IKafkaConnection secondAddress = CreateRespondingConnection(-1, "10.0.0.2", 9092, ClusterMetadata);
        await using var pool = new ConnectionPool(
            "metadata-rebootstrap-resolved-address-test",
            new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: (_, host, _, _, _) => ValueTask.FromResult(host switch
            {
                "kafka.example" => bootstrap,
                "broker-0" => brokerZero,
                "broker-1" => brokerOne,
                "10.0.0.1" => firstAddress,
                _ => secondAddress
            }));
        await using var manager = new MetadataManager(
            pool,
            ["kafka.example:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                MetadataRecoveryStrategy = MetadataRecoveryStrategy.Rebootstrap,
                DnsResolver = new ClientDnsEndpointResolver(
                    new FixedDnsLookup(IPAddress.Parse("10.0.0.1"), IPAddress.Parse("10.0.0.2")))
            });

        await manager.InitializeAsync(cancellationToken);

        // The bootstrap server drops out for one refresh, so broker 0 answers and becomes preferred.
        Volatile.Write(ref phase, BootstrapUnavailable);
        await manager.RefreshMetadataAsync(cancellationToken);

        // Broker 0 now asks for a rebootstrap and refuses it again; the second resolved address
        // of the bootstrap server completes it.
        Volatile.Write(ref phase, BrokerZeroMisrouted);
        await manager.RefreshMetadataAsync(cancellationToken);
        int requestsAfterRebootstrap = Volatile.Read(ref brokerZeroRequests);

        await manager.RefreshMetadataAsync(cancellationToken);

        await Assert.That(Volatile.Read(ref brokerZeroRequests)).IsEqualTo(requestsAfterRebootstrap);
    }

    // A resolved address that accepts TCP but fails the Kafka handshake is first in DNS order.
    // Rebootstrap must still reach the second address, through the bootstrap hostname so TLS
    // keeps validating that name, and the next connection must start at the answering address.
    [Test]
    public async Task TryRebootstrapImmediateAsync_ThroughASecondResolvedAddress_MakesItTheBootstrapServersDnsPreference(
        CancellationToken cancellationToken)
    {
        MetadataResponse ClusterMetadata()
        {
            return CreateMetadataResponse((0, "broker-0", 9092));
        }

        IKafkaConnection secondAddress = CreateRespondingConnection(-1, "kafka.example", 9092, ClusterMetadata);
        var resolver = new ClientDnsEndpointResolver(
            new FixedDnsLookup(IPAddress.Parse("10.0.0.1"), IPAddress.Parse("10.0.0.2")));
        var connectedHosts = new List<string>();
        await using var pool = new ConnectionPool(
            "metadata-rebootstrap-dns-preference-test",
            new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: async (_, host, port, _, token) =>
            {
                lock (connectedHosts)
                {
                    connectedHosts.Add(host);
                }

                // Mirror KafkaConnection: connect to the first address in DNS order and make it
                // the preference once TCP is accepted, then run the handshake against it.
                IReadOnlyList<ClientDnsEndpoint> endpoints = await resolver.ResolveAsync(host, port, ClientDnsLookup.UseAllDnsIps, token);
                IPAddress address = endpoints[0].Address;
                resolver.MarkSuccessful(host, port, ClientDnsLookup.UseAllDnsIps, address);
                if (address.Equals(IPAddress.Parse("10.0.0.1")))
                {
                    throw new SocketException((int)SocketError.ConnectionReset);
                }

                return secondAddress;
            });
        await using var manager = new MetadataManager(
            pool,
            ["kafka.example:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                MetadataRecoveryStrategy = MetadataRecoveryStrategy.Rebootstrap,
                DnsResolver = resolver
            });

        bool rebootstrapped = await manager.TryRebootstrapImmediateAsync(lookup: null, cancellationToken);

        IReadOnlyList<ClientDnsEndpoint> preferred = await resolver.ResolveAsync(
            "kafka.example", 9092, ClientDnsLookup.UseAllDnsIps, cancellationToken);
        await Assert.That(rebootstrapped).IsTrue();
        await Assert.That(connectedHosts).IsEquivalentTo(["kafka.example", "kafka.example"]);
        await Assert.That(preferred[0].Address.ToString()).IsEqualTo("10.0.0.2");
    }

    // Round-robin DNS returns another order to the connection's own lookup than to rebootstrap's.
    // Each resolved address, the first included, must lead the connection's DNS order, so a
    // healthy first address is still tried when the connection's lookup puts a broken one first.
    [Test]
    public async Task TryRebootstrapImmediateAsync_RoundRobinDnsReordersAddresses_StillTriesTheFirstResolvedAddress(
        CancellationToken cancellationToken)
    {
        MetadataResponse ClusterMetadata()
        {
            return CreateMetadataResponse((0, "broker-0", 9092));
        }

        IKafkaConnection healthy = CreateRespondingConnection(-1, "kafka.example", 9092, ClusterMetadata);
        var resolver = new ClientDnsEndpointResolver(
            new RotatingDnsLookup(IPAddress.Parse("10.0.0.1"), IPAddress.Parse("10.0.0.2")));
        var connectedAddresses = new List<string>();
        await using var pool = new ConnectionPool(
            "metadata-rebootstrap-round-robin-dns-test",
            new ConnectionOptions(),
            connectionsPerBroker: 1,
            connectionFactory: async (_, host, port, _, token) =>
            {
                // Mirror KafkaConnection: connect to the first address in DNS order.
                IReadOnlyList<ClientDnsEndpoint> endpoints = await resolver.ResolveAsync(host, port, ClientDnsLookup.UseAllDnsIps, token);
                IPAddress address = endpoints[0].Address;
                lock (connectedAddresses)
                {
                    connectedAddresses.Add(address.ToString());
                }

                if (address.Equals(IPAddress.Parse("10.0.0.2")))
                {
                    throw new SocketException((int)SocketError.ConnectionReset);
                }

                resolver.MarkSuccessful(host, port, ClientDnsLookup.UseAllDnsIps, address);
                return healthy;
            });
        await using var manager = new MetadataManager(
            pool,
            ["kafka.example:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                MetadataRecoveryStrategy = MetadataRecoveryStrategy.Rebootstrap,
                DnsResolver = resolver
            });

        bool rebootstrapped = await manager.TryRebootstrapImmediateAsync(lookup: null, cancellationToken);

        await Assert.That(rebootstrapped).IsTrue();
        await Assert.That(connectedAddresses).Contains("10.0.0.1");
    }

    private sealed class RotatingDnsLookup(params IPAddress[] addresses) : IDnsLookup
    {
        private int _lookups;

        public ValueTask<IPAddress[]> GetHostAddressesAsync(string host, CancellationToken cancellationToken)
        {
            int offset = (Interlocked.Increment(ref _lookups) - 1) % addresses.Length;
            return ValueTask.FromResult<IPAddress[]>([.. addresses[offset..], .. addresses[..offset]]);
        }

        public async ValueTask<IPHostEntry> GetHostEntryAsync(string host, CancellationToken cancellationToken)
        {
            return new()
            {
                HostName = host,
                AddressList = await GetHostAddressesAsync(host, cancellationToken)
            };
        }
    }

    private sealed class FixedDnsLookup(params IPAddress[] addresses) : IDnsLookup
    {
        public ValueTask<IPAddress[]> GetHostAddressesAsync(string host, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(addresses);
        }

        public ValueTask<IPHostEntry> GetHostEntryAsync(string host, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(new IPHostEntry { HostName = host, AddressList = addresses });
        }
    }

    private sealed class CountingDnsLookup(params IPAddress[] addresses) : IDnsLookup
    {
        private int _lookups;

        public int Lookups => Volatile.Read(ref _lookups);

        public ValueTask<IPAddress[]> GetHostAddressesAsync(string host, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _lookups);
            return ValueTask.FromResult(addresses);
        }

        public ValueTask<IPHostEntry> GetHostEntryAsync(string host, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _lookups);
            return ValueTask.FromResult(new IPHostEntry { HostName = host, AddressList = addresses });
        }
    }

    private static IKafkaConnection CreateRespondingConnection(
        int brokerId,
        string host,
        int port,
        Func<MetadataResponse> metadataResponse)
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        connection.IsConnected.Returns(true);
        connection.BrokerId.Returns(brokerId);
        connection.Host.Returns(host);
        connection.Port.Returns(port);
        connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                Arg.Any<ApiVersionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys =
                [
                    new ApiVersion(
                        ApiKey.Metadata,
                        MetadataRequest.LowestSupportedVersion,
                        MetadataRequest.HighestSupportedVersion)
                ]
            });
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => metadataResponse());
        return connection;
    }
}
