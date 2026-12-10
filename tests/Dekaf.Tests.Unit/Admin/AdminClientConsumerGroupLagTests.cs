using Dekaf.Admin;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using NSubstitute;
using static Dekaf.Tests.Unit.Admin.AdminClientStreamsGroupManagementTests;

namespace Dekaf.Tests.Unit.Admin;

public sealed class AdminClientConsumerGroupLagTests
{
    private const string Group = "lag-a";
    private const string SecondGroup = "lag-b";
    private const string Topic = "input";
    private const string DeletedTopic = "deleted";
    private const short OffsetFetchVersion = 9;

    [Test]
    public async Task Lag_JoinsCommittedAndEndOffsetsWithOneListOffsetsRequestForAllGroups()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        await using AdminClient owned = admin;
        SetupOffsetFetch(connection, new()
        {
            [Group] = [(Topic, 0, 40), (Topic, 1, 95)],
            [SecondGroup] = [(Topic, 0, 10)]
        });
        List<ListOffsetsRequest> listOffsets = SetupListOffsets(connection, new()
        {
            [0] = 100,
            [1] = 90
        });

        IAdminClient client = admin;
        IReadOnlyDictionary<string, ConsumerGroupLagResult> results = await client.ListConsumerGroupLagAsync(
            [Group, SecondGroup], new ListConsumerGroupLagOptions { IsolationLevel = IsolationLevel.ReadCommitted });

        await Assert.That(results.Keys).IsEquivalentTo([Group, SecondGroup]);
        ConsumerGroupPartitionLag first = results[Group].Partitions[new(Topic, 0)];
        await Assert.That(first.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(first.CommittedOffset).IsEqualTo(40);
        await Assert.That(first.EndOffset).IsEqualTo(100);
        await Assert.That(first.Lag).IsEqualTo(60);
        // A commit beyond the end offset is never reported as negative lag.
        await Assert.That(results[Group].Partitions[new(Topic, 1)].Lag).IsEqualTo(0);
        await Assert.That(results[SecondGroup].Partitions[new(Topic, 0)].Lag).IsEqualTo(90);

        await Assert.That(listOffsets.Count).IsEqualTo(1);
        ListOffsetsRequest request = listOffsets[0];
        await Assert.That(request.IsolationLevel).IsEqualTo(IsolationLevel.ReadCommitted);
        await Assert.That(request.Topics.Count).IsEqualTo(1);
        await Assert.That(request.Topics[0].Partitions.Select(static p => p.PartitionIndex)).IsEquivalentTo([0, 1]);
        await Assert.That(request.Topics[0].Partitions.All(static p => p.Timestamp == -1)).IsTrue();
    }

    [Test]
    public async Task Lag_SelectedPartitionWithoutCommitHasEndOffsetButNoLag()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        await using AdminClient owned = admin;
        SetupOffsetFetch(connection, new()
        {
            [Group] = [(Topic, 0, -1)]
        });
        SetupListOffsets(connection, new()
        {
            [0] = 100
        });

        IReadOnlyDictionary<string, ConsumerGroupLagResult> results = await admin.ListConsumerGroupLagAsync(
            new Dictionary<string, ListConsumerGroupOffsetsSpec>
            {
                [Group] = new() { TopicPartitions = [new TopicPartition(Topic, 0)] }
            });

        ConsumerGroupPartitionLag partition = results[Group].Partitions[new(Topic, 0)];
        await Assert.That(partition.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(partition.CommittedOffset).IsNull();
        await Assert.That(partition.EndOffset).IsEqualTo(100);
        await Assert.That(partition.Lag).IsNull();
    }

    [Test]
    public async Task Lag_DeletedTopicAndPartitionAreReportedPerPartitionWithoutFailingTheQuery()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        await using AdminClient owned = admin;
        SetupOffsetFetch(connection, new()
        {
            [Group] = [(Topic, 0, 40), (Topic, 7, 3), (DeletedTopic, 0, 5)]
        });
        List<ListOffsetsRequest> listOffsets = SetupListOffsets(connection, new()
        {
            [0] = 100
        });

        ConsumerGroupLagResult result = await ((IAdminClient)admin).ListConsumerGroupLagAsync(Group);

