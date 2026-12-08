using System.Collections.Concurrent;
using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using NSubstitute;

namespace Dekaf.Tests.Unit.Admin;

/// <summary>
/// WaitForTopicsAsync waits, read-only, for topics another client created (#4190).
/// </summary>
public sealed class AdminClientWaitForTopicsTests
{
    private const string TopicName = "readiness-topic";

    [Test]
    public async Task WaitForTopicsAsync_TopicAppearsThenElectsLeaders_CompletesWithoutAutoCreation()
    {
        var responses = new Queue<MetadataResponse>(
        [
            CreateMetadataResponse(TopicState.Missing),
            CreateMetadataResponse(TopicState.Unknown),
            CreateMetadataResponse(TopicState.NoLeader),
        ]);
        (AdminClient admin, ConcurrentQueue<MetadataRequest> requests) = CreateAdmin(() => responses.Count > 0 ? responses.Dequeue() : CreateMetadataResponse(TopicState.Ready));

        IAdminClient client = admin;
        await client.WaitForTopicsAsync([TopicName, TopicName]);

        var topicRequests = requests.Where(request => request.Topics is { Count: > 0 }).ToList();
        await Assert.That(topicRequests.Count).IsGreaterThanOrEqualTo(4);
        await Assert.That(topicRequests.All(request => !request.AllowAutoTopicCreation)).IsTrue();
        await Assert.That(topicRequests.All(request => request.Topics!.Count == 1)).IsTrue();
    }

    [Test]
    public async Task WaitForTopicsAsync_TopicNeverAppears_ThrowsTimeoutWithReason()
    {
        int polls = 0;
        (AdminClient admin, ConcurrentQueue<MetadataRequest> _) = CreateAdmin(
            () => CreateMetadataResponse(TopicState.Unknown),
            endsDeadline: () => ++polls == 2);

        KafkaTimeoutException? error = await Assert.ThrowsAsync<KafkaTimeoutException>(() => admin.WaitForTopicsAsync(
            [TopicName],
            new WaitForTopicsOptions { TimeoutMs = 30_000 }).AsTask().WaitAsync(TimeSpan.FromSeconds(60)));

        await Assert.That(polls).IsEqualTo(2);
        await Assert.That(error!.TimeoutKind).IsEqualTo(TimeoutKind.Api);
        await Assert.That(error.Configured).IsEqualTo(TimeSpan.FromMilliseconds(30_000));
        await Assert.That(error.InnerException).IsTypeOf<KafkaException>();
        await Assert.That(((KafkaException)error.InnerException!).ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
    }

    [Test]
    public async Task WaitForTopicsAsync_NonRetriableTopicError_ThrowsWithoutWaiting()
    {
        (AdminClient admin, ConcurrentQueue<MetadataRequest> _) = CreateAdmin(() => CreateMetadataResponse(TopicState.Unauthorized));

        KafkaException? error = await Assert.ThrowsAsync<KafkaException>(() => admin.WaitForTopicsAsync(
            [TopicName],
            new WaitForTopicsOptions { TimeoutMs = 60_000 }).AsTask());

        await Assert.That(error!.ErrorCode).IsEqualTo(ErrorCode.TopicAuthorizationFailed);
    }

    [Test]
    public async Task WaitForTopicsAsync_LaterTopicNonRetriable_ThrowsEvenWhileEarlierTopicIsMissing()
    {
        const string UnauthorizedTopic = "unauthorized-topic";
        (AdminClient admin, ConcurrentQueue<MetadataRequest> _) = CreateAdmin(() => new MetadataResponse
        {
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }],
            ClusterId = "test-cluster",
            ControllerId = 1,
            Topics =
            [
                CreateTopic(ErrorCode.UnknownTopicOrPartition, partitions: []),
                CreateTopic(ErrorCode.TopicAuthorizationFailed, partitions: [], UnauthorizedTopic)
            ]
        });

        KafkaException? error = await Assert.ThrowsAsync<KafkaException>(() => admin.WaitForTopicsAsync(
            [TopicName, UnauthorizedTopic],
            new WaitForTopicsOptions { TimeoutMs = 60_000 }).AsTask());

