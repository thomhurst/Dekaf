using Dekaf.Metadata;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;

namespace Dekaf.Tests.Unit.Metadata;

public sealed class ClusterMetadataTests
{
    #region Initial State

    [Test]
    public async Task NewClusterMetadata_ClusterId_IsNull()
    {
        var metadata = new ClusterMetadata();
        await Assert.That(metadata.ClusterId).IsNull();
    }

    [Test]
    public async Task NewClusterMetadata_ControllerId_IsNegativeOne()
    {
        var metadata = new ClusterMetadata();
        await Assert.That(metadata.ControllerId).IsEqualTo(-1);
    }

    [Test]
    public async Task NewClusterMetadata_GetBrokers_ReturnsEmpty()
    {
        var metadata = new ClusterMetadata();
        await Assert.That(metadata.GetBrokers()).Count().IsEqualTo(0);
    }

    [Test]
    public async Task NewClusterMetadata_GetTopics_ReturnsEmpty()
    {
        var metadata = new ClusterMetadata();
        await Assert.That(metadata.GetTopics()).Count().IsEqualTo(0);
    }

    #endregion

    #region Update

    [Test]
    public async Task Update_SetsClusterId()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponse(clusterId: "test-cluster"));

        await Assert.That(metadata.ClusterId).IsEqualTo("test-cluster");
    }

    [Test]
    public async Task Update_SetsControllerId()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponse(controllerId: 42));

        await Assert.That(metadata.ControllerId).IsEqualTo(42);
    }

    [Test]
    public async Task Update_SetsLastRefreshed()
    {
        var metadata = new ClusterMetadata();
        DateTimeOffset before = DateTimeOffset.UtcNow;
        metadata.Update(CreateMetadataResponse());
        DateTimeOffset after = DateTimeOffset.UtcNow;

        await Assert.That(metadata.LastRefreshed).IsGreaterThanOrEqualTo(before);
        await Assert.That(metadata.LastRefreshed).IsLessThanOrEqualTo(after);
    }

    #endregion

    #region GetBroker

    [Test]
    public async Task GetBroker_ExistingBroker_ReturnsBroker()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponse());

        BrokerNode? broker = metadata.GetBroker(1);

        await Assert.That(broker).IsNotNull();
        await Assert.That(broker!.NodeId).IsEqualTo(1);
        await Assert.That(broker.Host).IsEqualTo("broker1");
        await Assert.That(broker.Port).IsEqualTo(9092);
    }

    [Test]
    public async Task GetBroker_NonExistentBroker_ReturnsNull()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponse());

        BrokerNode? broker = metadata.GetBroker(999);

        await Assert.That(broker).IsNull();
    }

    #endregion

    #region GetBrokers

    [Test]
    public async Task GetBrokers_ReturnsAllBrokers()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponse());

        IReadOnlyList<BrokerNode> brokers = metadata.GetBrokers();

        await Assert.That(brokers).Count().IsEqualTo(3);
    }

    #endregion

    #region GetTopic by Name

    [Test]
    public async Task GetTopic_ByName_ExistingTopic_ReturnsTopic()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponse());

        TopicInfo? topic = metadata.GetTopic("test-topic");

        await Assert.That(topic).IsNotNull();
        await Assert.That(topic!.Name).IsEqualTo("test-topic");
    }

    [Test]
    public async Task GetTopic_ByName_NonExistentTopic_ReturnsNull()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponse());

        TopicInfo? topic = metadata.GetTopic("nonexistent");

        await Assert.That(topic).IsNull();
    }

    [Test]
    public async Task GetTopic_ByName_ReturnsCorrectPartitions()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponse());

        TopicInfo? topic = metadata.GetTopic("test-topic");

        await Assert.That(topic!.Partitions).Count().IsEqualTo(3);
        await Assert.That(topic.PartitionCount).IsEqualTo(3);
    }

    #endregion

    #region GetTopic by ID

    [Test]
    public async Task GetTopic_ById_ExistingTopic_ReturnsTopic()
    {
        var topicId = Guid.NewGuid();
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponse(topicId: topicId));

        TopicInfo? topic = metadata.GetTopic(topicId);

        await Assert.That(topic).IsNotNull();
        await Assert.That(topic!.TopicId).IsEqualTo(topicId);
    }

    [Test]
    public async Task GetTopic_ById_NonExistentId_ReturnsNull()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponse());

        TopicInfo? topic = metadata.GetTopic(Guid.NewGuid());

        await Assert.That(topic).IsNull();
    }

    [Test]
    public async Task GetTopic_ById_EmptyGuid_ReturnsNull()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponse());

        TopicInfo? topic = metadata.GetTopic(Guid.Empty);

        await Assert.That(topic).IsNull();
    }

    [Test]
    public async Task MergeUpdate_TopicRecreated_RemovesStaleTopicIdMapping()
    {
        var oldTopicId = Guid.NewGuid();
        var newTopicId = Guid.NewGuid();
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponse(topicId: oldTopicId));

        metadata.Update(CreateMetadataResponse(
            topicId: newTopicId,
            partition0LeaderId: 2,
            partition0LeaderEpoch: 1), mergeTopics: true);

        await Assert.That(metadata.GetTopic(oldTopicId)).IsNull();
        await Assert.That(metadata.GetTopic(newTopicId)?.Name).IsEqualTo("test-topic");
        await Assert.That(metadata.GetTopic("test-topic")?.TopicId).IsEqualTo(newTopicId);
        await Assert.That(metadata.GetTopic("test-topic")?.Partitions[0].LeaderId).IsEqualTo(2);
        await Assert.That(metadata.GetTopic("test-topic")?.Partitions[0].LeaderEpoch).IsEqualTo(1);
    }

    #endregion

    #region GetTopics

    [Test]
    public async Task GetTopics_ReturnsAllTopics()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponseMultipleTopics());

        IReadOnlyList<TopicInfo> topics = metadata.GetTopics();

        await Assert.That(topics).Count().IsEqualTo(2);
    }

    #endregion

    #region GetPartitionLeader

    [Test]
    public async Task GetPartitionLeader_ValidPartition_ReturnsBroker()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponse());

        BrokerNode? leader = metadata.GetPartitionLeader("test-topic", 0);

        await Assert.That(leader).IsNotNull();
        await Assert.That(leader!.NodeId).IsEqualTo(1);
    }

    [Test]
    public async Task GetPartitionLeader_NonExistentTopic_ReturnsNull()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponse());

        BrokerNode? leader = metadata.GetPartitionLeader("nonexistent", 0);

        await Assert.That(leader).IsNull();
    }

    [Test]
    public async Task GetPartitionLeader_NonExistentPartition_ReturnsNull()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponse());

        BrokerNode? leader = metadata.GetPartitionLeader("test-topic", 999);

        await Assert.That(leader).IsNull();
    }

    [Test]
    public async Task GetPartitionLeader_LeaderBrokerNotInCluster_ReturnsNull()
    {
        var metadata = new ClusterMetadata();
        // Create response where partition leader ID doesn't match any broker
        var response = new MetadataResponse
        {
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "broker1", Port = 9092 }],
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
                            LeaderId = 999, // Not in brokers
                            ReplicaNodes = [999],
                            IsrNodes = [999]
                        }
                    ]
                }
            ]
        };
        metadata.Update(response);

        BrokerNode? leader = metadata.GetPartitionLeader("test-topic", 0);

        await Assert.That(leader).IsNull();
    }

    [Test]
    public async Task TryUpdatePartitionLeader_NewerEpoch_UpdatesLeaderAndEndpoint()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponse());

        bool updated = metadata.TryUpdatePartitionLeader(
            "test-topic",
            partition: 0,
            leaderId: 4,
            leaderEpoch: 6,
            new BrokerNode { NodeId = 4, Host = "broker4", Port = 9094, Rack = "rack-b" });

        BrokerNode? leader = metadata.GetPartitionLeader("test-topic", 0);
        PartitionInfo? partition = metadata.GetPartitionInfo("test-topic", 0);

        await Assert.That(updated).IsTrue();
        await Assert.That(leader).IsNotNull();
        await Assert.That(leader!.NodeId).IsEqualTo(4);
        await Assert.That(leader.Host).IsEqualTo("broker4");
        await Assert.That(leader.Port).IsEqualTo(9094);
        await Assert.That(leader.Rack).IsEqualTo("rack-b");
        await Assert.That(partition!.LeaderEpoch).IsEqualTo(6);
    }

    [Test]
    public async Task TryUpdatePartitionLeader_StaleEpoch_DoesNotUpdateLeader()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponse());

        bool updated = metadata.TryUpdatePartitionLeader(
            "test-topic",
            partition: 0,
            leaderId: 2,
            leaderEpoch: 4,
            new BrokerNode { NodeId = 2, Host = "broker2", Port = 9092 });

        BrokerNode? leader = metadata.GetPartitionLeader("test-topic", 0);
        PartitionInfo? partition = metadata.GetPartitionInfo("test-topic", 0);

        await Assert.That(updated).IsFalse();
        await Assert.That(leader!.NodeId).IsEqualTo(1);
        await Assert.That(partition!.LeaderEpoch).IsEqualTo(5);
    }

    [Test]
    public async Task Update_StaleLeaderEpoch_DoesNotOverwriteInlineLeader()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponse());
        metadata.TryUpdatePartitionLeader(
            "test-topic",
            partition: 0,
            leaderId: 4,
            leaderEpoch: 6,
            new BrokerNode { NodeId = 4, Host = "broker4", Port = 9094 });

        metadata.Update(CreateMetadataResponse());

        BrokerNode? leader = metadata.GetPartitionLeader("test-topic", 0);
        PartitionInfo? partition = metadata.GetPartitionInfo("test-topic", 0);

        await Assert.That(leader).IsNotNull();
        await Assert.That(leader!.NodeId).IsEqualTo(4);
        await Assert.That(leader.Host).IsEqualTo("broker4");
        await Assert.That(partition!.LeaderEpoch).IsEqualTo(6);
    }

    [Test]
    public async Task Update_UnknownLeaderEpoch_DoesNotOverwriteInlineLeader()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponse());
        metadata.TryUpdatePartitionLeader(
            "test-topic",
            partition: 0,
            leaderId: 4,
            leaderEpoch: 6,
            new BrokerNode { NodeId = 4, Host = "broker4", Port = 9094 });

        metadata.Update(CreateMetadataResponse(partition0LeaderId: 1, partition0LeaderEpoch: -1));

        BrokerNode? leader = metadata.GetPartitionLeader("test-topic", 0);
        PartitionInfo? partition = metadata.GetPartitionInfo("test-topic", 0);

        await Assert.That(leader).IsNotNull();
        await Assert.That(leader!.NodeId).IsEqualTo(4);
        await Assert.That(partition!.LeaderEpoch).IsEqualTo(6);
    }

    [Test]
    [Arguments(5)]
    [Arguments(-1)]
    public async Task Update_LeaderlessAtCachedOrUnknownEpoch_KeepsLeaderAndRecordsLeaderless(int leaderEpoch)
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponse());

        metadata.Update(CreateMetadataResponse(partition0LeaderId: -1, partition0LeaderEpoch: leaderEpoch));

        PartitionInfo? partition = metadata.GetPartitionInfo("test-topic", 0);
        await Assert.That(partition!.LeaderId).IsEqualTo(1);
        await Assert.That(partition.LeaderEpoch).IsEqualTo(5);
        await Assert.That(metadata.GetPartitionLeader("test-topic", 0)!.NodeId).IsEqualTo(1);
        await Assert.That(partition.LatestRefreshReportedNoLeader).IsTrue();
        await Assert.That(metadata.GetPartitionInfo("test-topic", 1)!.LatestRefreshReportedNoLeader).IsFalse();

        metadata.Update(CreateMetadataResponse());

        await Assert.That(metadata.GetPartitionInfo("test-topic", 0)!.LatestRefreshReportedNoLeader).IsFalse();
    }

    [Test]
    public async Task Update_StaleLeaderEpochWithLeader_DoesNotRecordLeaderless()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponse());

        metadata.Update(CreateMetadataResponse(partition0LeaderId: 2, partition0LeaderEpoch: 4));

        PartitionInfo? partition = metadata.GetPartitionInfo("test-topic", 0);
        await Assert.That(partition!.LeaderId).IsEqualTo(1);
        await Assert.That(partition.LatestRefreshReportedNoLeader).IsFalse();
    }

    [Test]
    public async Task GetPartitionInfo_HighPartitionIndex_ReturnsPartition()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateLargePartitionMetadataResponse(partitionCount: 1024));

        PartitionInfo? partition = metadata.GetPartitionInfo("large-topic", 1023);

        await Assert.That(partition).IsNotNull();
        await Assert.That(partition!.PartitionIndex).IsEqualTo(1023);
        await Assert.That(partition.LeaderId).IsEqualTo(2);
    }

    [Test]
    public async Task GetPartitionLeader_HighPartitionIndex_ReturnsBroker()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateLargePartitionMetadataResponse(partitionCount: 1024));

        BrokerNode? leader = metadata.GetPartitionLeader("large-topic", 1023);

        await Assert.That(leader).IsNotNull();
        await Assert.That(leader!.NodeId).IsEqualTo(2);
    }

    [Test]
    public async Task GetPartitionInfo_UpdateRefreshesIndex()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateLargePartitionMetadataResponse(partitionCount: 1024));
        await Assert.That(metadata.GetPartitionInfo("large-topic", 1023)).IsNotNull();

        metadata.Update(CreateLargePartitionMetadataResponse(partitionCount: 8));

        await Assert.That(metadata.GetPartitionInfo("large-topic", 1023)).IsNull();
        await Assert.That(metadata.GetPartitionInfo("large-topic", 7)).IsNotNull();
    }

    #endregion

    #region GetPartitionsForBroker

    [Test]
    public async Task GetPartitionsForBroker_ReturnsCorrectPartitions()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponse());

        IReadOnlyList<TopicPartition> partitions = metadata.GetPartitionsForBroker(1);

        await Assert.That(partitions).Count().IsEqualTo(1);
        await Assert.That(partitions[0].Topic).IsEqualTo("test-topic");
        await Assert.That(partitions[0].Partition).IsEqualTo(0);
    }

    [Test]
    public async Task GetPartitionsForBroker_NonExistentBroker_ReturnsEmpty()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponse());

        IReadOnlyList<TopicPartition> partitions = metadata.GetPartitionsForBroker(999);

        await Assert.That(partitions).Count().IsEqualTo(0);
    }

    [Test]
    public async Task GetPartitionsForBroker_MultipleTopics_ReturnsAllPartitions()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponseMultipleTopics());

        // Both topics have partition 0 led by broker 1
        IReadOnlyList<TopicPartition> partitions = metadata.GetPartitionsForBroker(1);

        await Assert.That(partitions).Count().IsEqualTo(2);
    }

    [Test]
    public async Task GetPartitionsForBroker_EmptyMetadata_ReturnsEmpty()
    {
        var metadata = new ClusterMetadata();

        IReadOnlyList<TopicPartition> partitions = metadata.GetPartitionsForBroker(1);

        await Assert.That(partitions).Count().IsEqualTo(0);
    }

    [Test]
    public async Task GetPartitionsForBroker_UpdateRefreshesIndex()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateMetadataResponse());

        // Broker 1 initially leads partition 0
        await Assert.That(metadata.GetPartitionsForBroker(1)).Count().IsEqualTo(1);

        // Update so broker 1 now leads all 3 partitions
        metadata.Update(new MetadataResponse
        {
            ClusterId = "test-cluster",
            ControllerId = 1,
            Brokers =
            [
                new BrokerMetadata { NodeId = 1, Host = "broker1", Port = 9092 },
            ],
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = "test-topic",
                    Partitions =
                    [
                        new PartitionMetadata { ErrorCode = ErrorCode.None, PartitionIndex = 0, LeaderId = 1, LeaderEpoch = 6, ReplicaNodes = [1], IsrNodes = [1] },
                        new PartitionMetadata { ErrorCode = ErrorCode.None, PartitionIndex = 1, LeaderId = 1, LeaderEpoch = 6, ReplicaNodes = [1], IsrNodes = [1] },
                        new PartitionMetadata { ErrorCode = ErrorCode.None, PartitionIndex = 2, LeaderId = 1, LeaderEpoch = 6, ReplicaNodes = [1], IsrNodes = [1] },
                    ]
                }
            ]
        });

        await Assert.That(metadata.GetPartitionsForBroker(1)).Count().IsEqualTo(3);
        // Old broker 2 and 3 no longer lead any partitions
        await Assert.That(metadata.GetPartitionsForBroker(2)).Count().IsEqualTo(0);
    }

    [Test]
    public async Task GetPartitionsForRack_UpdateRefreshesIndex()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(new MetadataResponse
        {
            Brokers =
            [
                new BrokerMetadata { NodeId = 1, Host = "broker1", Port = 9092, Rack = "rack-a" },
                new BrokerMetadata { NodeId = 2, Host = "broker2", Port = 9092, Rack = "rack-b" },
            ],
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = "rack-topic",
                    Partitions =
                    [
                        new PartitionMetadata { ErrorCode = ErrorCode.None, PartitionIndex = 0, LeaderId = 1, ReplicaNodes = [1], IsrNodes = [1] },
                        new PartitionMetadata { ErrorCode = ErrorCode.None, PartitionIndex = 1, LeaderId = 2, ReplicaNodes = [2], IsrNodes = [2] },
                        new PartitionMetadata { ErrorCode = ErrorCode.None, PartitionIndex = 2, LeaderId = 1, ReplicaNodes = [1], IsrNodes = [1] },
                    ]
                }
            ]
        });

        await Assert.That(metadata.GetPartitionsForRack("rack-topic", "rack-a", 3)).IsEquivalentTo([0, 2]);
        await Assert.That(metadata.GetPartitionsForRack("rack-topic", "rack-b", 3)).IsEquivalentTo([1]);
        await Assert.That(metadata.GetPartitionsForRack("rack-topic", "rack-a", 2)).IsEmpty();

        metadata.Update(new MetadataResponse
        {
            Brokers =
            [
                new BrokerMetadata { NodeId = 1, Host = "broker1", Port = 9092, Rack = "rack-b" },
                new BrokerMetadata { NodeId = 2, Host = "broker2", Port = 9092, Rack = "rack-a" },
            ],
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = "rack-topic",
                    Partitions =
                    [
                        new PartitionMetadata { ErrorCode = ErrorCode.None, PartitionIndex = 0, LeaderId = 1, ReplicaNodes = [1], IsrNodes = [1] },
                        new PartitionMetadata { ErrorCode = ErrorCode.None, PartitionIndex = 1, LeaderId = 2, ReplicaNodes = [2], IsrNodes = [2] },
                        new PartitionMetadata { ErrorCode = ErrorCode.None, PartitionIndex = 2, LeaderId = 1, ReplicaNodes = [1], IsrNodes = [1] },
                    ]
                }
            ]
        });

        await Assert.That(metadata.GetPartitionsForRack("rack-topic", "rack-a", 3)).IsEquivalentTo([1]);
        await Assert.That(metadata.GetPartitionsForRack("rack-topic", "rack-b", 3)).IsEquivalentTo([0, 2]);
    }

    [Test]
    public async Task GetAvailablePartitions_ExcludesPartitionsWithoutKnownLeader()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateLeaderResponse(1, -1, 9, 1));

        await Assert.That(metadata.GetAvailablePartitions("leader-topic", 4)).IsEquivalentTo([0, 3]);
        await Assert.That(metadata.GetAvailablePartitions("leader-topic", 3)).IsEmpty();
        await Assert.That(metadata.GetAvailablePartitions("unknown-topic", 4)).IsEmpty();
    }

    [Test]
    public async Task GetAvailablePartitions_IgnoresOutOfRangePartitionIndex()
    {
        var metadata = new ClusterMetadata();
        PartitionMetadata[] partitions = CreateLeaderPartitions(1, 1);
        partitions[1] = new PartitionMetadata
        {
            ErrorCode = ErrorCode.None,
            PartitionIndex = 5,
            LeaderId = 1,
            ReplicaNodes = [1],
            IsrNodes = [1]
        };
        metadata.Update(CreateLeaderResponse(partitions));

        await Assert.That(metadata.GetAvailablePartitions("leader-topic", 2)).IsEquivalentTo([0]);
        await Assert.That(metadata.GetPartitionsForRack("leader-topic", "rack-a", 2)).IsEquivalentTo([0]);
    }

    [Test]
    public async Task GetAvailablePartitions_AllOrNoLeaders_ReturnsEmpty()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateLeaderResponse(1, 1));
        await Assert.That(metadata.GetAvailablePartitions("leader-topic", 2)).IsEmpty();

        metadata.Update(CreateLeaderResponse(-1, -1));
        await Assert.That(metadata.GetAvailablePartitions("leader-topic", 2)).IsEmpty();
    }

    [Test]
    public async Task GetAvailablePartitions_LeaderUpdateRefreshesIndex()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateLeaderResponse(1, -1, 1));
        await Assert.That(metadata.GetAvailablePartitions("leader-topic", 3)).IsEquivalentTo([0, 2]);

        await Assert.That(metadata.TryUpdatePartitionLeader("leader-topic", 1, leaderId: 1, leaderEpoch: 1, leaderEndpoint: null)).IsTrue();

        await Assert.That(metadata.GetAvailablePartitions("leader-topic", 3)).IsEmpty();
    }

    [Test]
    public async Task LeaderIndex_IsBuiltLazilyOncePerSnapshot()
    {
        var metadata = new ClusterMetadata();
        metadata.Update(CreateLeaderResponse(1, -1));
        ClusterMetadataSnapshot snapshot = metadata.CaptureSnapshot();

        await Assert.That(snapshot.HasLeaderIndexCacheForTest).IsFalse();

        TopicLeaderIndex? first = snapshot.GetLeaderIndex("leader-topic");
        TopicLeaderIndex? second = snapshot.GetLeaderIndex("leader-topic");

        await Assert.That(snapshot.HasLeaderIndexCacheForTest).IsTrue();
        await Assert.That(first).IsNotNull();
        await Assert.That(second).IsSameReferenceAs(first);
        await Assert.That(first!.IsPartitionsByRackBuiltForTest).IsFalse();

        Dictionary<string, int[]> partitionsByRack = first.PartitionsByRack;

        await Assert.That(first.IsPartitionsByRackBuiltForTest).IsTrue();
        await Assert.That(first.PartitionsByRack).IsSameReferenceAs(partitionsByRack);
        await Assert.That(snapshot.GetLeaderIndex("unknown-topic")).IsNull();
    }

    private static MetadataResponse CreateLeaderResponse(params int[] leaderIds)
    {
        return CreateLeaderResponse(CreateLeaderPartitions(leaderIds));
    }

    private static PartitionMetadata[] CreateLeaderPartitions(params int[] leaderIds)
    {
        var partitions = new PartitionMetadata[leaderIds.Length];
        for (int i = 0; i < leaderIds.Length; i++)
        {
            partitions[i] = new PartitionMetadata
            {
                ErrorCode = ErrorCode.None,
                PartitionIndex = i,
                LeaderId = leaderIds[i],
                ReplicaNodes = [1],
                IsrNodes = [1]
            };
        }

        return partitions;
    }

    private static MetadataResponse CreateLeaderResponse(PartitionMetadata[] partitions)
    {
        return new MetadataResponse
        {
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "broker1", Port = 9092, Rack = "rack-a" }],
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = "leader-topic",
                    Partitions = partitions
                }
            ]
        };
    }

    #endregion

    #region Update Replaces Previous State

    [Test]
    public async Task Update_ReplacesAllPreviousData()
    {
        var metadata = new ClusterMetadata();

        // First update
        metadata.Update(CreateMetadataResponse(clusterId: "cluster-1"));
        await Assert.That(metadata.ClusterId).IsEqualTo("cluster-1");
        await Assert.That(metadata.GetBrokers()).Count().IsEqualTo(3);

        // Second update with different data
        metadata.Update(new MetadataResponse
        {
            ClusterId = "cluster-2",
            ControllerId = 10,
            Brokers = [new BrokerMetadata { NodeId = 10, Host = "new-broker", Port = 9093 }],
            Topics = []
        });

        await Assert.That(metadata.ClusterId).IsEqualTo("cluster-2");
        await Assert.That(metadata.ControllerId).IsEqualTo(10);
        await Assert.That(metadata.GetBrokers()).Count().IsEqualTo(1);
        await Assert.That(metadata.GetTopics()).Count().IsEqualTo(0);
        await Assert.That(metadata.GetBroker(1)).IsNull(); // Old broker gone
    }

    #endregion

    #region Merge Update

    [Test]
    public async Task MergeUpdate_PreservesExistingTopics()
    {
        var metadata = new ClusterMetadata();

        // Initial full update with topic-a and topic-b
        metadata.Update(CreateMetadataResponseMultipleTopics());
        await Assert.That(metadata.GetTopics()).Count().IsEqualTo(2);
        await Assert.That(metadata.GetTopic("topic-a")).IsNotNull();
        await Assert.That(metadata.GetTopic("topic-b")).IsNotNull();

        // Merge update with only topic-c — topic-a and topic-b should be preserved
        metadata.Update(new MetadataResponse
        {
            ClusterId = "test-cluster",
            ControllerId = 1,
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "broker1", Port = 9092 }],
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = "topic-c",
                    Partitions =
                    [
                        new PartitionMetadata { ErrorCode = ErrorCode.None, PartitionIndex = 0, LeaderId = 1, ReplicaNodes = [1], IsrNodes = [1] }
                    ]
                }
            ]
        }, mergeTopics: true);

        await Assert.That(metadata.GetTopics()).Count().IsEqualTo(3);
        await Assert.That(metadata.GetTopic("topic-a")).IsNotNull();
        await Assert.That(metadata.GetTopic("topic-b")).IsNotNull();
        await Assert.That(metadata.GetTopic("topic-c")).IsNotNull();
    }

    [Test]
    public async Task MergeUpdate_OverwritesUpdatedTopic()
    {
        var metadata = new ClusterMetadata();

        // Initial update with topic-a (3 partitions)
        metadata.Update(CreateMetadataResponse());
        TopicInfo? topic = metadata.GetTopic("test-topic");
        await Assert.That(topic).IsNotNull();
        await Assert.That(topic!.PartitionCount).IsEqualTo(3);

        // Merge update with test-topic having 1 partition — should overwrite
        metadata.Update(new MetadataResponse
        {
            ClusterId = "test-cluster",
            ControllerId = 1,
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "broker1", Port = 9092 }],
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = "test-topic",
                    Partitions =
                    [
                        new PartitionMetadata { ErrorCode = ErrorCode.None, PartitionIndex = 0, LeaderId = 1, ReplicaNodes = [1], IsrNodes = [1] }
                    ]
                }
            ]
        }, mergeTopics: true);

        topic = metadata.GetTopic("test-topic");
        await Assert.That(topic).IsNotNull();
        await Assert.That(topic!.PartitionCount).IsEqualTo(1);
    }

    [Test]
    public async Task FullUpdate_ReplacesAllTopics()
    {
        var metadata = new ClusterMetadata();

        // Initial update with topic-a and topic-b
        metadata.Update(CreateMetadataResponseMultipleTopics());
        await Assert.That(metadata.GetTopics()).Count().IsEqualTo(2);

        // Full update (mergeTopics: false) with only topic-c — previous topics should be gone
        metadata.Update(new MetadataResponse
        {
            ClusterId = "test-cluster",
            ControllerId = 1,
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "broker1", Port = 9092 }],
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = "topic-c",
                    Partitions =
                    [
                        new PartitionMetadata { ErrorCode = ErrorCode.None, PartitionIndex = 0, LeaderId = 1, ReplicaNodes = [1], IsrNodes = [1] }
                    ]
                }
            ]
        }, mergeTopics: false);

        await Assert.That(metadata.GetTopics()).Count().IsEqualTo(1);
        await Assert.That(metadata.GetTopic("topic-a")).IsNull();
        await Assert.That(metadata.GetTopic("topic-b")).IsNull();
        await Assert.That(metadata.GetTopic("topic-c")).IsNotNull();
    }

    [Test]
    public async Task MergeUpdate_UpdatesPartitionsByBrokerIndex()
    {
        var metadata = new ClusterMetadata();

        // Initial update: broker 1 leads test-topic partition 0
        metadata.Update(CreateMetadataResponse());
        IReadOnlyList<TopicPartition> partitions = metadata.GetPartitionsForBroker(1);
        await Assert.That(partitions).Count().IsEqualTo(1); // test-topic p0

        // Merge in topic-new also led by broker 1
        metadata.Update(new MetadataResponse
        {
            ClusterId = "test-cluster",
            ControllerId = 1,
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "broker1", Port = 9092 }],
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = "topic-new",
                    Partitions =
                    [
                        new PartitionMetadata { ErrorCode = ErrorCode.None, PartitionIndex = 0, LeaderId = 1, ReplicaNodes = [1], IsrNodes = [1] }
                    ]
                }
            ]
        }, mergeTopics: true);

        // Broker 1 should now lead partitions from both topics
        partitions = metadata.GetPartitionsForBroker(1);
        await Assert.That(partitions).Count().IsEqualTo(2);
    }

    #endregion

    #region Helpers

    private static MetadataResponse CreateMetadataResponse(
        string? clusterId = "test-cluster",
        int controllerId = 1,
        Guid topicId = default,
        int partition0LeaderId = 1,
        int partition0LeaderEpoch = 5)
    {
        return new MetadataResponse
        {
            ClusterId = clusterId,
            ControllerId = controllerId,
            Brokers =
            [
                new BrokerMetadata { NodeId = 1, Host = "broker1", Port = 9092 },
                new BrokerMetadata { NodeId = 2, Host = "broker2", Port = 9092 },
                new BrokerMetadata { NodeId = 3, Host = "broker3", Port = 9092, Rack = "rack-a" }
            ],
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = "test-topic",
                    TopicId = topicId,
                    Partitions =
                    [
                        new PartitionMetadata
                        {
                            ErrorCode = ErrorCode.None,
                            PartitionIndex = 0,
                            LeaderId = partition0LeaderId,
                            LeaderEpoch = partition0LeaderEpoch,
                            ReplicaNodes = [1, 2, 3],
                            IsrNodes = [1, 2, 3]
                        },
                        new PartitionMetadata
                        {
                            ErrorCode = ErrorCode.None,
                            PartitionIndex = 1,
                            LeaderId = 2,
                            LeaderEpoch = 5,
                            ReplicaNodes = [1, 2, 3],
                            IsrNodes = [1, 2]
                        },
                        new PartitionMetadata
                        {
                            ErrorCode = ErrorCode.None,
                            PartitionIndex = 2,
                            LeaderId = 3,
                            LeaderEpoch = 5,
                            ReplicaNodes = [1, 2, 3],
                            IsrNodes = [1, 2, 3]
                        }
                    ]
                }
            ]
        };
    }

    private static MetadataResponse CreateMetadataResponseMultipleTopics()
    {
        return new MetadataResponse
        {
            ClusterId = "test-cluster",
            ControllerId = 1,
            Brokers =
            [
                new BrokerMetadata { NodeId = 1, Host = "broker1", Port = 9092 }
            ],
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = "topic-a",
                    Partitions =
                    [
                        new PartitionMetadata { ErrorCode = ErrorCode.None, PartitionIndex = 0, LeaderId = 1, ReplicaNodes = [1], IsrNodes = [1] }
                    ]
                },
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = "topic-b",
                    Partitions =
                    [
                        new PartitionMetadata { ErrorCode = ErrorCode.None, PartitionIndex = 0, LeaderId = 1, ReplicaNodes = [1], IsrNodes = [1] }
                    ]
                }
            ]
        };
    }

    private static MetadataResponse CreateLargePartitionMetadataResponse(int partitionCount)
    {
        var partitions = new List<PartitionMetadata>(partitionCount);
        for (int i = 0; i < partitionCount; i++)
        {
            partitions.Add(new PartitionMetadata
            {
                ErrorCode = ErrorCode.None,
                PartitionIndex = i,
                LeaderId = i % 2 == 0 ? 1 : 2,
                ReplicaNodes = [1, 2],
                IsrNodes = [1, 2]
            });
        }

        return new MetadataResponse
        {
            ClusterId = "test-cluster",
            ControllerId = 1,
            Brokers =
            [
                new BrokerMetadata { NodeId = 1, Host = "broker1", Port = 9092 },
                new BrokerMetadata { NodeId = 2, Host = "broker2", Port = 9092 }
            ],
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = "large-topic",
                    Partitions = partitions
                }
            ]
        };
    }

    #endregion
}