        await Assert.That(result.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(result.Partitions[new(Topic, 0)].Lag).IsEqualTo(60);
        foreach (TopicPartition missing in new TopicPartition[] { new(Topic, 7), new(DeletedTopic, 0) })
        {
            ConsumerGroupPartitionLag partition = result.Partitions[missing];
            await Assert.That(partition.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
            await Assert.That(partition.CommittedOffset).IsNotNull();
            await Assert.That(partition.EndOffset).IsNull();
            await Assert.That(partition.Lag).IsNull();
        }

        await Assert.That(listOffsets.Count).IsEqualTo(1);
        await Assert.That(listOffsets[0].Topics.Select(static t => t.Name)).IsEquivalentTo([Topic]);
        await Assert.That(listOffsets[0].Topics[0].Partitions.Select(static p => p.PartitionIndex)).IsEquivalentTo([0]);
    }

    [Test]
    public async Task Lag_EndOffsetErrorIsReportedPerPartitionWithoutFailingTheQuery()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        await using AdminClient owned = admin;
        SetupOffsetFetch(connection, new()
        {
            [Group] = [(Topic, 0, 40), (Topic, 1, 20)],
            [SecondGroup] = [(Topic, 0, 10)]
        });
        List<ListOffsetsRequest> listOffsets = SetupListOffsets(
            connection,
            new()
            {
                [0] = 100
            },
            new()
            {
                [1] = ErrorCode.TopicAuthorizationFailed
            });

        IReadOnlyDictionary<string, ConsumerGroupLagResult> results = await ((IAdminClient)admin).ListConsumerGroupLagAsync([Group, SecondGroup]);

        await Assert.That(results[Group].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(results[Group].Partitions[new(Topic, 0)].Lag).IsEqualTo(60);
        ConsumerGroupPartitionLag denied = results[Group].Partitions[new(Topic, 1)];
        await Assert.That(denied.ErrorCode).IsEqualTo(ErrorCode.TopicAuthorizationFailed);
        await Assert.That(denied.CommittedOffset).IsEqualTo(20);
        await Assert.That(denied.EndOffset).IsNull();
        await Assert.That(denied.Lag).IsNull();
        await Assert.That(results[SecondGroup].Partitions[new(Topic, 0)].Lag).IsEqualTo(90);
        await Assert.That(listOffsets.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Lag_TopicDeletedDuringEndOffsetLookupIsReportedPerPartitionAfterRetry()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        await using AdminClient owned = admin;
        bool deleted = false;
        connection.SendAsync<MetadataRequest, MetadataResponse>(Arg.Any<MetadataRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(deleted
                ? MetadataResponseFor((Topic, Guid.Parse("00112233-4455-6677-8899-aabbccddeeff")))
                : MetadataResponseFor(
                    (Topic, Guid.Parse("00112233-4455-6677-8899-aabbccddeeff")),
                    (DeletedTopic, Guid.Parse("10112233-4455-6677-8899-aabbccddeeff")))));
        SetupOffsetFetch(connection, new()
        {
            [Group] = [(Topic, 0, 40), (DeletedTopic, 0, 5)]
        });

        // The topic is deleted after the metadata check: its leader answers UnknownTopicOrPartition.
        var listOffsets = new List<ListOffsetsRequest>();
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(Arg.Any<ListOffsetsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                ListOffsetsRequest request = call.ArgAt<ListOffsetsRequest>(0);
                listOffsets.Add(request);
                bool deletedNow = request.Topics.Any(static topic => topic.Name == DeletedTopic);
                deleted = true;
                return ValueTask.FromResult(new ListOffsetsResponse
                {
                    Topics = request.Topics.Select(topic => new ListOffsetsResponseTopic
                    {
                        Name = topic.Name,
                        Partitions = topic.Partitions.Select(partition => new ListOffsetsResponsePartition
                        {
                            PartitionIndex = partition.PartitionIndex,
                            ErrorCode = topic.Name == DeletedTopic && deletedNow ? ErrorCode.UnknownTopicOrPartition : ErrorCode.None,
                            Offset = topic.Name == Topic ? 100 : -1,
                            LeaderEpoch = 0
                        }).ToArray()
                    }).ToArray()
                });
            });

        ConsumerGroupLagResult result = await ((IAdminClient)admin).ListConsumerGroupLagAsync(
            Group, new ListConsumerGroupLagOptions { TimeoutMs = 30_000 });

        await Assert.That(result.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(result.Partitions[new(Topic, 0)].Lag).IsEqualTo(60);
        ConsumerGroupPartitionLag gone = result.Partitions[new(DeletedTopic, 0)];
        await Assert.That(gone.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(gone.CommittedOffset).IsEqualTo(5);
        await Assert.That(gone.EndOffset).IsNull();
        await Assert.That(listOffsets.Count).IsEqualTo(2);
        await Assert.That(listOffsets[1].Topics.Select(static t => t.Name)).IsEquivalentTo([Topic]);
    }

    [Test]
    public async Task Lag_GroupAndPartitionErrorsSkipTheEndOffsetLookup()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        await using AdminClient owned = admin;
        SetupOffsetFetch(connection, new()
        {
            [Group] = [(Topic, 0, 40)],
            [SecondGroup] = [(Topic, 1, 40)]
        }, groupErrors: new()
        {
            [Group] = ErrorCode.GroupAuthorizationFailed
        }, partitionError: ErrorCode.TopicAuthorizationFailed);
        List<ListOffsetsRequest> listOffsets = SetupListOffsets(connection, []);

        IReadOnlyDictionary<string, ConsumerGroupLagResult> results = await ((IAdminClient)admin).ListConsumerGroupLagAsync([Group, SecondGroup]);

        await Assert.That(results[Group].ErrorCode).IsEqualTo(ErrorCode.GroupAuthorizationFailed);
        await Assert.That(results[Group].Partitions).IsEmpty();
        ConsumerGroupPartitionLag partition = results[SecondGroup].Partitions[new(Topic, 1)];
        await Assert.That(partition.ErrorCode).IsEqualTo(ErrorCode.TopicAuthorizationFailed);
        await Assert.That(partition.EndOffset).IsNull();
        await Assert.That(partition.Lag).IsNull();
        await Assert.That(listOffsets).IsEmpty();
    }

    [Test]
    public async Task Lag_ValidatesArguments()
    {
        (AdminClient admin, IKafkaConnection _) = CreateAdmin();
        await using AdminClient owned = admin;
        IAdminClient client = admin;

        await Assert.That(async () => await client.ListConsumerGroupLagAsync([Group, Group])).Throws<ArgumentException>();
        await Assert.That(async () => await client.ListConsumerGroupLagAsync(" ")).Throws<ArgumentException>();
        await Assert.That(async () => await client.ListConsumerGroupLagAsync(Group, new ListConsumerGroupLagOptions { TimeoutMs = -1 }))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(async () => await admin.ListConsumerGroupLagAsync(new Dictionary<string, ListConsumerGroupOffsetsSpec>
        {
            [Group] = new() { TopicPartitions = [new TopicPartition(Topic, 0), new TopicPartition(Topic, 0)] }
        })).Throws<ArgumentException>();
        await Assert.That((await admin.ListConsumerGroupLagAsync(new Dictionary<string, ListConsumerGroupOffsetsSpec>())).Count).IsEqualTo(0);
    }

    [Test]
    public async Task Lag_ExtensionRejectsClientsWithoutTheCapability()
    {
        IAdminClient client = Substitute.For<IAdminClient>();
        await Assert.That(async () => await client.ListConsumerGroupLagAsync(Group)).Throws<NotSupportedException>();
    }

    private static (AdminClient Admin, IKafkaConnection Connection) CreateAdmin()
    {
        (AdminClient admin, IKafkaConnection connection, IConnectionPool _) = CreateAdminWithPool(OffsetFetchVersion, ownsResources: true);
        SetupFindCoordinator(connection);
        connection.SendAsync<MetadataRequest, MetadataResponse>(Arg.Any<MetadataRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(MetadataResponseFor((Topic, Guid.Parse("00112233-4455-6677-8899-aabbccddeeff")))));
        return (admin, connection);
    }

    private static void SetupOffsetFetch(
        IKafkaConnection connection,
        Dictionary<string, (string Topic, int Partition, long Offset)[]> committed,
        Dictionary<string, ErrorCode>? groupErrors = null,
        ErrorCode partitionError = ErrorCode.None)
    {
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(Arg.Any<OffsetFetchRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call => ValueTask.FromResult(new OffsetFetchResponse
            {
                Groups = call.ArgAt<OffsetFetchRequest>(0).Groups!.Select(group =>
                {
                    ErrorCode groupError = groupErrors?.GetValueOrDefault(group.GroupId) ?? ErrorCode.None;
                    return new OffsetFetchResponseGroup
                    {
                        GroupId = group.GroupId,
                        ErrorCode = groupError,
                        Topics = groupError != ErrorCode.None
                            ? []
                            : committed[group.GroupId].GroupBy(static offset => offset.Topic).Select(topic => new OffsetFetchResponseTopic
                            {
                                Name = topic.Key,
                                Partitions = topic.Select(offset => new OffsetFetchResponsePartition
                                {
                                    PartitionIndex = offset.Partition,
                                    CommittedOffset = partitionError == ErrorCode.None ? offset.Offset : -1,
                                    CommittedLeaderEpoch = -1,
                                    ErrorCode = partitionError
                                }).ToArray()
                            }).ToArray()
                    };
                }).ToArray()
            }));
    }

    private static List<ListOffsetsRequest> SetupListOffsets(
        IKafkaConnection connection,
        Dictionary<int, long> endOffsets,
        Dictionary<int, ErrorCode>? partitionErrors = null)
    {
        var requests = new List<ListOffsetsRequest>();
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(Arg.Any<ListOffsetsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                ListOffsetsRequest request = call.ArgAt<ListOffsetsRequest>(0);
                requests.Add(request);
                return ValueTask.FromResult(new ListOffsetsResponse
                {
                    Topics = request.Topics.Select(topic => new ListOffsetsResponseTopic
                    {
                        Name = topic.Name,
                        Partitions = topic.Partitions.Select(partition => new ListOffsetsResponsePartition
                        {
                            PartitionIndex = partition.PartitionIndex,
                            ErrorCode = partitionErrors?.GetValueOrDefault(partition.PartitionIndex) ?? ErrorCode.None,
                            Offset = endOffsets.GetValueOrDefault(partition.PartitionIndex, -1),
                            LeaderEpoch = 0
                        }).ToArray()
                    }).ToArray()
                });
            });
        return requests;
    }
}
