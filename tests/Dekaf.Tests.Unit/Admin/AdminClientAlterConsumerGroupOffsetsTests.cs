using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using NSubstitute;

namespace Dekaf.Tests.Unit.Admin;

public sealed class AdminClientAlterConsumerGroupOffsetsTests
{
    private static readonly Guid s_topicId = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");

    [Test]
    public async Task AlterConsumerGroupOffsetsAsync_NegotiatesHighestSupportedTopicNameVersion()
    {
        const string GroupId = "test-group";
        const string Topic = "test-topic";
        IKafkaConnection connection = CreateConnection(GroupId);

        connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new OffsetCommitResponse
            {
                Topics =
                [
                    new OffsetCommitResponseTopic
                    {
                        Name = Topic,
                        Partitions =
                        [
                            new OffsetCommitResponsePartition
                            {
                                PartitionIndex = 0,
                                ErrorCode = ErrorCode.None
                            }
                        ]
                    }
                ]
            }));

        IConnectionPool pool = CreatePool(connection);
        MetadataManager metadataManager = CreateMetadataManager(pool, Topic, s_topicId);
        metadataManager.SetApiVersion(ApiKey.OffsetCommit, 2, 9);

        await using var admin = new AdminClient(
            new AdminClientOptions { BootstrapServers = ["localhost:9092"] },
            pool,
            metadataManager);

        await admin.AlterConsumerGroupOffsetsAsync(GroupId, [new TopicPartitionOffset(Topic, 0, 42)]);

        await connection.Received(1).SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
            Arg.Any<OffsetCommitRequest>(),
            9,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AlterConsumerGroupOffsetsAsync_V10_UsesTopicId()
    {
        const string GroupId = "test-group";
        const string Topic = "test-topic";
        IKafkaConnection connection = CreateConnection(GroupId);
        OffsetCommitRequest? capturedRequest = null;

        connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedRequest = callInfo.ArgAt<OffsetCommitRequest>(0);
                return ValueTask.FromResult(new OffsetCommitResponse
                {
                    Topics =
                    [
                        new OffsetCommitResponseTopic
                        {
                            TopicId = s_topicId,
                            Partitions =
                            [
                                new OffsetCommitResponsePartition
                                {
                                    PartitionIndex = 0,
                                    ErrorCode = ErrorCode.None
                                }
                            ]
                        }
                    ]
                });
            });

        IConnectionPool pool = CreatePool(connection);
        MetadataManager metadataManager = CreateMetadataManager(pool, Topic, s_topicId);
        metadataManager.SetApiVersion(ApiKey.OffsetCommit, 10, 10);

        await using var admin = new AdminClient(
            new AdminClientOptions { BootstrapServers = ["localhost:9092"] },
            pool,
            metadataManager);

        await admin.AlterConsumerGroupOffsetsAsync(
            GroupId,
            [new TopicPartitionOffset(Topic, 0, 42)]);

        await Assert.That(capturedRequest).IsNotNull();
        await Assert.That(capturedRequest!.Topics[0].TopicId).IsEqualTo(s_topicId);
        await connection.Received(1).SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
            Arg.Any<OffsetCommitRequest>(),
            10,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AlterConsumerGroupOffsetsAsync_TopicRecreatedInFlight_DoesNotRetryCommit()
    {
        const string GroupId = "test-group";
        const string Topic = "test-topic";
        var recreatedTopicId = Guid.NewGuid();
        IKafkaConnection connection = CreateConnection(GroupId);
        IConnectionPool pool = CreatePool(connection);
        MetadataManager metadataManager = CreateMetadataManager(pool, Topic, s_topicId);
        metadataManager.SetApiVersion(ApiKey.OffsetCommit, 10, 10);

        connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                UpdateMetadata(metadataManager, Topic, recreatedTopicId);
                return ValueTask.FromResult(new OffsetCommitResponse
                {
                    Topics =
                    [
                        new OffsetCommitResponseTopic
                        {
                            TopicId = s_topicId,
                            Partitions =
                            [
                                new OffsetCommitResponsePartition
                                {
                                    PartitionIndex = 0,
                                    ErrorCode = ErrorCode.None
                                }
                            ]
                        }
                    ]
                });
            });

        await using var admin = new AdminClient(
            new AdminClientOptions { BootstrapServers = ["localhost:9092"] },
            pool,
            metadataManager);

        KafkaException? exception = await Assert.That(async () =>
                await admin.AlterConsumerGroupOffsetsAsync(
                    GroupId,
                    [new TopicPartitionOffset(Topic, 0, 42)]))
            .Throws<KafkaException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
        await Assert.That(exception.IsRetriable).IsFalse();
        await connection.Received(1).SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
            Arg.Any<OffsetCommitRequest>(),
            10,
            Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task AlterConsumerGroupOffsets_NegativeOffset_ThrowsBeforeSending(bool detailed, bool mixed)
    {
        const string GroupId = "test-group";
        const string Topic = "test-topic";
        IKafkaConnection connection = CreateConnection(GroupId);
        IConnectionPool pool = CreatePool(connection);
        MetadataManager metadataManager = CreateMetadataManager(pool, Topic, s_topicId);
        metadataManager.SetApiVersion(ApiKey.OffsetCommit, 2, 9);
        await using var admin = new AdminClient(
            new AdminClientOptions { BootstrapServers = ["localhost:9092"] },
            pool,
            metadataManager);
        TopicPartitionOffset[] offsets = mixed
            ? [new(Topic, 0, 42), new(Topic, 1, -1)]
            : [new(Topic, 0, -1)];
        connection.ClearReceivedCalls();

        ArgumentOutOfRangeException? exception = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        {
            if (detailed)
            {
                await admin.AlterConsumerGroupOffsetsDetailedAsync(GroupId, offsets);
            }
            else
            {
                await admin.AlterConsumerGroupOffsetsAsync(GroupId, offsets);
            }
        });

        await Assert.That(exception!.ParamName).IsEqualTo("offsets");
        await Assert.That(connection.ReceivedCalls()).IsEmpty();
    }

    [Test]
    public async Task ListConsumerGroupOffsetsAsync_FetchAll_FallsBackToV9()
    {
        const string GroupId = "test-group";
        const string Topic = "test-topic";
        IKafkaConnection connection = CreateConnection(GroupId);
        OffsetFetchRequest? capturedRequest = null;
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedRequest = callInfo.ArgAt<OffsetFetchRequest>(0);
                return ValueTask.FromResult(new OffsetFetchResponse
                {
                    Groups =
                    [
                        new OffsetFetchResponseGroup
                        {
                            GroupId = GroupId,
                            ErrorCode = ErrorCode.None,
                            Topics =
                            [
                                new OffsetFetchResponseTopic
                                {
                                    Name = Topic,
                                    Partitions =
                                    [
                                        new OffsetFetchResponsePartition
                                        {
                                            PartitionIndex = 0,
                                            CommittedOffset = 42,
                                            ErrorCode = ErrorCode.None
                                        }
                                    ]
                                }
                            ]
                        }
                    ]
                });
            });

        IConnectionPool pool = CreatePool(connection);
        MetadataManager metadataManager = CreateMetadataManager(pool, Topic, s_topicId);
        metadataManager.SetApiVersion(ApiKey.OffsetFetch, 6, 10);

        await using var admin = new AdminClient(
            new AdminClientOptions { BootstrapServers = ["localhost:9092"] },
            pool,
            metadataManager);

        IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync(GroupId);

        await Assert.That(offsets[new TopicPartition(Topic, 0)]).IsEqualTo(42);
        await Assert.That(capturedRequest).IsNotNull();
        await Assert.That(capturedRequest!.Topics).IsNull();
        await connection.Received(1).SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
            Arg.Any<OffsetFetchRequest>(),
            9,
            Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ListConsumerGroupOffsetsAsync_RejectsErrorsInsteadOfOmittingOffsets(bool topLevel)
    {
        const string GroupId = "test-group";
        IKafkaConnection connection = CreateConnection(GroupId);
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new OffsetFetchResponse
            {
                ErrorCode = topLevel ? ErrorCode.GroupAuthorizationFailed : ErrorCode.None,
                Topics =
                [
                    new OffsetFetchResponseTopic
                    {
                        Name = "test-topic",
                        Partitions =
                        [
                            new OffsetFetchResponsePartition
                            {
                                PartitionIndex = 0,
                                CommittedOffset = -1,
                                ErrorCode = topLevel ? ErrorCode.None : ErrorCode.TopicAuthorizationFailed
                            }
                        ]
                    }
                ]
            }));
        IConnectionPool pool = CreatePool(connection);
        MetadataManager metadata = CreateMetadataManager(pool, "test-topic", s_topicId);
        metadata.SetApiVersion(ApiKey.OffsetFetch, 6, 7);
        await using var admin = new AdminClient(
            new AdminClientOptions { BootstrapServers = ["localhost:9092"] }, pool, metadata);

        await Assert.That(async () => await admin.ListConsumerGroupOffsetsAsync(GroupId))
            .Throws<Dekaf.Errors.GroupException>();
    }

    [Test]
    [Arguments((short)8, false)]
    [Arguments((short)8, true)]
    [Arguments((short)9, false)]
    [Arguments((short)9, true)]
    public async Task ListConsumerGroupOffsetsAsync_MultiGroupResponseRejectsErrorOrMissingGroup(short version, bool missing)
    {
        const string GroupId = "test-group";
        IKafkaConnection connection = CreateConnection(GroupId);
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new OffsetFetchResponse
            {
                Groups = [new OffsetFetchResponseGroup
                {
                    GroupId = missing ? "another-group" : GroupId,
                    ErrorCode = missing ? ErrorCode.None : ErrorCode.GroupAuthorizationFailed,
                    Topics = []
                }]
            }));
        IConnectionPool pool = CreatePool(connection);
        MetadataManager metadata = CreateMetadataManager(pool, "test-topic", s_topicId);
        metadata.SetApiVersion(ApiKey.OffsetFetch, 6, version);
        await using var admin = new AdminClient(
            new AdminClientOptions { BootstrapServers = ["localhost:9092"] }, pool, metadata);

        await Assert.That(async () => await admin.ListConsumerGroupOffsetsAsync(GroupId))
            .Throws<Dekaf.Errors.GroupException>();
    }

    private static IKafkaConnection CreateConnection(string groupId)
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        connection.BrokerId.Returns(1);
        connection.Host.Returns("localhost");
        connection.Port.Returns(9092);
        connection.IsConnected.Returns(true);
        connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new FindCoordinatorResponse
            {
                Coordinators =
                [
                    new Coordinator
                    {
                        Key = groupId,
                        NodeId = 1,
                        Host = "localhost",
                        Port = 9092,
                        ErrorCode = ErrorCode.None
                    }
                ]
            }));
        return connection;
    }

    private static IConnectionPool CreatePool(IKafkaConnection connection)
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(connection));
        return pool;
    }

    private static MetadataManager CreateMetadataManager(
        IConnectionPool pool,
        string topic,
        Guid topicId)
    {
        var metadataManager = new MetadataManager(pool, ["localhost:9092"]);
        UpdateMetadata(metadataManager, topic, topicId);
        metadataManager.SetApiVersion(ApiKey.FindCoordinator, 4, 5);
        return metadataManager;
    }

    private static void UpdateMetadata(MetadataManager metadataManager, string topic, Guid topicId)
    {
        metadataManager.Metadata.Update(new MetadataResponse
        {
            Brokers =
            [
                new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }
            ],
            ClusterId = "test-cluster",
            ControllerId = 1,
            Topics =
            [
                new TopicMetadata
                {
                    Name = topic,
                    TopicId = topicId,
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
        });
    }
}
