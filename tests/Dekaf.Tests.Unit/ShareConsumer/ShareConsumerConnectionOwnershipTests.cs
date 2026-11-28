using System.Reflection;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;
using NSubstitute;

namespace Dekaf.Tests.Unit.ShareConsumer;

public sealed class ShareConsumerConnectionOwnershipTests
{
    [Test]
    public async Task HeartbeatLeaseFailure_IsReportedByStatus()
    {
        ShareConsumerOptions options = CreateOptions();
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionByIndexAsync(1, 1, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromException<IKafkaConnection>(new IOException("coordinator unavailable")));
        await using var metadataManager = new MetadataManager(pool, options.BootstrapServers);
        await using var coordinator = new ShareConsumerCoordinator(
            options,
            pool,
            metadataManager,
            getConnectionCount: () => 2);
        typeof(ShareConsumerCoordinator).GetField(
            "_coordinatorId",
            BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(coordinator, 1);
        coordinator.UpdateSubscription(["topic"]);
        MethodInfo method = typeof(ShareConsumerCoordinator).GetMethod(
            "SendShareGroupHeartbeatAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var heartbeat = (ValueTask)method.Invoke(
            coordinator,
            [1, CancellationToken.None])!;

        await Assert.ThrowsAsync<IOException>(async () => await heartbeat);

        await Assert.That(coordinator.CaptureGroupStatus().LastHeartbeatFailure)
            .IsEqualTo("coordinator unavailable");
    }

    [Test]
    public async Task HeartbeatVersionNegotiationFailure_IsReportedByStatus()
    {
        ShareConsumerOptions options = CreateOptions();
        var connection = new LeaseTrackingConnection(
            new ApiVersion(
                ApiKey.ShareGroupHeartbeat,
                (short)(ShareGroupHeartbeatRequest.HighestSupportedVersion + 1),
                (short)(ShareGroupHeartbeatRequest.HighestSupportedVersion + 1)));
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionByIndexAsync(1, 1, Arg.Any<CancellationToken>())
            .Returns(connection);
        await using var metadataManager = new MetadataManager(pool, options.BootstrapServers);
        await using var coordinator = new ShareConsumerCoordinator(
            options,
            pool,
            metadataManager,
            getConnectionCount: () => 2);
        typeof(ShareConsumerCoordinator).GetField(
            "_coordinatorId",
            BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(coordinator, 1);
        coordinator.UpdateSubscription(["topic"]);
        MethodInfo method = typeof(ShareConsumerCoordinator).GetMethod(
            "SendShareGroupHeartbeatAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var heartbeat = (ValueTask)method.Invoke(
            coordinator,
            [1, CancellationToken.None])!;

        await Assert.ThrowsAsync<BrokerVersionException>(async () => await heartbeat);

        await Assert.That(coordinator.CaptureGroupStatus().LastHeartbeatFailure)
            .Contains("Broker does not support ShareGroupHeartbeat");
        await Assert.That(connection.LeaseCount).IsEqualTo(0);
    }

    [Test]
    public async Task LeaveGroupAsync_HoldsConnectionLeaseThroughRequest()
    {
        ShareConsumerOptions options = CreateOptions();
        var connection = new LeaseTrackingConnection(
            new ApiVersion(
                ApiKey.ShareGroupHeartbeat,
                ShareGroupHeartbeatRequest.LowestSupportedVersion,
                ShareGroupHeartbeatRequest.HighestSupportedVersion));
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionByIndexAsync(1, 1, Arg.Any<CancellationToken>())
            .Returns(connection);
        await using var metadataManager = new MetadataManager(pool, options.BootstrapServers);
        await using var coordinator = new ShareConsumerCoordinator(
            options,
            pool,
            metadataManager,
            getConnectionCount: () => 2);

        typeof(ShareConsumerCoordinator).GetField(
            "_memberId",
            BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(coordinator, "member-1");
        typeof(ShareConsumerCoordinator).GetField(
            "_coordinatorId",
            BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(coordinator, 1);

        await coordinator.LeaveGroupAsync();

        await Assert.That(connection.LeaseCountDuringSend).IsEqualTo(1);
        await Assert.That(connection.LeaseCount).IsEqualTo(0);
    }

    [Test]
    public async Task CloseAsync_CanceledLeaveToken_StillStopsTelemetry()
    {
        ShareConsumerOptions options = CreateOptions();
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionByIndexAsync(1, 1, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromException<IKafkaConnection>(new IOException("coordinator unavailable")));
        await using var metadataManager = new MetadataManager(pool, options.BootstrapServers);
        var consumer = new KafkaShareConsumer<string, string>(
            options,
            Substitute.For<IDeserializer<string>>(),
            Substitute.For<IDeserializer<string>>(),
            pool,
            metadataManager);
        SetMemberId(consumer, "member-1");
        object coordinator = typeof(KafkaShareConsumer<string, string>)
            .GetField("_coordinator", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(consumer)!;
        typeof(ShareConsumerCoordinator)
            .GetField("_coordinatorId", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(coordinator, 1);

        await consumer.CloseAsync(new CancellationToken(canceled: true));

        object telemetryManager = typeof(KafkaShareConsumer<string, string>)
            .GetField("_telemetryManager", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(consumer)!;
        int stopped = (int)telemetryManager.GetType()
            .GetField("_stopped", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(telemetryManager)!;
        await Assert.That(stopped).IsEqualTo(1);

        await consumer.DisposeAsync();
    }

    [Test]
    public async Task SendShareFetchForPartitionsAsync_HoldsConnectionLeaseThroughRequest()
    {
        ShareConsumerOptions options = CreateOptions();
        var connection = new LeaseTrackingConnection(
            new ApiVersion(
                ApiKey.ShareFetch,
                ShareFetchRequest.LowestSupportedVersion,
                ShareFetchRequest.HighestSupportedVersion));
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(1, Arg.Any<CancellationToken>()).Returns(connection);
        await using var metadataManager = new MetadataManager(pool, options.BootstrapServers);
        await using var consumer = new KafkaShareConsumer<string, string>(
            options,
            Substitute.For<IDeserializer<string>>(),
            Substitute.For<IDeserializer<string>>(),
            pool,
            metadataManager);

        SetMemberId(consumer, "member-1");

        Task sendTask = InvokeSendShareFetchForPartitionsAsync(consumer);

        await sendTask;

        await Assert.That(connection.LeaseCountDuringSend).IsEqualTo(1);
        await Assert.That(connection.LeaseCount).IsEqualTo(0);
    }

    [Test]
    public async Task SendShareFetchForPartitionsAsync_PropagatesBrokerVersionException()
    {
        ShareConsumerOptions options = CreateOptions();
        var connection = new LeaseTrackingConnection(
            new ApiVersion(
                ApiKey.Metadata,
                MetadataRequest.LowestSupportedVersion,
                MetadataRequest.HighestSupportedVersion));
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(1, Arg.Any<CancellationToken>()).Returns(connection);
        await using var metadataManager = new MetadataManager(pool, options.BootstrapServers);
        await using var consumer = new KafkaShareConsumer<string, string>(
            options,
            Substitute.For<IDeserializer<string>>(),
            Substitute.For<IDeserializer<string>>(),
            pool,
            metadataManager);
        SetMemberId(consumer, "member-1");

        Task sendTask = InvokeSendShareFetchForPartitionsAsync(consumer);

        await Assert.That(async () => await sendTask).Throws<BrokerVersionException>();
        await Assert.That(connection.LeaseCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SendShareFetchForPartitionsAsync_DisposesRetriableResponseBeforeRefresh(bool cancelDuringRefresh)
    {
        var options = new ShareConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            GroupId = "share-group",
            ConnectionsPerBroker = 2,
            RetryBackoffMs = 0,
            RetryBackoffMaxMs = 0
        };
        using var cancellation = new CancellationTokenSource();
        var memory = new TrackingMemory();
        using var rejected = new ShareFetchResponse
        {
            ErrorCode = ErrorCode.CoordinatorLoadInProgress,
            Responses = [],
            NodeEndpoints = [],
            PooledMemoryOwner = memory
        };
        int disposalsAtRefresh = -1;
        var connection = new LeaseTrackingConnection(
            new ApiVersion(
                ApiKey.ShareFetch,
                ShareFetchRequest.LowestSupportedVersion,
                ShareFetchRequest.HighestSupportedVersion),
            new ApiVersion(
                ApiKey.Metadata,
                MetadataRequest.LowestSupportedVersion,
                MetadataRequest.HighestSupportedVersion))
        {
            OnMetadataRequest = () =>
            {
                disposalsAtRefresh = memory.Disposals;
                if (cancelDuringRefresh)
                {
                    cancellation.Cancel();
                }
            },
            ShareFetchResponses = new Queue<ShareFetchResponse>(
            [
                rejected,
                new ShareFetchResponse
                {
                    ErrorCode = ErrorCode.None,
                    Responses = [],
                    NodeEndpoints = []
                }
            ])
        };
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(1, Arg.Any<CancellationToken>()).Returns(connection);
        pool.GetConnectionAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);
        await using var metadataManager = new MetadataManager(pool, options.BootstrapServers);
        await using var consumer = new KafkaShareConsumer<string, string>(
            options,
            Substitute.For<IDeserializer<string>>(),
            Substitute.For<IDeserializer<string>>(),
            pool,
            metadataManager);
        SetMemberId(consumer, "member-1");

        Task sendTask = InvokeSendShareFetchForPartitionsAsync(consumer, cancellation.Token);

        if (cancelDuringRefresh)
        {
            await Assert.That(async () => await sendTask).Throws<OperationCanceledException>();
        }
        else
        {
            await sendTask;
        }

        await Assert.That(disposalsAtRefresh).IsEqualTo(1);
        await Assert.That(memory.Disposals).IsEqualTo(1);
        await Assert.That(rejected.PooledMemoryOwner).IsNull();
        rejected.Dispose();
        await Assert.That(memory.Disposals).IsEqualTo(1);

        await Assert.That(connection.ShareFetchSendCount).IsEqualTo(cancelDuringRefresh ? 1 : 2);
        await Assert.That(connection.LeaseCount).IsEqualTo(0);
    }

    [Test]
    public async Task Unsubscribe_RetriableReleaseFailure_DoesNotRetry()
    {
        var options = new ShareConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            GroupId = "share-group",
            ConnectionsPerBroker = 2,
            RetryBackoffMs = 0,
            RetryBackoffMaxMs = 0
        };
        var connection = new LeaseTrackingConnection(
            new ApiVersion(
                ApiKey.ShareAcknowledge,
                ShareAcknowledgeRequest.LowestSupportedVersion,
                ShareAcknowledgeRequest.HighestSupportedVersion))
        {
            ShareAcknowledgeResponse = new ShareAcknowledgeResponse
            {
                ErrorCode = ErrorCode.CoordinatorLoadInProgress,
                Responses = [],
                NodeEndpoints = []
            }
        };
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(1, Arg.Any<CancellationToken>()).Returns(connection);
        pool.GetConnectionAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);
        await using var metadataManager = new MetadataManager(pool, options.BootstrapServers);
        metadataManager.Metadata.Update(new MetadataResponse
        {
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }],
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = "test-topic",
                    Partitions =
                    [
                        new PartitionMetadata
                        {
                            ErrorCode = ErrorCode.None,
                            PartitionIndex = 0,
                            LeaderId = 1,
                            ReplicaNodes = [1],
                            IsrNodes = [1]
                        }
                    ]
                }
            ]
        });
        var consumer = new KafkaShareConsumer<string, string>(
            options,
            Substitute.For<IDeserializer<string>>(),
            Substitute.For<IDeserializer<string>>(),
            pool,
            metadataManager);
        var acknowledgementTracker = (AcknowledgementTracker)typeof(KafkaShareConsumer<string, string>)
            .GetField("_ackTracker", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(consumer)!;
        acknowledgementTracker.TrackDeliveredRecords(new TopicPartition("test-topic", 0), 1, 1);

        consumer.Unsubscribe();
        await consumer.DisposeAsync();

        await Assert.That(connection.ShareAcknowledgeSendCount).IsEqualTo(1);
        await Assert.That(connection.LeaseCount).IsEqualTo(0);
    }

    private static Task InvokeSendShareFetchForPartitionsAsync(
        KafkaShareConsumer<string, string> consumer,
        CancellationToken cancellationToken = default)
    {
        MethodInfo method = typeof(KafkaShareConsumer<string, string>).GetMethod(
            "SendShareFetchForPartitionsAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (Task)method.Invoke(
            consumer,
            [
                1,
                new List<TopicPartition> { new("topic", 0) },
                null,
                cancellationToken
            ])!;
    }

    private static void SetMemberId(
        KafkaShareConsumer<string, string> consumer,
        string memberId)
    {
        object coordinator = typeof(KafkaShareConsumer<string, string>)
            .GetField("_coordinator", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(consumer)!;
        typeof(ShareConsumerCoordinator)
            .GetField("_memberId", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(coordinator, memberId);
    }

    private static ShareConsumerOptions CreateOptions()
    {
        return new()
        {
            BootstrapServers = ["localhost:9092"],
            GroupId = "share-group",
            ConnectionsPerBroker = 2
        };
    }

    private sealed class TrackingMemory : IPooledMemory
    {
        public ReadOnlyMemory<byte> Memory => ReadOnlyMemory<byte>.Empty;
        public int Disposals
        {
            get; private set;
        }
        public void Dispose()
        {
            Disposals++;
        }
    }

    private sealed class LeaseTrackingConnection(params ApiVersion[] versions) :
        IKafkaConnection,
        IRetirableKafkaConnection,
        IKafkaCapabilityProvider
    {
        private int _leaseCount;
        private int _retirementState;

        public int BrokerId => 1;
        public string Host => "localhost";
        public int Port => 9092;
        public bool IsConnected => true;
        public KafkaConnectionCapabilities Capabilities
        {
            get;
        } =
            KafkaConnectionCapabilities.Create(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys = versions
            });
        public int LeaseCount => Volatile.Read(ref _leaseCount);
        public int LeaseCountDuringSend
        {
            get; private set;
        }
        public int ShareFetchSendCount
        {
            get; private set;
        }
        public int ShareAcknowledgeSendCount
        {
            get; private set;
        }
        public Action? OnMetadataRequest
        {
            get; init;
        }
        public Queue<ShareFetchResponse>? ShareFetchResponses
        {
            get; init;
        }
        public ShareAcknowledgeResponse? ShareAcknowledgeResponse
        {
            get; init;
        }

        int IRetirableKafkaConnection.LeaseCount => LeaseCount;
        int IRetirableKafkaConnection.ActiveOperationCount => 0;

        bool IRetirableKafkaConnection.TryAcquireLease()
        {
            if (Volatile.Read(ref _retirementState) != 0)
            {
                return false;
            }

            Interlocked.Increment(ref _leaseCount);
            if (Volatile.Read(ref _retirementState) == 0)
            {
                return true;
            }

            ((IRetirableKafkaConnection)this).ReleaseLease();
            return false;
        }

        void IRetirableKafkaConnection.ReleaseLease()
        {
            Interlocked.Decrement(ref _leaseCount);
        }

        void IRetirableKafkaConnection.BeginRetirement()
        {
            Interlocked.CompareExchange(ref _retirementState, 1, 0);
        }

        void IRetirableKafkaConnection.CompleteRetirement()
        {
            Volatile.Write(ref _retirementState, 2);
        }

        public ValueTask<TResponse> SendAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            LeaseCountDuringSend = LeaseCount;
            if (request is MetadataRequest)
            {
                OnMetadataRequest?.Invoke();
            }

            IKafkaResponse response = request switch
            {
                ShareGroupHeartbeatRequest => new ShareGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None
                },
                ShareFetchRequest => GetShareFetchResponse(),
                ShareAcknowledgeRequest => GetShareAcknowledgeResponse(),
                MetadataRequest => new MetadataResponse { Brokers = [], Topics = [] },
                _ => throw new NotSupportedException(typeof(TRequest).Name)
            };
            return new ValueTask<TResponse>((TResponse)response);
        }

        private ShareFetchResponse GetShareFetchResponse()
        {
            ShareFetchSendCount++;
            return ShareFetchResponses is { Count: > 0 }
                ? ShareFetchResponses.Dequeue()
                : new ShareFetchResponse
                {
                    ErrorCode = ErrorCode.None,
                    Responses = [],
                    NodeEndpoints = []
                };
        }

        private ShareAcknowledgeResponse GetShareAcknowledgeResponse()
        {
            ShareAcknowledgeSendCount++;
            return ShareAcknowledgeResponse ?? new ShareAcknowledgeResponse
            {
                ErrorCode = ErrorCode.None,
                Responses = [],
                NodeEndpoints = []
            };
        }

        public ValueTask SendFireAndForgetAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        public Task<TResponse> SendPipelinedAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        public ValueTask SendFireAndForgetWithCallerTimeoutAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        public Task<TResponse> SendPipelinedWithCallerTimeoutAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        public ValueTask ConnectAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }
}