        await Assert.That(error!.ErrorCode).IsEqualTo(ErrorCode.TopicAuthorizationFailed);
        await Assert.That(error.Message).Contains(UnauthorizedTopic);
    }

    [Test]
    [Arguments(2)]
    [Arguments(-1)]
    public async Task WaitForTopicsAsync_RefreshReportsLeaderlessAtCachedEpoch_IsNotReady(int leaderEpoch)
    {
        // The cache saw the topic ready (leader 1, epoch 2). A later response reports partition 1
        // leaderless at the same or an unknown epoch: routing keeps the cached leader, but the
        // wait must not report the topic ready.
        bool leaderless = false;
        int leaderlessPolls = 0;
        (AdminClient admin, ConcurrentQueue<MetadataRequest> _) = CreateAdmin(
            () => leaderless
                ? CreateLeaderlessAtEpochResponse(leaderEpoch)
                : CreateMetadataResponse(TopicState.Ready),
            endsDeadline: () => leaderless && ++leaderlessPolls == 2);
        await admin.WaitForTopicsAsync([TopicName]);
        leaderless = true;

        KafkaTimeoutException? error = await Assert.ThrowsAsync<KafkaTimeoutException>(() => admin.WaitForTopicsAsync(
            [TopicName],
            new WaitForTopicsOptions { TimeoutMs = 30_000 }).AsTask().WaitAsync(TimeSpan.FromSeconds(60)));

        await Assert.That(leaderlessPolls).IsEqualTo(2);
        await Assert.That(((KafkaException)error!.InnerException!).ErrorCode).IsEqualTo(ErrorCode.LeaderNotAvailable);
        await Assert.That(error.InnerException!.Message).Contains("Partition 1");
    }

    [Test]
    public async Task WaitForTopicsAsync_EveryBrokerBrieflyUnreachable_KeepsWaiting()
    {
        int failuresLeft = 3;
        (AdminClient admin, ConcurrentQueue<MetadataRequest> requests) = CreateAdmin(() => failuresLeft-- > 0
            ? throw new IOException("Connection reset by peer")
            : CreateMetadataResponse(TopicState.Ready));

        await admin.WaitForTopicsAsync([TopicName], new WaitForTopicsOptions { TimeoutMs = 60_000 });

        await Assert.That(requests.Count).IsGreaterThanOrEqualTo(4);
    }

    [Test]
    public async Task WaitForTopicsAsync_CallerCancellation_ReportsCallerToken()
    {
        (AdminClient admin, ConcurrentQueue<MetadataRequest> _) = CreateAdmin(() => CreateMetadataResponse(TopicState.Unknown));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        OperationCanceledException? error = await Assert.ThrowsAsync<OperationCanceledException>(() => admin.WaitForTopicsAsync(
            [TopicName],
            new WaitForTopicsOptions { TimeoutMs = 60_000 },
            cancellation.Token).AsTask());

        await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
    }

    [Test]
    public async Task WaitForTopicsAsync_ArgumentsValidatedBeforeAnyRequest()
    {
        (AdminClient admin, ConcurrentQueue<MetadataRequest> requests) = CreateAdmin(() => CreateMetadataResponse(TopicState.Ready));

        await Assert.ThrowsAsync<ArgumentNullException>(() => admin.WaitForTopicsAsync(null!).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => admin.WaitForTopicsAsync([""]).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => admin.WaitForTopicsAsync(
            [TopicName], new WaitForTopicsOptions { TimeoutMs = -1 }).AsTask());
        await Assert.ThrowsAsync<KafkaTimeoutException>(() => admin.WaitForTopicsAsync(
            [TopicName], new WaitForTopicsOptions { TimeoutMs = 0 }).AsTask());
        await admin.WaitForTopicsAsync([]);

        await Assert.That(requests.IsEmpty).IsTrue();
    }

    [Test]
    public async Task DescribeWithoutAutoCreationAndList_MissingTopic_DoNotCreateOrListIt()
    {
        (AdminClient admin, ConcurrentQueue<MetadataRequest> requests) = CreateAdmin(() => CreateMetadataResponse(TopicState.Unknown));

        IReadOnlyDictionary<string, TopicDescription> descriptions = await admin.DescribeTopicsAsync(
            [TopicName], new DescribeTopicsOptions { AllowAutoTopicCreation = false });
        IReadOnlyList<TopicListing> listings = await admin.ListTopicsAsync();

        await Assert.That(descriptions[TopicName].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(listings.Any(listing => listing.Name == TopicName)).IsFalse();
        var topicRequests = requests.Where(request => request.Topics is { Count: > 0 }).ToList();
        await Assert.That(topicRequests.Count).IsGreaterThanOrEqualTo(1);
        await Assert.That(topicRequests.All(request => !request.AllowAutoTopicCreation)).IsTrue();
    }

    [Test]
    public async Task WaitForTopicsAsync_ClientWithoutCapability_ThrowsNotSupported()
    {
        IAdminClient client = Substitute.For<IAdminClient>();

        await Assert.ThrowsAsync<NotSupportedException>(() => client.WaitForTopicsAsync([TopicName]).AsTask());
    }

    private enum TopicState
    {
        Missing,
        Unknown,
        NoLeader,
        Unauthorized,
        Ready
    }

    // endsDeadline runs for each poll of the awaited topics. When it returns true, the call's
    // deadline expires while that poll is in flight.
    private static (AdminClient Admin, ConcurrentQueue<MetadataRequest> Requests) CreateAdmin(
        Func<MetadataResponse> respond,
        Func<bool>? endsDeadline = null)
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        connection.BrokerId.Returns(1);
        connection.Host.Returns("localhost");
        connection.Port.Returns(9092);
        connection.IsConnected.Returns(true);

        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(connection));
        pool.GetConnectionAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(connection));

        var metadataManager = new MetadataManager(pool, ["localhost:9092"]);
        metadataManager.Metadata.Update(CreateMetadataResponse(TopicState.Missing));
        metadataManager.SetApiVersion(ApiKey.Metadata, 9, 13);

        var requests = new ConcurrentQueue<MetadataRequest>();
        object gate = new object();
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                MetadataRequest request = call.Arg<MetadataRequest>();
                requests.Enqueue(request);
                lock (gate)
                {
                    if (request.Topics is { Count: > 0 } && endsDeadline?.Invoke() == true)
                    {
                        CancellationToken token = call.ArgAt<CancellationToken>(2);
                        AdminDeadline.ExpireTimer(token);
                        return ValueTask.FromCanceled<MetadataResponse>(token);
                    }

                    return ValueTask.FromResult(respond());
                }
            });

        connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                Arg.Any<ApiVersionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys = [new ApiVersion(ApiKey.Metadata, 9, 13)]
            }));

        var admin = new AdminClient(
            new AdminClientOptions { BootstrapServers = ["localhost:9092"], RetryBackoffMs = 1, RetryBackoffMaxMs = 5 },
            pool,
            metadataManager);

        return (admin, requests);
    }

    private static MetadataResponse CreateMetadataResponse(TopicState state)
    {
        return new()
        {
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }],
            ClusterId = "test-cluster",
            ControllerId = 1,
            Topics = state switch
            {
                TopicState.Missing => [],
                TopicState.Unknown => [CreateTopic(ErrorCode.UnknownTopicOrPartition, partitions: [])],
                TopicState.Unauthorized => [CreateTopic(ErrorCode.TopicAuthorizationFailed, partitions: [])],
                TopicState.NoLeader => [CreateTopic(ErrorCode.None, [CreatePartition(0, leaderId: 1), CreatePartition(1, leaderId: -1)])],
                _ => [CreateTopic(ErrorCode.None, [CreatePartition(0, leaderId: 1), CreatePartition(1, leaderId: 1)])],
            }
        };
    }

    private static MetadataResponse CreateLeaderlessAtEpochResponse(int leaderEpoch)
    {
        var leaderless = new PartitionMetadata
        {
            PartitionIndex = 1,
            LeaderId = -1,
            LeaderEpoch = leaderEpoch,
            ReplicaNodes = [1],
            IsrNodes = [1],
            OfflineReplicas = [],
            ErrorCode = ErrorCode.LeaderNotAvailable
        };
        return new()
        {
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }],
            ClusterId = "test-cluster",
            ControllerId = 1,
            Topics = [CreateTopic(ErrorCode.None, [CreatePartition(0, leaderId: 1), leaderless])]
        };
    }

    private static TopicMetadata CreateTopic(ErrorCode errorCode, IReadOnlyList<PartitionMetadata> partitions, string name = TopicName)
    {
        return new()
        {
            Name = name,
            ErrorCode = errorCode,
            Partitions = partitions
        };
    }

    private static PartitionMetadata CreatePartition(int index, int leaderId)
    {
        return new()
        {
            PartitionIndex = index,
            LeaderId = leaderId,
            // Metadata keeps a cached leader unless the epoch advances, as after a real election.
            LeaderEpoch = leaderId < 0 ? 1 : 2,
            ReplicaNodes = [1],
            IsrNodes = [1],
            OfflineReplicas = [],
            ErrorCode = leaderId < 0 ? ErrorCode.LeaderNotAvailable : ErrorCode.None
        };
    }
}
