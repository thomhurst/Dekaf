using System.Buffers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Serialization;
using Dekaf.Serialization.Routing;
using Dekaf.ShareConsumer;
using Dekaf.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Dekaf.Tests.Unit.Testing;

public sealed class InMemoryKafkaClusterTests
{
    [Test]
    public async Task Constructor_NullOptionsUsesOptionsOverload()
    {
        ArgumentNullException actual = Assert.Throws<ArgumentNullException>(() =>
            _ = new InMemoryKafkaCluster((InMemoryKafkaClusterOptions)null!));

        await Assert.That(actual.ParamName).IsEqualTo("options");
    }

    [Test]
    public async Task AdminFeatures_KeepSupportedAndFinalizedRangesIndependent()
    {
        var cluster = new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions
        {
            SupportedFeatures = new Dictionary<string, FeatureVersionRange>(StringComparer.Ordinal)
            {
                ["metadata.version"] = new(7, 19)
            }
        });
        var admin = new InMemoryAdminClient(cluster);

        FeatureMetadata before = await admin.DescribeFeaturesAsync();
        await admin.UpdateFeaturesAsync(new Dictionary<string, FeatureUpdate>(StringComparer.Ordinal)
        {
            ["metadata.version"] = new() { MaxVersionLevel = 17 }
        });
        FeatureMetadata after = await admin.DescribeFeaturesAsync();

        await Assert.That(before.SupportedFeatures["metadata.version"])
            .IsEqualTo(new FeatureVersionRange(7, 19));
        await Assert.That(before.FinalizedFeatures).IsEmpty();
        await Assert.That(after.SupportedFeatures["metadata.version"])
            .IsEqualTo(new FeatureVersionRange(7, 19));
        await Assert.That(after.FinalizedFeatures["metadata.version"])
            .IsEqualTo(new FeatureVersionRange(17, 17));
        await Assert.That(ReferenceEquals(after.SupportedFeatures, after.FinalizedFeatures)).IsFalse();
    }

    [Test]
    public async Task AdminFeatures_ConcurrentUpdatesPreserveEpochAndState()
    {
        const int UpdateCount = 100;
        var admin = new InMemoryAdminClient(new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions
        {
            SupportedFeatures = Enumerable.Range(0, UpdateCount).ToDictionary(
                static index => $"feature-{index}",
                static _ => new FeatureVersionRange(0, UpdateCount),
                StringComparer.Ordinal)
        }));

        Task[] updates = Enumerable.Range(0, UpdateCount)
            .Select(index => Task.Run(async () =>
            {
                await admin.UpdateFeaturesAsync(new Dictionary<string, FeatureUpdate>
                {
                    [$"feature-{index}"] = new() { MaxVersionLevel = (short)(index + 1) }
                });
                _ = await admin.DescribeFeaturesAsync();
            }))
            .ToArray();
        await Task.WhenAll(updates);

        FeatureMetadata metadata = await admin.DescribeFeaturesAsync();
        await Assert.That(metadata.FinalizedFeaturesEpoch).IsEqualTo(UpdateCount - 1L);
        await Assert.That(metadata.FinalizedFeatures).Count().IsEqualTo(UpdateCount);
    }

    [Test]
    public async Task StreamsGroupManagement_RoundTripsOffsetsAndDeletesGroup()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("input", partitionCount: 2);
        IAdminClient admin = new InMemoryAdminClient(cluster);
        const string GroupId = "streams-app";
        var first = new TopicPartition("input", 0);
        var second = new TopicPartition("input", 1);

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> altered = await admin.AlterStreamsGroupOffsetsAsync(GroupId,
        [
            new TopicPartitionOffset(first.Topic, first.Partition, 42, 7) { Metadata = "checkpoint" },
            new TopicPartitionOffset(second.Topic, second.Partition, 84)
        ]);
        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> listed = await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec>
            {
                [GroupId] = new() { TopicPartitions = [first, second] }
            });

        await Assert.That(altered).Count().IsEqualTo(2);
        await Assert.That(altered[first].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(altered[second].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(listed[GroupId].Offsets[first].Offset).IsEqualTo(42);
        await Assert.That(listed[GroupId].Offsets[first].LeaderEpoch).IsEqualTo(7);
        await Assert.That(listed[GroupId].Offsets[first].Metadata).IsEqualTo("checkpoint");

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> deletedOffsets = await admin.DeleteStreamsGroupOffsetsAsync(GroupId, [first]);
        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> afterOffsetDeletion = await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec> { [GroupId] = new() });

        await Assert.That(deletedOffsets[first].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(afterOffsetDeletion[GroupId].Offsets.ContainsKey(first)).IsFalse();
        await Assert.That(afterOffsetDeletion[GroupId].Offsets[second].Offset).IsEqualTo(84);

        IReadOnlyDictionary<string, DeleteStreamsGroupResult> deletedGroups = await admin.DeleteStreamsGroupsAsync([GroupId]);
        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> afterGroupDeletion = await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec> { [GroupId] = new() });
        IReadOnlyList<GroupListing> groupsAfterDeletion = await admin.ListStreamsGroupsAsync();

        await Assert.That(deletedGroups[GroupId].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(afterGroupDeletion[GroupId].Offsets).IsEmpty();
        await Assert.That(groupsAfterDeletion.Any(group => group.GroupId == GroupId)).IsFalse();
    }

    [Test]
    public async Task StreamsGroupManagement_EmptyAlterDoesNotCreateGroup()
    {
        IAdminClient admin = new InMemoryAdminClient(new InMemoryKafkaCluster());

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> altered = await admin.AlterStreamsGroupOffsetsAsync("empty-streams", []);
        IReadOnlyList<GroupListing> groups = await admin.ListStreamsGroupsAsync();

        await Assert.That(altered).IsEmpty();
        await Assert.That(groups.Any(group => group.GroupId == "empty-streams")).IsFalse();
    }

    [Test]
    public async Task StreamsGroupManagement_DeleteMissingGroupReportsGroupIdNotFound()
    {
        IAdminClient admin = new InMemoryAdminClient(new InMemoryKafkaCluster());
        const string GroupId = "missing-streams";
        var partition = new TopicPartition("input", 0);

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> deletedOffsets = await admin.DeleteStreamsGroupOffsetsAsync(GroupId, [partition]);
        IReadOnlyDictionary<string, DeleteStreamsGroupResult> deletedGroups = await admin.DeleteStreamsGroupsAsync([GroupId]);

        await Assert.That(deletedOffsets[partition].ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
        await Assert.That(deletedGroups[GroupId].ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
    }

    [Test]
    public async Task StreamsGroupManagement_DeletesEmptyGroupWithoutCommittedOffsets()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("input");
        IAdminClient admin = new InMemoryAdminClient(cluster);
        const string GroupId = "empty-streams";
        var partition = new TopicPartition("input", 0);
        await admin.AlterStreamsGroupOffsetsAsync(GroupId, [new TopicPartitionOffset("input", 0, 0)]);
        await admin.DeleteStreamsGroupOffsetsAsync(GroupId, [partition]);

        IReadOnlyList<GroupListing> groupsBeforeDeletion = await admin.ListStreamsGroupsAsync();
        IReadOnlyDictionary<string, DeleteStreamsGroupResult> deletedGroups = await admin.DeleteStreamsGroupsAsync([GroupId]);
        IReadOnlyList<GroupListing> groupsAfterDeletion = await admin.ListStreamsGroupsAsync();

        await Assert.That(groupsBeforeDeletion.Any(group => group.GroupId == GroupId)).IsTrue();
        await Assert.That(deletedGroups[GroupId].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(groupsAfterDeletion.Any(group => group.GroupId == GroupId)).IsFalse();
    }

    [Test]
    public async Task StreamsGroupManagement_DeleteActiveGroupReportsNonEmptyGroup()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("input");
        IAdminClient admin = new InMemoryAdminClient(cluster);
        const string GroupId = "active-streams";
        var partition = new TopicPartition("input", 0);
        _ = await admin.AlterStreamsGroupOffsetsAsync(
            GroupId,
            [new TopicPartitionOffset(partition.Topic, partition.Partition, 42)]);
        await using var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions { GroupId = GroupId });
        consumer.Subscribe("input");

        IReadOnlyDictionary<string, DeleteStreamsGroupResult> activeDeletion = await admin.DeleteStreamsGroupsAsync([GroupId]);
        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> offsetsAfterRejection = await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec>
            {
                [GroupId] = new() { TopicPartitions = [partition] }
            });

        await Assert.That(activeDeletion[GroupId].ErrorCode).IsEqualTo(ErrorCode.NonEmptyGroup);
        await Assert.That(offsetsAfterRejection[GroupId].Offsets[partition].Offset).IsEqualTo(42);

        consumer.Unsubscribe();
        IReadOnlyDictionary<string, DeleteStreamsGroupResult> inactiveDeletion = await admin.DeleteStreamsGroupsAsync([GroupId]);

        await Assert.That(inactiveDeletion[GroupId].ErrorCode).IsEqualTo(ErrorCode.None);
    }

    [Test]
    public async Task DeleteConsumerGroupsAsync_ActiveGroupThrowsAndPreservesOffsets()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("input");
        IAdminClient admin = new InMemoryAdminClient(cluster);
        const string GroupId = "active-classic";
        var partition = new TopicPartition("input", 0);
        _ = await admin.AlterStreamsGroupOffsetsAsync(
            GroupId,
            [new TopicPartitionOffset(partition.Topic, partition.Partition, 42)]);
        await using var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions { GroupId = GroupId });
        consumer.Subscribe("input");

        GroupException? exception = await Assert.ThrowsAsync<GroupException>(async () =>
            await admin.DeleteConsumerGroupsAsync([GroupId]));
        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> offsets = await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec>
            {
                [GroupId] = new() { TopicPartitions = [partition] }
            });

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.NonEmptyGroup);
        await Assert.That(exception.GroupId).IsEqualTo(GroupId);
        await Assert.That(offsets[GroupId].Offsets[partition].Offset).IsEqualTo(42);
    }

    [Test]
    public async Task DeleteConsumerGroupsAsync_MissingGroupThrowsGroupIdNotFound()
    {
        IAdminClient admin = new InMemoryAdminClient(new InMemoryKafkaCluster());

        GroupException? exception = await Assert.ThrowsAsync<GroupException>(async () =>
            await admin.DeleteConsumerGroupsAsync(["missing-classic"]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
        await Assert.That(exception.GroupId).IsEqualTo("missing-classic");
    }

    [Test]
    public async Task DeleteConsumerGroupOffsetsAsync_MissingGroupThrowsGroupIdNotFound()
    {
        IAdminClient admin = new InMemoryAdminClient(new InMemoryKafkaCluster());

        GroupException? exception = await Assert.ThrowsAsync<GroupException>(async () =>
            await admin.DeleteConsumerGroupOffsetsAsync(
                "missing-classic",
                [new TopicPartition("input", 0)]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
        await Assert.That(exception.GroupId).IsEqualTo("missing-classic");
    }

    [Test]
    public async Task DeleteConsumerGroupOffsetsAsync_KnownEmptyGroupSucceeds()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("input");
        IAdminClient admin = new InMemoryAdminClient(cluster);
        await using var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions { GroupId = "empty-classic" });
        consumer.Subscribe("input");
        consumer.Unsubscribe();

        await admin.DeleteConsumerGroupOffsetsAsync(
            "empty-classic",
            [new TopicPartition("input", 0)]);
    }

    [Test]
    public async Task DeleteConsumerGroupsAsync_ContinuesAfterMissingGroup()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("input");
        IAdminClient admin = new InMemoryAdminClient(cluster);
        const string DeletableGroup = "deletable-classic";
        _ = await admin.AlterStreamsGroupOffsetsAsync(
            DeletableGroup,
            [new TopicPartitionOffset("input", 0, 42)]);

        GroupException? exception = await Assert.ThrowsAsync<GroupException>(async () =>
            await admin.DeleteConsumerGroupsAsync(["missing-classic", DeletableGroup]));
        IReadOnlyList<GroupListing> remainingGroups = await admin.ListConsumerGroupsAsync();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
        await Assert.That(exception.GroupId).IsEqualTo("missing-classic");
        await Assert.That(remainingGroups.Any(group => group.GroupId == DeletableGroup)).IsFalse();
    }

    [Test]
    public async Task DeleteConsumerGroupsAsync_DuplicateGroupDeletesOnce()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("input");
        IAdminClient admin = new InMemoryAdminClient(cluster);
        const string GroupId = "deletable-classic";
        _ = await admin.AlterStreamsGroupOffsetsAsync(
            GroupId,
            [new TopicPartitionOffset("input", 0, 42)]);

        await admin.DeleteConsumerGroupsAsync([GroupId, GroupId]);
        IReadOnlyList<GroupListing> remainingGroups = await admin.ListConsumerGroupsAsync();

        await Assert.That(remainingGroups.Any(group => group.GroupId == GroupId)).IsFalse();
    }

    [Test]
    public async Task StreamsGroupManagement_DeleteOffsetsRejectsSubscribedTopicAndPreservesOffsets()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("input", partitionCount: 2);
        IAdminClient admin = new InMemoryAdminClient(cluster);
        const string GroupId = "active-streams";
        var subscribed = new TopicPartition("input", 0);
        var inactive = new TopicPartition("input", 1);
        _ = await admin.AlterStreamsGroupOffsetsAsync(
            GroupId,
            [
                new TopicPartitionOffset(subscribed.Topic, subscribed.Partition, 42),
                new TopicPartitionOffset(inactive.Topic, inactive.Partition, 84)
            ]);
        await using var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions { GroupId = GroupId });
        consumer.Subscribe(subscribed.Topic);

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> deletion = await admin.DeleteStreamsGroupOffsetsAsync(GroupId, [subscribed, inactive]);
        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> offsetsAfterRejection = await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec>
            {
                [GroupId] = new()
            });

        await Assert.That(deletion[subscribed].ErrorCode).IsEqualTo(ErrorCode.GroupSubscribedToTopic);
        await Assert.That(deletion[inactive].ErrorCode).IsEqualTo(ErrorCode.GroupSubscribedToTopic);
        await Assert.That(offsetsAfterRejection[GroupId].Offsets[subscribed].Offset).IsEqualTo(42);
        await Assert.That(offsetsAfterRejection[GroupId].Offsets[inactive].Offset).IsEqualTo(84);

        consumer.Unsubscribe();
        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> inactiveDeletion = await admin.DeleteStreamsGroupOffsetsAsync(GroupId, [subscribed, inactive]);
        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> offsetsAfterDeletion = await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec> { [GroupId] = new() });

        await Assert.That(inactiveDeletion[subscribed].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(inactiveDeletion[inactive].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(offsetsAfterDeletion[GroupId].Offsets).IsEmpty();
    }

    [Test]
    public async Task StreamsGroupManagement_DeleteOffsetsRejectsSubscribedTopicWithoutCommittedOffsets()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("input");
        IAdminClient admin = new InMemoryAdminClient(cluster);
        const string GroupId = "active-streams";
        var partition = new TopicPartition("input", 0);
        await using var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions { GroupId = GroupId });
        consumer.Subscribe("input");

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> deletion = await admin.DeleteStreamsGroupOffsetsAsync(GroupId, [partition]);

        await Assert.That(deletion[partition].ErrorCode).IsEqualTo(ErrorCode.GroupSubscribedToTopic);
    }

    [Test]
    public async Task StreamsGroupManagement_AlterOffsetsRejectsActiveGroupAndPreservesOffsets()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("input");
        IAdminClient admin = new InMemoryAdminClient(cluster);
        const string GroupId = "active-streams";
        var partition = new TopicPartition("input", 0);
        _ = await admin.AlterStreamsGroupOffsetsAsync(
            GroupId,
            [new TopicPartitionOffset(partition.Topic, partition.Partition, 42)]);
        await using var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions { GroupId = GroupId });
        consumer.Subscribe("input");

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> rejected = await admin.AlterStreamsGroupOffsetsAsync(
            GroupId,
            [new TopicPartitionOffset(partition.Topic, partition.Partition, 84)]);
        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> afterRejection = await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec>
            {
                [GroupId] = new() { TopicPartitions = [partition] }
            });

        await Assert.That(rejected[partition].ErrorCode).IsEqualTo(ErrorCode.UnknownMemberId);
        await Assert.That(afterRejection[GroupId].Offsets[partition].Offset).IsEqualTo(42);

        consumer.Unsubscribe();
        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> altered = await admin.AlterStreamsGroupOffsetsAsync(
            GroupId,
            [new TopicPartitionOffset(partition.Topic, partition.Partition, 84)]);

        await Assert.That(altered[partition].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(cluster.GetCommittedOffset(GroupId, partition)).IsEqualTo(84);
    }

    [Test]
    public async Task StreamsGroupManagement_RejectsNegativeOffsets()
    {
        IAdminClient admin = new InMemoryAdminClient(new InMemoryKafkaCluster());

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await admin.AlterStreamsGroupOffsetsAsync(
                "streams-app",
                [new TopicPartitionOffset("input", 0, -1)]));
    }

    [Test]
    public async Task StreamsGroupManagement_AlterOffsetsRejectsUnknownPartitions()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("input");
        IAdminClient admin = new InMemoryAdminClient(cluster);
        const string GroupId = "streams-app";
        var valid = new TopicPartition("input", 0);
        var missingTopic = new TopicPartition("missing", 0);
        var missingPartition = new TopicPartition("input", 1);

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> altered = await admin.AlterStreamsGroupOffsetsAsync(
            GroupId,
            [
                new TopicPartitionOffset(valid.Topic, valid.Partition, 42),
                new TopicPartitionOffset(missingTopic.Topic, missingTopic.Partition, 84),
                new TopicPartitionOffset(missingPartition.Topic, missingPartition.Partition, 126)
            ]);

        await Assert.That(altered[valid].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(altered[missingTopic].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
        await Assert.That(altered[missingPartition].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(cluster.GetCommittedOffset(GroupId, valid)).IsEqualTo(42);
        await Assert.That(cluster.GetCommittedOffset(GroupId, missingTopic)).IsNull();
        await Assert.That(cluster.GetCommittedOffset(GroupId, missingPartition)).IsNull();
    }

    [Test]
    public async Task StreamsGroupManagement_ListOffsetsRejectsUnknownPartitions()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("input");
        IAdminClient admin = new InMemoryAdminClient(cluster);
        var valid = new TopicPartition("input", 0);
        var missingTopic = new TopicPartition("missing", 0);
        var missingPartition = new TopicPartition("input", 1);

        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> listed = await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec>
            {
                ["streams-app"] = new()
                {
                    TopicPartitions = [valid, missingTopic, missingPartition]
                }
            });

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetDescription> offsets = listed["streams-app"].Offsets;
        await Assert.That(offsets[valid].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(offsets[missingTopic].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
        await Assert.That(offsets[missingPartition].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
    }

    [Test]
    public async Task StreamsGroupManagement_DeleteOffsetsRejectsUnknownPartitions()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("input");
        IAdminClient admin = new InMemoryAdminClient(cluster);
        const string GroupId = "streams-app";
        var valid = new TopicPartition("input", 0);
        var missingTopic = new TopicPartition("missing", 0);
        var missingPartition = new TopicPartition("input", 1);
        _ = await admin.AlterStreamsGroupOffsetsAsync(
            GroupId,
            [new TopicPartitionOffset(valid.Topic, valid.Partition, 42)]);

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> deleted = await admin.DeleteStreamsGroupOffsetsAsync(
            GroupId,
            [missingTopic, missingPartition]);

        await Assert.That(deleted[missingTopic].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
        await Assert.That(deleted[missingPartition].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(cluster.GetCommittedOffset(GroupId, valid)).IsEqualTo(42);
    }

    [Test]
    public async Task ProducerConsumer_RoundTripsThroughSerializers()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders", partitionCount: 2);
        var producer = new InMemoryProducer<string, string>(cluster);
        var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "orders-service",
                AutoOffsetReset = AutoOffsetReset.Earliest
            });
        var headers = Headers.Create("trace-id", "abc");

        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = "orders",
            Partition = 1,
            Key = "order-1",
            Value = "created",
            Headers = headers,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(1234)
        });
        consumer.Subscribe("orders");

        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1));

        await Assert.That(metadata.Topic).IsEqualTo("orders");
        await Assert.That(metadata.Partition).IsEqualTo(1);
        await Assert.That(metadata.Offset).IsEqualTo(0);
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Topic).IsEqualTo("orders");
        await Assert.That(result.Value.Partition).IsEqualTo(1);
        await Assert.That(result.Value.Offset).IsEqualTo(0);
        await Assert.That(result.Value.Key).IsEqualTo("order-1");
        await Assert.That(result.Value.Value).IsEqualTo("created");
        await Assert.That(result.Value.Headers.Single().GetValueAsString()).IsEqualTo("abc");
        await Assert.That(result.Value.TimestampMs).IsEqualTo(1234);
    }

    [Test]
    public async Task Producer_PublicRecordHeaderSerializerDecorator_PersistsGeneratedHeader()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders");
        await using var producer = new InMemoryProducer<string, string>(
            cluster,
            Serializers.String,
            new RecordHeaderSerializerDecorator<string>(new RecordHeaderStringSerializer()));
        await using var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "orders-service",
                AutoOffsetReset = AutoOffsetReset.Earliest
            });

        await producer.ProduceAsync("orders", "order-1", "created");
        consumer.Subscribe("orders");
        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1));

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Headers).Count().IsEqualTo(1);
        await Assert.That(result.Value.Headers[0].Key).IsEqualTo("identity");
        await Assert.That(result.Value.Headers[0].GetValueAsString()).IsEqualTo("created");
    }

    [Test]
    public async Task Producer_RecordHeaderSerializerWithReusedCallerHeaders_IsolatesEachRecord()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders");
        await using var producer = new InMemoryProducer<string, string>(
            cluster,
            Serializers.String,
            new RecordHeaderStringSerializer());
        await using var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "orders-service",
                AutoOffsetReset = AutoOffsetReset.Earliest
            });
        var callerHeaders = Headers.Create("trace-id", "abc");

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = "orders",
            Key = "order-1",
            Value = "created",
            Headers = callerHeaders
        });
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = "orders",
            Key = "order-2",
            Value = "updated",
            Headers = callerHeaders
        });
        consumer.Subscribe("orders");

        ConsumeResult<string, string>? first = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1));
        ConsumeResult<string, string>? second = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1));

        await Assert.That(callerHeaders).Count().IsEqualTo(1);
        await Assert.That(callerHeaders[0].Key).IsEqualTo("trace-id");
        await Assert.That(first).IsNotNull();
        await Assert.That(first!.Value.Headers).Count().IsEqualTo(2);
        await Assert.That(first.Value.Headers[1].GetValueAsString()).IsEqualTo("created");
        await Assert.That(second).IsNotNull();
        await Assert.That(second!.Value.Headers).Count().IsEqualTo(2);
        await Assert.That(second.Value.Headers[1].GetValueAsString()).IsEqualTo("updated");
    }

    [Test]
    public async Task Consumer_HeaderRoutingDeserializerUsesCallerOwnedHeaders()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        var headerRouter = new HeaderRoutingDeserializer<string>(
            "event-type",
            new PrefixDeserializer("fallback"),
            new HeaderDeserializerRoute<string>(
                "created"u8.ToArray(),
                new PrefixDeserializer("created")));
        TopicRoutingDeserializer<string> router = new TopicRoutingDeserializer<string>()
            .Register("events", headerRouter)
            .Freeze();
        var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new HeaderPresenceDeserializer(),
            router,
            new InMemoryConsumerOptions { GroupId = "group", AutoOffsetReset = AutoOffsetReset.Earliest });

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = "events",
            Key = "key",
            Value = "payload",
            Headers = Headers.Create("event-type", "created")
        });
        consumer.Subscribe("events");

        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1));

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Key).IsEqualTo("no-headers");
        await Assert.That(result.Value.Value).IsEqualTo("created:payload");
        await Assert.That(result.Value.Headers).Count().IsEqualTo(1);
        await Assert.That(result.Value.Headers[0].Key).IsEqualTo("event-type");
        await Assert.That(result.Value.Headers[0].GetValueAsString()).IsEqualTo("created");
    }

    [Test]
    public async Task Consumer_AsyncPathHeaderRoutingDeserializerUsesCallerOwnedHeaders()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        var headerRouter = new HeaderRoutingDeserializer<string>(
            "event-type",
            new PrefixDeserializer("fallback"),
            new HeaderDeserializerRoute<string>(
                "created"u8.ToArray(),
                new PrefixDeserializer("created")));
        TopicRoutingDeserializer<string> router = new TopicRoutingDeserializer<string>()
            .Register("events", headerRouter)
            .Freeze();
        var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new AsyncStringDeserializer(),
            router,
            new InMemoryConsumerOptions { GroupId = "group", AutoOffsetReset = AutoOffsetReset.Earliest });

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = "events",
            Key = "key",
            Value = "payload",
            Headers = Headers.Create("event-type", "created")
        });
        consumer.Subscribe("events");

        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1));

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Value).IsEqualTo("created:payload");
    }

    [Test]
    public async Task Consumer_RawBytesCannotMutateStoredRecord()
    {
        const string Topic = "raw-memory-isolation";
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>>(cluster);
        byte[] key = new byte[] { 1, 2 };
        byte[] value = new byte[] { 3, 4 };
        byte[] header = new byte[] { 5, 6 };
        await producer.ProduceAsync(new ProducerMessage<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>>
        {
            Topic = Topic,
            Key = key,
            Value = value,
            Headers = Headers.Create("marker", header)
        });

        var firstConsumer = new InMemoryConsumer<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "raw-first",
                AutoOffsetReset = AutoOffsetReset.Earliest
            });
        firstConsumer.Subscribe(Topic);
        ConsumeResult<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>> first = await firstConsumer.ConsumeOneAsync(TimeSpan.FromSeconds(1))
            ?? throw new InvalidOperationException("First raw record was not available.");
        MemoryMarshal.AsMemory(first.Key).Span[0] = 9;
        MemoryMarshal.AsMemory(first.Value).Span[0] = 8;
        MemoryMarshal.AsMemory(first.Headers[0].Value).Span[0] = 7;

        var secondConsumer = new InMemoryConsumer<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "raw-second",
                AutoOffsetReset = AutoOffsetReset.Earliest
            });
        secondConsumer.Subscribe(Topic);
        ConsumeResult<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>> replay = await secondConsumer.ConsumeOneAsync(TimeSpan.FromSeconds(1))
            ?? throw new InvalidOperationException("Replayed raw record was not available.");

        await Assert.That(replay.Key.Span.SequenceEqual(key)).IsTrue();
        await Assert.That(replay.Value.Span.SequenceEqual(value)).IsTrue();
        await Assert.That(replay.Headers[0].Value.Span.SequenceEqual(header)).IsTrue();
    }

    [Test]
    public async Task Consumer_HeadersCannotMutateStoredRecord()
    {
        const string Topic = "header-memory-isolation";
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        byte[] header = new byte[] { 1, 2 };
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = Topic,
            Value = "payload",
            Headers = Headers.Create("marker", header)
        });

        var firstConsumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "header-first",
                AutoOffsetReset = AutoOffsetReset.Earliest
            });
        firstConsumer.Subscribe(Topic);
        ConsumeResult<string, string> first = await firstConsumer.ConsumeOneAsync(TimeSpan.FromSeconds(1))
            ?? throw new InvalidOperationException("First header record was not available.");
        MemoryMarshal.AsMemory(first.Headers[0].Value).Span[0] = 9;

        var secondConsumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "header-second",
                AutoOffsetReset = AutoOffsetReset.Earliest
            });
        secondConsumer.Subscribe(Topic);
        ConsumeResult<string, string> replay = await secondConsumer.ConsumeOneAsync(TimeSpan.FromSeconds(1))
            ?? throw new InvalidOperationException("Replayed header record was not available.");

        await Assert.That(replay.Headers[0].Value.Span.SequenceEqual(header)).IsTrue();
    }

    [Test]
    public async Task Consumer_EmptyGroupId_BehavesAsNoGroup()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders", partitionCount: 1);
        var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "",
                AutoOffsetReset = AutoOffsetReset.Earliest
            });

        await Assert.That(consumer.ConsumerGroupMetadata).IsNull();
        await Assert.That(consumer.MemberId).IsNull();
        await Assert.That(((IConsumerCommitConfiguration)consumer).HasConsumerGroup).IsFalse();
    }

    [Test]
    public async Task Consumer_WithoutGroup_CommitOverloadsThrow()
    {
        var cluster = new InMemoryKafkaCluster();
        var consumer = new InMemoryConsumer<string, string>(cluster);

        await Assert.That(async () => await consumer.CommitAsync(CancellationToken.None))
            .Throws<InvalidOperationException>()
            .And.HasMessageContaining("WithGroupId");
        await Assert.That(async () => await consumer.CommitAsync(
                [new TopicPartitionOffset("orders", 0, 1)],
                CancellationToken.None))
            .Throws<InvalidOperationException>()
            .And.HasMessageContaining("WithGroupId");
    }

    [Test]
    public async Task RunPartitionedAsync_EmptyGroupIdWithAutoCommitDefaults_PassesCommitModeGuard()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders", partitionCount: 1);
        await using (var producer = new InMemoryProducer<string, string>(cluster))
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = "orders",
                Key = "key",
                Value = "order-1"
            });
        }

        var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions { GroupId = "", AutoOffsetReset = AutoOffsetReset.Earliest });
        consumer.Assign(new TopicPartition("orders", 0));

        // An empty GroupId means no group to auto-commit through, so the commit-mode guard
        // must not fire (a guard regression would surface InvalidOperationException here).
        // The guard throws before any record is processed, so processing one proves the run
        // got past it. Stopping then fails on its group-less commit (#4152); tolerate only that.
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        string? processed = null;
        try
        {
            await consumer.RunPartitionedAsync(
                async (context, token) =>
                {
                    await foreach (ConsumeResult<string, string> message in context.Messages.WithCancellation(token))
                    {
                        processed = message.Value;
                        context.MarkProcessed(message);
                        await stop.CancelAsync();
                    }
                },
                new PartitionedProcessingOptions(),
                stop.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith(
                       "Offset commits require a consumer group", StringComparison.Ordinal))
        {
        }

        await Assert.That(processed).IsEqualTo("order-1");
    }

    [Test]
    public async Task RunPartitionedAsync_GroupWithAutoCommitDefaults_Throws()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders", partitionCount: 1);
        var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions { GroupId = "workers" });
        consumer.Subscribe("orders");

        await Assert.That(async () => await consumer.RunPartitionedAsync(
                static (_, _) => ValueTask.CompletedTask,
                new PartitionedProcessingOptions(),
                CancellationToken.None))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Consumer_ManualCommit_PersistsGroupOffsets()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "workers",
                AutoOffsetReset = AutoOffsetReset.Earliest,
                OffsetCommitMode = OffsetCommitMode.Manual
            });
        var admin = new InMemoryAdminClient(cluster);

        await producer.ProduceAsync("jobs", "a", "one");
        consumer.Subscribe("jobs");
        _ = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1));
        await consumer.CommitAsync();

        IReadOnlyDictionary<TopicPartition, long> offsets = await admin.ListConsumerGroupOffsetsAsync("workers");

        await Assert.That(offsets[new TopicPartition("jobs", 0)]).IsEqualTo(1);
    }

    [Test]
    public async Task Consumer_GetCommittedOffsetsAsync_ReturnsSelectedOffsetsAndLeaderEpochs()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("jobs");
        cluster.CreateTopic("tasks", partitionCount: 2);
        cluster.CreateTopic("other", partitionCount: 4);
        IKafkaConsumer<string, string> consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "workers",
                OffsetCommitMode = OffsetCommitMode.Manual
            });
        var jobs = new TopicPartition("jobs", 0);
        var tasks = new TopicPartition("tasks", 1);
        var missing = new TopicPartition("missing", 2);
        var unrequested = new TopicPartition("other", 3);
        await consumer.CommitAsync(
        [
            new TopicPartitionOffset(jobs.Topic, jobs.Partition, 12, leaderEpoch: 3),
            new TopicPartitionOffset(tasks.Topic, tasks.Partition, 34, leaderEpoch: 5),
            new TopicPartitionOffset(unrequested.Topic, unrequested.Partition, 56, leaderEpoch: 7)
        ]);

        IReadOnlyDictionary<TopicPartition, TopicPartitionOffset> offsets = await consumer.GetCommittedOffsetsAsync([jobs, tasks, missing]);

        await Assert.That(offsets).Count().IsEqualTo(2);
        await Assert.That(offsets[jobs])
            .IsEqualTo(new TopicPartitionOffset(jobs.Topic, jobs.Partition, 12, leaderEpoch: 3));
        await Assert.That(offsets[tasks])
            .IsEqualTo(new TopicPartitionOffset(tasks.Topic, tasks.Partition, 34, leaderEpoch: 5));
        await Assert.That(offsets).DoesNotContainKey(missing);
        await Assert.That(offsets).DoesNotContainKey(unrequested);
    }

    [Test]
    public async Task Consumer_ManualOffsetStore_WithAutoCommit_CommitsStoredOffset()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "workers",
                AutoOffsetReset = AutoOffsetReset.Earliest,
                OffsetCommitMode = OffsetCommitMode.Auto,
                EnableAutoOffsetStore = false
            });
        var admin = new InMemoryAdminClient(cluster);
        var partition = new TopicPartition("jobs", 0);

        await producer.ProduceAsync("jobs", "a", "one");
        consumer.Subscribe("jobs");

        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1));
        IReadOnlyDictionary<TopicPartition, long> offsetsBeforeStore = await admin.ListConsumerGroupOffsetsAsync("workers");
        consumer.StoreOffset(result!.Value);
        await consumer.CloseAsync();
        IReadOnlyDictionary<TopicPartition, long> offsetsAfterStore = await admin.ListConsumerGroupOffsetsAsync("workers");

        await Assert.That(offsetsBeforeStore.ContainsKey(partition)).IsFalse();
        await Assert.That(offsetsAfterStore[partition]).IsEqualTo(1);
    }

    [Test]
    public async Task Consumer_BatchOffsetStore_MatchesOrderedValidationAndCommitSemantics()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("jobs");
        cluster.CreateTopic("tasks");
        var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "workers",
                OffsetCommitMode = OffsetCommitMode.Manual,
                EnableAutoOffsetStore = false
            });
        var admin = new InMemoryAdminClient(cluster);
        consumer.Assign(
            new TopicPartition("jobs", 0),
            new TopicPartition("tasks", 0));
        TopicPartitionOffset[] invalidOffsets =
        [
            new("jobs", 0, 1),
            new("jobs", -1, 2)
        ];

        await Assert.That(() => consumer.StoreOffsets(invalidOffsets))
            .Throws<ArgumentOutOfRangeException>();
        await consumer.CommitAsync();
        await Assert.That(await admin.ListConsumerGroupOffsetsAsync("workers")).IsEmpty();

        var offsets = new StructOffsetList(
        [
            new("jobs", 0, 1, leaderEpoch: 1),
            new("tasks", 0, 2, leaderEpoch: 2),
            new("jobs", 0, 3, leaderEpoch: 3)
        ]);
        consumer.StoreOffsets(offsets);
        await consumer.CommitAsync();

        IReadOnlyDictionary<TopicPartition, long> committed = await admin.ListConsumerGroupOffsetsAsync("workers");
        await Assert.That(committed[new TopicPartition("jobs", 0)]).IsEqualTo(3);
        await Assert.That(committed[new TopicPartition("tasks", 0)]).IsEqualTo(2);
        await Assert.That(cluster.GetCommittedOffsetInfo("workers", new TopicPartition("jobs", 0))!.Value.LeaderEpoch)
            .IsEqualTo(3);
        await Assert.That(cluster.GetCommittedOffsetInfo("workers", new TopicPartition("tasks", 0))!.Value.LeaderEpoch)
            .IsEqualTo(2);

        TopicPartitionOffset[] spanOffsets =
        [
            new("jobs", 0, 4, leaderEpoch: 4),
            new("tasks", 0, 5, leaderEpoch: 5)
        ];
        consumer.StoreOffsets(spanOffsets.AsSpan());
        await consumer.CommitAsync();
        await Assert.That(cluster.GetCommittedOffsetInfo("workers", new TopicPartition("jobs", 0))!.Value.LeaderEpoch)
            .IsEqualTo(4);
        await Assert.That(cluster.GetCommittedOffsetInfo("workers", new TopicPartition("tasks", 0))!.Value.LeaderEpoch)
            .IsEqualTo(5);

        consumer.StoreOffset(new TopicPartitionOffset("jobs", 0, 6, leaderEpoch: -1));
        await consumer.CommitAsync();
        await Assert.That(cluster.GetCommittedOffsetInfo("workers", new TopicPartition("jobs", 0))!.Value.LeaderEpoch)
            .IsEqualTo(-1);
    }

    [Test]
    [Arguments("Seek")]
    [Arguments("SeekToBeginning")]
    [Arguments("SeekToEnd")]
    public async Task Consumer_ManualOffsetStore_CommitAsyncDoesNotCommitSeekedPositionUntilStored(string seekOperation)
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "workers",
                AutoOffsetReset = AutoOffsetReset.Earliest,
                OffsetCommitMode = OffsetCommitMode.Manual,
                EnableAutoOffsetStore = false
            });
        var admin = new InMemoryAdminClient(cluster);
        var partition = new TopicPartition("jobs", 0);

        await producer.ProduceAsync("jobs", "a", "one");
        await producer.ProduceAsync("jobs", "b", "two");
        consumer.Subscribe("jobs");
        ApplySeek(consumer, seekOperation, partition);

        await consumer.CommitAsync();

        IReadOnlyDictionary<TopicPartition, long> offsetsBeforeStore = await admin.ListConsumerGroupOffsetsAsync("workers");

        consumer.StoreOffset(new TopicPartitionOffset("jobs", 0, 1));

        await consumer.CommitAsync();

        IReadOnlyDictionary<TopicPartition, long> offsetsAfterStore = await admin.ListConsumerGroupOffsetsAsync("workers");

        await Assert.That(offsetsBeforeStore.ContainsKey(partition)).IsFalse();
        await Assert.That(offsetsAfterStore[partition]).IsEqualTo(1);
    }

    [Test]
    public async Task Admin_CreatesDescribesAndDeletesTopics()
    {
        var cluster = new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions { AutoCreateTopics = false });
        var admin = new InMemoryAdminClient(cluster);

        await admin.CreateTopicsAsync(
        [
            new NewTopic { Name = "events", NumPartitions = 3 }
        ]);
        IReadOnlyList<TopicListing> listings = await admin.ListTopicsAsync();
        IReadOnlyDictionary<string, TopicDescription> descriptions = await admin.DescribeTopicsAsync(["events"]);
        await admin.DeleteTopicsAsync(["events"]);
        IReadOnlyList<TopicListing> afterDelete = await admin.ListTopicsAsync();

        await Assert.That(listings.Single().Name).IsEqualTo("events");
        await Assert.That(descriptions["events"].Partitions.Count).IsEqualTo(3);
        await Assert.That(afterDelete).IsEmpty();
    }

    [Test]
    public async Task Admin_ListTopics_NegativeTimeout_ThrowsAndKeepsScriptedFault()
    {
        var cluster = new InMemoryKafkaCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        cluster.FaultPlan.Fail(new KafkaFaultScope(KafkaFaultOperation.Admin), new InvalidOperationException("blocked"));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await admin.ListTopicsAsync(new ListTopicsOptions { TimeoutMs = -1 }));

        await Assert.That(cluster.FaultPlan.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Admin_DescribesAndDeletesTopicsByIdThroughInterface()
    {
        var cluster = new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions { AutoCreateTopics = false });
        IAdminClient admin = new InMemoryAdminClient(cluster);
        await admin.CreateTopicsAsync([new NewTopic { Name = "events", NumPartitions = 3 }]);
        Guid topicId = (await admin.ListTopicsAsync()).Single().TopicId;
        var unknownId = Guid.NewGuid();

        IReadOnlyDictionary<Guid, TopicDescription> descriptions = await admin.DescribeTopicsAsync([topicId, topicId, unknownId]);
        await admin.DeleteTopicsAsync([topicId, topicId]);

        await Assert.That(descriptions.Count).IsEqualTo(2);
        await Assert.That(descriptions[topicId].Name).IsEqualTo("events");
        await Assert.That(descriptions[topicId].TopicId).IsEqualTo(topicId);
        await Assert.That(descriptions[topicId].Partitions.Count).IsEqualTo(3);
        await Assert.That(descriptions[unknownId].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
        await Assert.That(await admin.ListTopicsAsync()).IsEmpty();
    }

    [Test]
    public async Task Admin_DeleteTopicsById_ValidatesAllIdsBeforeDeleting()
    {
        var cluster = new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions { AutoCreateTopics = false });
        IAdminClient admin = new InMemoryAdminClient(cluster);
        await admin.CreateTopicsAsync([new NewTopic { Name = "events", NumPartitions = 1 }]);
        Guid topicId = (await admin.ListTopicsAsync()).Single().TopicId;

        async Task Delete()
        {
            await admin.DeleteTopicsAsync([topicId, Guid.Empty]);
        }

        await Assert.That(Delete).Throws<ArgumentException>();
        await Assert.That(await admin.ListTopicsAsync()).Contains(topic => topic.TopicId == topicId);
    }

    [Test]
    public async Task Admin_ClientQuotas_AlterDescribeAndRemoveRoundTrips()
    {
        var cluster = new InMemoryKafkaCluster();
        var admin = new InMemoryAdminClient(cluster);
        var entity = ClientQuotaEntity.For(
            ClientQuotaEntityComponent.User("alice"),
            ClientQuotaEntityComponent.ClientId("orders"));

        await admin.AlterClientQuotasAsync(
        [
            new ClientQuotaAlteration
            {
                Entity = entity,
                Operations =
                [
                    ClientQuotaOperation.Set("consumer_byte_rate", 1024),
                    ClientQuotaOperation.Set("producer_byte_rate", 2048)
                ]
            }
        ]);
        IReadOnlyDictionary<ClientQuotaEntity, IReadOnlyDictionary<string, double>> all = await admin.DescribeClientQuotasAsync(ClientQuotaFilter.All());
        IReadOnlyDictionary<ClientQuotaEntity, IReadOnlyDictionary<string, double>> filtered = await admin.DescribeClientQuotasAsync(new ClientQuotaFilter
        {
            Components = [ClientQuotaFilterComponent.Exact(ClientQuotaEntityType.User, "alice")]
        });
        IReadOnlyDictionary<ClientQuotaEntity, IReadOnlyDictionary<string, double>> strictFiltered = await admin.DescribeClientQuotasAsync(new ClientQuotaFilter
        {
            Components = [ClientQuotaFilterComponent.Exact(ClientQuotaEntityType.User, "alice")],
            Strict = true
        });

        await Assert.That(all.TryGetValue(entity, out IReadOnlyDictionary<string, double>? quotas)).IsTrue();
        await Assert.That(quotas!["consumer_byte_rate"]).IsEqualTo(1024);
        await Assert.That(quotas["producer_byte_rate"]).IsEqualTo(2048);
        await Assert.That(filtered).ContainsKey(entity);
        await Assert.That(strictFiltered).IsEmpty();

        await admin.AlterClientQuotasAsync([ClientQuotaAlteration.Remove(entity, "consumer_byte_rate")]);
        IReadOnlyDictionary<ClientQuotaEntity, IReadOnlyDictionary<string, double>> afterRemove = await admin.DescribeClientQuotasAsync(ClientQuotaFilter.All());
        await Assert.That(afterRemove[entity]).DoesNotContainKey("consumer_byte_rate");
        await Assert.That(afterRemove[entity]).ContainsKey("producer_byte_rate");

        await admin.AlterClientQuotasAsync([ClientQuotaAlteration.Remove(entity, "producer_byte_rate")]);
        IReadOnlyDictionary<ClientQuotaEntity, IReadOnlyDictionary<string, double>> afterRemovingAll = await admin.DescribeClientQuotasAsync(ClientQuotaFilter.All());
        await Assert.That(afterRemovingAll).IsEmpty();
    }

    [Test]
    public async Task Admin_DelegationTokens_RoundTripAndFilterByOwner()
    {
        var cluster = new InMemoryKafkaCluster();
        var admin = new InMemoryAdminClient(cluster);
        var owner = new DelegationTokenPrincipal("User", "owner");
        var renewer = new DelegationTokenPrincipal("User", "renewer");

        DelegationToken token = await admin.CreateDelegationTokenAsync(
            owner,
            [renewer],
            TimeSpan.FromMinutes(30));
        IReadOnlyList<DelegationToken> described = await admin.DescribeDelegationTokensAsync([owner]);
        IReadOnlyList<DelegationToken> filtered = await admin.DescribeDelegationTokensAsync([new DelegationTokenPrincipal("User", "other")]);
        DateTimeOffset renewed = await admin.RenewDelegationTokenAsync(token.Hmac, TimeSpan.FromMinutes(5));
        DateTimeOffset expired = await admin.ExpireDelegationTokenAsync(token.Hmac, TimeSpan.Zero);
        IReadOnlyList<DelegationToken> afterExpire = await admin.DescribeDelegationTokensAsync();

        await Assert.That(described.Count).IsEqualTo(1);
        await Assert.That(described[0].TokenId).IsEqualTo(token.TokenId);
        await Assert.That(described[0].Renewers.Single()).IsEqualTo(renewer);
        await Assert.That(filtered).IsEmpty();
        await Assert.That(renewed <= token.MaxTimestamp).IsTrue();
        await Assert.That(afterExpire.Single().ExpiryTimestamp).IsEqualTo(expired);
    }

    [Test]
    public async Task Admin_DelegationTokenRenewMissing_ThrowsKafkaException()
    {
        var cluster = new InMemoryKafkaCluster();
        var admin = new InMemoryAdminClient(cluster);

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await admin.RenewDelegationTokenAsync([1, 2, 3]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.DelegationTokenNotFound);
    }

    [Test]
    public async Task Consumer_SubscribePattern_AssignsMatchingInMemoryTopics()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders-created");
        cluster.CreateTopic("payments-created");
        var producer = new InMemoryProducer<string, string>(cluster);
        var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "orders-service",
                AutoOffsetReset = AutoOffsetReset.Earliest
            });

        await producer.ProduceAsync("orders-created", "order-1", "created");
        await producer.ProduceAsync("payments-created", "payment-1", "created");
        consumer.SubscribePattern("orders-.*");

        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1));

        await Assert.That(consumer.Subscription).IsEmpty();
        await Assert.That(consumer.SubscriptionPattern).IsEqualTo("orders-.*");
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Topic).IsEqualTo("orders-created");
    }

    [Test]
    [Arguments("a|ab")]
    [Arguments("a??b??")]
    public async Task Consumer_SubscribePattern_MatchesWholeTopicNames(string pattern)
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("a");
        cluster.CreateTopic("ab");
        cluster.CreateTopic("abc");
        await using var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions { GroupId = "orders-service" });

        consumer.SubscribePattern(pattern);

        await Assert.That(consumer.Assignment).IsEquivalentTo(
            [new TopicPartition("a", 0), new TopicPartition("ab", 0)]);
    }

    [Test]
    public async Task Admin_TransactionIntrospection_ReturnsEmptyInMemoryState()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("events");
        var admin = new InMemoryAdminClient(cluster);
        var topicPartition = new TopicPartition("events", 0);

        ListTransactionsResult listings = await admin.ListTransactionsAsync();
        IReadOnlyDictionary<string, TransactionDescription> descriptions = await admin.DescribeTransactionsAsync(["tx-1"]);
        IReadOnlyDictionary<TopicPartition, DescribeProducersResultInfo> producers = await admin.DescribeProducersAsync([topicPartition]);

        await Assert.That(listings.Transactions).IsEmpty();
        await Assert.That(listings.UnknownStateFilters).IsEmpty();
        await Assert.That(descriptions["tx-1"].ErrorCode).IsEqualTo(ErrorCode.TransactionalIdNotFound);
        await Assert.That(producers[topicPartition].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(producers[topicPartition].ActiveProducers).IsEmpty();
    }

    [Test]
    public async Task Admin_DescribeLogDirs_ReturnsInMemoryReplicaInfo()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("events", partitionCount: 2);
        var producer = new InMemoryProducer<string, string>(cluster);
        var admin = new InMemoryAdminClient(cluster);

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = "events",
            Partition = 1,
            Key = "k",
            Value = "v"
        });

        IReadOnlyDictionary<int, IReadOnlyDictionary<string, LogDirDescription>> result = await admin.DescribeLogDirsAsync([0], [new TopicPartition("events", 1)]);

        await Assert.That(result.Keys).IsEquivalentTo([0]);
        await Assert.That(result[0].Keys).IsEquivalentTo(["in-memory"]);
        ReplicaLogDirInfo replica = result[0]["in-memory"].ReplicaInfos[new TopicPartition("events", 1)];
        await Assert.That(replica.Size).IsEqualTo(1);
        await Assert.That(replica.OffsetLag).IsEqualTo(0);
        await Assert.That(replica.IsFuture).IsFalse();
    }

    [Test]
    public async Task Admin_AlterReplicaLogDirs_ReturnsSuccessPerReplica()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("events");
        var admin = new InMemoryAdminClient(cluster);
        var replica = new TopicPartitionReplica("events", 0, 0);

        IReadOnlyDictionary<TopicPartitionReplica, AlterReplicaLogDirResultInfo> result = await admin.AlterReplicaLogDirsAsync(new Dictionary<TopicPartitionReplica, string>
        {
            [replica] = "in-memory"
        });

        await Assert.That(result[replica].TopicPartitionReplica).IsEqualTo(replica);
        await Assert.That(result[replica].ErrorCode).IsEqualTo(ErrorCode.None);
    }

    [Test]
    public async Task Admin_DescribeReplicaLogDirs_ReturnsSelectedReplicaInfo()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("events", partitionCount: 2);
        var admin = new InMemoryAdminClient(cluster);
        var existing = new TopicPartitionReplica("events", 1, 0);
        var missing = new TopicPartitionReplica("events", 2, 0);

        IReadOnlyDictionary<TopicPartitionReplica, DescribeReplicaLogDirResultInfo> result = await admin.DescribeReplicaLogDirsAsync([existing, missing, existing]);

        await Assert.That(result.Count).IsEqualTo(2);
        await Assert.That(result[existing].CurrentReplicaLogDir).IsEqualTo("in-memory");
        await Assert.That(result[existing].CurrentReplicaOffsetLag).IsEqualTo(0);
        await Assert.That(result[existing].FutureReplicaLogDir).IsNull();
        await Assert.That(result[existing].FutureReplicaOffsetLag).IsEqualTo(-1);
        await Assert.That(result[missing].CurrentReplicaLogDir).IsNull();
        await Assert.That(result[missing].CurrentReplicaOffsetLag).IsEqualTo(-1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Admin_DescribeReplicaLogDirs_DoesNotCreateMissingTopic(bool autoCreateTopics)
    {
        var cluster = new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions
        {
            AutoCreateTopics = autoCreateTopics
        });
        var admin = new InMemoryAdminClient(cluster);
        var missing = new TopicPartitionReplica("missing", 0, 0);

        IReadOnlyDictionary<TopicPartitionReplica, DescribeReplicaLogDirResultInfo> result = await admin.DescribeReplicaLogDirsAsync([missing]);

        await Assert.That(result[missing].CurrentReplicaLogDir).IsNull();
        await Assert.That(result[missing].CurrentReplicaOffsetLag).IsEqualTo(-1);
        await Assert.That(cluster.ListTopics()).IsEmpty();
    }

    [Test]
    public async Task Producer_PurgeAsync_IsNoOpForInMemoryProducer()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);

        await producer.PurgeAsync(PurgeOptions.None);
        await producer.PurgeAsync(PurgeOptions.All);
    }

    [Test]
    public async Task Producer_PurgeAsync_IsNoOpForAlreadyAppendedRecords()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);

        await producer.ProduceAsync("purge", "k", "v");
        await producer.PurgeAsync(PurgeOptions.All);

        await Assert.That(cluster.ReadRecords("purge").Count).IsEqualTo(1);
        await producer.PurgeAsync((PurgeOptions)8);
        await Assert.That(cluster.ReadRecords("purge").Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(PurgeOptions.Queue)]
    [Arguments(PurgeOptions.InFlight)]
    [Arguments(PurgeOptions.All)]
    public async Task Producer_PurgeAsync_RejectsActiveTransaction(PurgeOptions options)
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        await producer.InitTransactionsAsync();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();

        await producer.PurgeAsync(PurgeOptions.None);
        Func<Task> action = async () => await producer.PurgeAsync(options);

        await Assert.That(action).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task ShareConsumer_ReleaseDoesNotAdvanceOffset_AcceptDoes()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        var shareConsumer = new InMemoryShareConsumer<string, string>(
            cluster,
            new InMemoryShareConsumerOptions { AutoOffsetReset = AutoOffsetReset.Earliest, GroupId = "share-workers" });

        await producer.ProduceAsync("shared", "k", "v");
        shareConsumer.Subscribe("shared");

        ShareConsumeResult<string, string> first = await shareConsumer.PollAsync().FirstAsync();
        shareConsumer.Acknowledge(first, AcknowledgeType.Release);
        await shareConsumer.CommitAsync();
        ShareConsumeResult<string, string> second = await shareConsumer.PollAsync().FirstAsync();
        shareConsumer.Acknowledge(second);
        await shareConsumer.CommitAsync();
        var admin = new InMemoryAdminClient(cluster);
        IReadOnlyList<ShareGroupOffsetDescription> offsets = await admin.DescribeShareGroupOffsetsAsync("share-workers");

        await Assert.That(first.Offset).IsEqualTo(0);
        await Assert.That(second.Offset).IsEqualTo(0);
        await Assert.That(offsets.Single().StartOffset).IsEqualTo(1);
    }

    [Test]
    public async Task Admin_DeleteShareGroupsDeletesOnlyRequestedGroups()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("shared");
        var admin = new InMemoryAdminClient(cluster);
        var partition = new TopicPartition("shared", 0);
        await admin.AlterShareGroupOffsetsAsync(
            "shared-id",
            [new ShareGroupOffsetAlteration { TopicPartition = partition, StartOffset = 3 }]);
        await admin.AlterConsumerGroupOffsetsAsync(
            "shared-id",
            [new TopicPartitionOffset(partition.Topic, partition.Partition, 7)]);

        IReadOnlyDictionary<string, DeleteShareGroupResult> results = await admin.DeleteShareGroupsAsync(["shared-id"]);

        await Assert.That(results["shared-id"].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(await admin.DescribeShareGroupOffsetsAsync("shared-id")).IsEmpty();
        await Assert.That((await admin.ListConsumerGroupOffsetsAsync("shared-id"))[partition]).IsEqualTo(7);
    }

    [Test]
    public async Task Admin_ListShareGroupsUsesOnlyShareState()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("shared");
        var admin = new InMemoryAdminClient(cluster);
        var partition = new TopicPartition("shared", 0);
        await admin.AlterShareGroupOffsetsAsync(
            "offset-only",
            [new ShareGroupOffsetAlteration { TopicPartition = partition, StartOffset = 3 }]);
        await admin.AlterConsumerGroupOffsetsAsync(
            "consumer-only",
            [new TopicPartitionOffset(partition.Topic, partition.Partition, 7)]);
        await using var consumer = new InMemoryShareConsumer<string, string>(
            cluster,
            new InMemoryShareConsumerOptions { AutoOffsetReset = AutoOffsetReset.Earliest, GroupId = "member-only" });
        consumer.Subscribe("shared");

        IReadOnlyList<GroupListing> activeGroups = await admin.ListShareGroupsAsync();
        IReadOnlyDictionary<string, ShareGroupDescription> activeDescriptions = await admin.DescribeShareGroupsAsync(["member-only", "offset-only"]);

        await Assert.That(activeGroups.Select(static group => group.GroupId))
            .IsEquivalentTo(["member-only", "offset-only"]);
        await Assert.That(activeGroups.All(static group => group.ProtocolType == "share")).IsTrue();
        await Assert.That(activeGroups.Single(static group => group.GroupId == "member-only").State)
            .IsEqualTo("Stable");
        await Assert.That(activeGroups.Single(static group => group.GroupId == "offset-only").State)
            .IsEqualTo("Empty");
        await Assert.That(activeDescriptions["member-only"].GroupState).IsEqualTo("Stable");
        await Assert.That(activeDescriptions["offset-only"].GroupState).IsEqualTo("Empty");

        await consumer.CloseAsync();
        IReadOnlyList<GroupListing> inactiveGroups = await admin.ListShareGroupsAsync();
        IReadOnlyDictionary<string, ShareGroupDescription> inactiveDescriptions = await admin.DescribeShareGroupsAsync(["member-only", "offset-only"]);

        await Assert.That(inactiveGroups.Select(static group => group.GroupId))
            .IsEquivalentTo(["member-only", "offset-only"]);
        await Assert.That(inactiveGroups.All(static group => group.State == "Empty")).IsTrue();
        await Assert.That(inactiveDescriptions.Values.All(static group => group.GroupState == "Empty")).IsTrue();

        IReadOnlyDictionary<string, DeleteShareGroupResult> deletion = await admin.DeleteShareGroupsAsync(["member-only"]);
        await Assert.That(deletion["member-only"].ErrorCode).IsEqualTo(ErrorCode.None);
    }

    [Test]
    public async Task Admin_ListShareGroupsHonorsStateFilter()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("shared");
        var admin = new InMemoryAdminClient(cluster);
        var partition = new TopicPartition("shared", 0);
        await admin.AlterShareGroupOffsetsAsync(
            "offset-only",
            [new ShareGroupOffsetAlteration { TopicPartition = partition, StartOffset = 3 }]);
        await using var consumer = new InMemoryShareConsumer<string, string>(
            cluster,
            new InMemoryShareConsumerOptions { AutoOffsetReset = AutoOffsetReset.Earliest, GroupId = "member-only" });
        consumer.Subscribe(partition.Topic);

        IReadOnlyList<GroupListing> emptyGroups = await admin.ListShareGroupsAsync(new ListShareGroupsOptions
        {
            States = ["Empty"]
        });
        IReadOnlyList<GroupListing> stableGroups = await admin.ListShareGroupsAsync(new ListShareGroupsOptions
        {
            States = ["stable"]
        });

        await Assert.That(emptyGroups.Select(static group => group.GroupId))
            .IsEquivalentTo(["offset-only"]);
        await Assert.That(stableGroups.Select(static group => group.GroupId))
            .IsEquivalentTo(["member-only"]);
    }

    [Test]
    public async Task Admin_AlterEmptyShareGroupOffsetsDoesNotCreateGroup()
    {
        var cluster = new InMemoryKafkaCluster();
        var admin = new InMemoryAdminClient(cluster);

        await admin.AlterShareGroupOffsetsAsync("phantom", []);
        IReadOnlyList<GroupListing> groups = await admin.ListShareGroupsAsync();
        IReadOnlyDictionary<string, DeleteShareGroupResult> deletion = await admin.DeleteShareGroupsAsync(["phantom"]);

        await Assert.That(groups).IsEmpty();
        await Assert.That(deletion["phantom"].ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
    }

    [Test]
    public async Task Admin_DeleteLastShareGroupOffsetRetainsEmptyGroup()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("shared");
        var admin = new InMemoryAdminClient(cluster);
        var partition = new TopicPartition("shared", 0);
        await admin.AlterShareGroupOffsetsAsync(
            "offset-only",
            [new ShareGroupOffsetAlteration { TopicPartition = partition, StartOffset = 3 }]);

        await admin.DeleteShareGroupOffsetsAsync("offset-only", [partition.Topic]);
        IReadOnlyList<GroupListing> groups = await admin.ListShareGroupsAsync();

        await Assert.That(groups.Select(static group => group.GroupId)).IsEquivalentTo(["offset-only"]);
        await Assert.That(groups.Single().State).IsEqualTo("Empty");
        await Assert.That(cluster.GetShareGroupOffsets("offset-only")).IsEmpty();
        IReadOnlyDictionary<string, DeleteShareGroupResult> deletion = await admin.DeleteShareGroupsAsync(["offset-only"]);
        await Assert.That(deletion["offset-only"].ErrorCode).IsEqualTo(ErrorCode.None);
    }

    [Test]
    public async Task ShareConsumer_SubscribeCannotRegisterAfterConcurrentClose()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        var admin = new InMemoryAdminClient(cluster);
        var consumer = new InMemoryShareConsumer<string, string>(
            cluster,
            new InMemoryShareConsumerOptions { AutoOffsetReset = AutoOffsetReset.Earliest, GroupId = "subscribe-close-race" });
        await producer.ProduceAsync("shared", "k", "v");
        object gate = typeof(InMemoryShareConsumer<string, string>).GetField(
            "_gate",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(consumer)!;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                consumer.Subscribe("shared");
                completion.SetResult();
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        })
        {
            IsBackground = true,
            Name = "in-memory-share-subscribe-test-worker"
        };
        bool gateHeld = false;
        bool subscribeReachedGate;
        try
        {
            Monitor.Enter(gate, ref gateHeld);
            thread.Start();
            subscribeReachedGate = SpinWait.SpinUntil(
                () => thread.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin),
                TimeSpan.FromSeconds(5));
            consumer.CloseAsync().AsTask().GetAwaiter().GetResult();
        }
        finally
        {
            if (gateHeld)
            {
                Monitor.Exit(gate);
            }
        }

        await Assert.That(subscribeReachedGate).IsTrue();
        await Assert.That(async () => await completion.Task.WaitAsync(TimeSpan.FromSeconds(5)))
            .Throws<ObjectDisposedException>();
        IReadOnlyDictionary<string, DeleteShareGroupResult> deletion = await admin.DeleteShareGroupsAsync(["subscribe-close-race"]);
        await Assert.That(deletion["subscribe-close-race"].ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
    }

    [Test]
    public async Task Admin_DeleteShareGroupsValidatesBatchBeforeDeleting()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("shared");
        var admin = new InMemoryAdminClient(cluster);
        var partition = new TopicPartition("shared", 0);
        await admin.AlterShareGroupOffsetsAsync(
            "share-preserve",
            [new ShareGroupOffsetAlteration { TopicPartition = partition, StartOffset = 3 }]);

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await admin.DeleteShareGroupsAsync(["share-preserve", "share-preserve"]));

        await Assert.That((await admin.DescribeShareGroupOffsetsAsync("share-preserve")).Single().StartOffset)
            .IsEqualTo(3);
    }

    [Test]
    public async Task Admin_DeleteShareGroupsRejectsActiveGroup()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("shared");
        var admin = new InMemoryAdminClient(cluster);
        var partition = new TopicPartition("shared", 0);
        await admin.AlterShareGroupOffsetsAsync(
            "share-active",
            [new ShareGroupOffsetAlteration { TopicPartition = partition, StartOffset = 3 }]);
        await using var consumer = new InMemoryShareConsumer<string, string>(
            cluster,
            new InMemoryShareConsumerOptions { AutoOffsetReset = AutoOffsetReset.Earliest, GroupId = "share-active" });
        consumer.Subscribe("shared");

        IReadOnlyDictionary<string, DeleteShareGroupResult> activeResult = await admin.DeleteShareGroupsAsync(["share-active"]);

        await Assert.That(activeResult["share-active"].ErrorCode).IsEqualTo(ErrorCode.NonEmptyGroup);
        await Assert.That((await admin.DescribeShareGroupOffsetsAsync("share-active")).Single().StartOffset)
            .IsEqualTo(3);

        await consumer.CloseAsync();
        IReadOnlyDictionary<string, DeleteShareGroupResult> inactiveResult = await admin.DeleteShareGroupsAsync(["share-active"]);

        await Assert.That(inactiveResult["share-active"].ErrorCode).IsEqualTo(ErrorCode.None);

        IReadOnlyDictionary<string, DeleteShareGroupResult> missingResult = await admin.DeleteShareGroupsAsync(["share-active"]);

        await Assert.That(missingResult["share-active"].ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
    }

    [Test]
    public async Task Admin_DeleteShareGroupsWaitsForEverySharedMemberRegistration()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("shared");
        var admin = new InMemoryAdminClient(cluster);
        var partition = new TopicPartition("shared", 0);
        await admin.AlterShareGroupOffsetsAsync(
            "shared-member-id",
            [new ShareGroupOffsetAlteration { TopicPartition = partition, StartOffset = 3 }]);
        await using var first = new InMemoryShareConsumer<string, string>(
            cluster,
            new InMemoryShareConsumerOptions { AutoOffsetReset = AutoOffsetReset.Earliest, GroupId = "shared-member-id", MemberId = "worker" });
        await using var second = new InMemoryShareConsumer<string, string>(
            cluster,
            new InMemoryShareConsumerOptions { AutoOffsetReset = AutoOffsetReset.Earliest, GroupId = "shared-member-id", MemberId = "worker" });
        first.Subscribe("shared");
        second.Subscribe("shared");

        await first.CloseAsync();
        IReadOnlyDictionary<string, DeleteShareGroupResult> activeResult = await admin.DeleteShareGroupsAsync(["shared-member-id"]);

        await Assert.That(activeResult["shared-member-id"].ErrorCode).IsEqualTo(ErrorCode.NonEmptyGroup);
        await Assert.That((await admin.DescribeShareGroupOffsetsAsync("shared-member-id")).Single().StartOffset)
            .IsEqualTo(3);

        await second.CloseAsync();
        IReadOnlyDictionary<string, DeleteShareGroupResult> inactiveResult = await admin.DeleteShareGroupsAsync(["shared-member-id"]);

        await Assert.That(inactiveResult["shared-member-id"].ErrorCode).IsEqualTo(ErrorCode.None);
    }

    [Test]
    public async Task Admin_DeleteShareGroupsClearsShareDeliveryCounts()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        var admin = new InMemoryAdminClient(cluster);
        await producer.ProduceAsync("shared", "k", "v");

        await using (var firstConsumer = new InMemoryShareConsumer<string, string>(
                         cluster,
                         new InMemoryShareConsumerOptions { AutoOffsetReset = AutoOffsetReset.Earliest, GroupId = "share-recreated" }))
        {
            firstConsumer.Subscribe("shared");
            ShareConsumeResult<string, string> firstDelivery = await firstConsumer.PollAsync().FirstAsync();
            await Assert.That(firstDelivery.DeliveryCount).IsEqualTo(1);
            firstConsumer.Acknowledge(firstDelivery, AcknowledgeType.Release);
            await firstConsumer.CommitAsync();
        }

        IReadOnlyDictionary<string, DeleteShareGroupResult> deletion = await admin.DeleteShareGroupsAsync(["share-recreated"]);
        await Assert.That(deletion["share-recreated"].ErrorCode).IsEqualTo(ErrorCode.None);

        await using var recreatedConsumer = new InMemoryShareConsumer<string, string>(
            cluster,
            new InMemoryShareConsumerOptions { AutoOffsetReset = AutoOffsetReset.Earliest, GroupId = "share-recreated" });
        recreatedConsumer.Subscribe("shared");
        ShareConsumeResult<string, string> recreatedDelivery = await recreatedConsumer.PollAsync().FirstAsync();

        await Assert.That(recreatedDelivery.DeliveryCount).IsEqualTo(1);
    }

    [Test]
    public async Task ShareConsumer_ClosedMemberCannotRecreateDeletedGroupState()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        var admin = new InMemoryAdminClient(cluster);
        var partition = new TopicPartition("shared", 0);
        await producer.ProduceAsync(partition.Topic, "k", "v");
        await admin.AlterShareGroupOffsetsAsync(
            "deleted-share",
            [new ShareGroupOffsetAlteration { TopicPartition = partition, StartOffset = 0 }]);
        const string MemberId = "closed-member";
        cluster.ConfigureShareOffsetReset(new()
        {
            GroupId = "deleted-share",
            AutoOffsetReset = AutoOffsetReset.Earliest
        });
        ShareGroupMemberRegistration registration = cluster.RegisterShareGroupMember("deleted-share", MemberId);

        cluster.UnregisterShareGroupMember("deleted-share", MemberId, registration);
        IReadOnlyDictionary<string, DeleteShareGroupResult> deletion = await admin.DeleteShareGroupsAsync(["deleted-share"]);
        bool acquired = cluster.TryAcquireShareRecord(
            "deleted-share",
            MemberId,
            registration,
            partition,
            offset: 0,
            out _,
            out _);

        await Assert.That(deletion["deleted-share"].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(acquired).IsFalse();
        await Assert.That(await admin.ListShareGroupsAsync()).IsEmpty();

        await using var recreatedConsumer = new InMemoryShareConsumer<string, string>(
            cluster,
            new InMemoryShareConsumerOptions { AutoOffsetReset = AutoOffsetReset.Earliest, GroupId = "deleted-share" });
        recreatedConsumer.Subscribe(partition.Topic);
        ShareConsumeResult<string, string> delivery = await recreatedConsumer.PollAsync().FirstAsync();

        await Assert.That(delivery.DeliveryCount).IsEqualTo(1);
    }

    [Test]
    public async Task ShareConsumer_DuplicateMemberRegistrationsUseIndependentTokens()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        var partition = new TopicPartition("shared", 0);
        await producer.ProduceAsync(partition.Topic, "k", "v");
        cluster.ConfigureShareOffsetReset(new()
        {
            GroupId = "shared-group",
            AutoOffsetReset = AutoOffsetReset.Earliest
        });
        ShareGroupMemberRegistration closedRegistration = cluster.RegisterShareGroupMember("shared-group", "shared-member");
        ShareGroupMemberRegistration activeRegistration = cluster.RegisterShareGroupMember("shared-group", "shared-member");

        cluster.UnregisterShareGroupMember("shared-group", "shared-member", closedRegistration);
        bool closedAcquired = cluster.TryAcquireShareRecord(
            "shared-group",
            "shared-member",
            closedRegistration,
            partition,
            offset: 0,
            out _,
            out _);
        bool activeAcquired = cluster.TryAcquireShareRecord(
            "shared-group",
            "shared-member",
            activeRegistration,
            partition,
            offset: 0,
            out _,
            out _);

        await Assert.That(closedAcquired).IsFalse();
        await Assert.That(activeAcquired).IsTrue();
    }

    [Test]
    public async Task ShareConsumer_StaleRegistrationCannotReleaseReplacementLease()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        var partition = new TopicPartition("shared", 0);
        await producer.ProduceAsync(partition.Topic, "k", "v");
        const string GroupId = "shared-group";
        const string MemberId = "shared-member";
        cluster.ConfigureShareOffsetReset(new()
        {
            GroupId = GroupId,
            AutoOffsetReset = AutoOffsetReset.Earliest
        });
        ShareGroupMemberRegistration staleRegistration = cluster.RegisterShareGroupMember(GroupId, MemberId);
        bool staleAcquired = cluster.TryAcquireShareRecord(
            GroupId,
            MemberId,
            staleRegistration,
            partition,
            offset: 0,
            out InMemoryRecord record,
            out int staleDeliveryCount);
        await Assert.That(staleAcquired).IsTrue();
        await Assert.That(staleDeliveryCount).IsEqualTo(1);

        ShareGroupMemberRegistration replacementRegistration = cluster.RegisterShareGroupMember(GroupId, MemberId);
        cluster.UnregisterShareGroupMember(GroupId, MemberId, staleRegistration);
        bool replacementAcquired = cluster.TryAcquireShareRecord(
            GroupId,
            MemberId,
            replacementRegistration,
            partition,
            offset: 0,
            out _,
            out int replacementDeliveryCount);
        await Assert.That(replacementAcquired).IsTrue();
        await Assert.That(replacementDeliveryCount).IsEqualTo(2);

        cluster.ReleaseShareRecords(
            GroupId,
            MemberId,
            staleRegistration,
            [record]);
        const string ThirdMemberId = "third-member";
        ShareGroupMemberRegistration thirdRegistration = cluster.RegisterShareGroupMember(GroupId, ThirdMemberId);
        bool thirdAcquired = cluster.TryAcquireShareRecord(
            GroupId,
            ThirdMemberId,
            thirdRegistration,
            partition,
            offset: 0,
            out _,
            out _);

        await Assert.That(thirdAcquired).IsFalse();
    }

    [Test]
    public async Task ShareConsumer_ReleaseGapStopsContiguousCommit()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        var shareConsumer = new InMemoryShareConsumer<string, string>(
            cluster,
            new InMemoryShareConsumerOptions { AutoOffsetReset = AutoOffsetReset.Earliest, GroupId = "share-gap" });

        for (int i = 0; i < 3; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = "shared",
                Partition = 0,
                Key = $"k-{i}",
                Value = $"v-{i}"
            });
        }

        shareConsumer.Subscribe("shared");
        var records = new List<ShareConsumeResult<string, string>>();
        await foreach (ShareConsumeResult<string, string> record in shareConsumer.PollAsync())
        {
            records.Add(record);
        }

        shareConsumer.Acknowledge(records[0], AcknowledgeType.Accept);
        shareConsumer.Acknowledge(records[1], AcknowledgeType.Release);
        shareConsumer.Acknowledge(records[2], AcknowledgeType.Accept);
        await shareConsumer.CommitAsync();

        ShareConsumeResult<string, string> redelivered = await shareConsumer.PollAsync().FirstAsync();
        var admin = new InMemoryAdminClient(cluster);
        IReadOnlyList<ShareGroupOffsetDescription> offsets = await admin.DescribeShareGroupOffsetsAsync("share-gap");

        await Assert.That(records.Select(record => record.Offset).ToArray()).IsEquivalentTo([0L, 1L, 2L]);
        await Assert.That(offsets.Single().StartOffset).IsEqualTo(1);
        await Assert.That(redelivered.Offset).IsEqualTo(1);
    }

    [Test]
    public async Task ShareConsumer_PartialPollOnlyCommitsYieldedRecords()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        var shareConsumer = new InMemoryShareConsumer<string, string>(
            cluster,
            new InMemoryShareConsumerOptions
            {
                AutoOffsetReset = AutoOffsetReset.Earliest,
                GroupId = "share-partial",
                MaxPollRecords = 2
            });

        for (int i = 0; i < 2; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = "shared",
                Partition = 0,
                Key = $"k-{i}",
                Value = $"v-{i}"
            });
        }

        shareConsumer.Subscribe("shared");
        ShareConsumeResult<string, string> first = await shareConsumer.PollAsync().FirstAsync();
        await shareConsumer.CommitAsync();
        ShareConsumeResult<string, string> second = await shareConsumer.PollAsync().FirstAsync();

        await Assert.That(first.Offset).IsEqualTo(0);
        await Assert.That(second.Offset).IsEqualTo(1);
    }

    [Test]
    public async Task ShareConsumer_LeasesRecordsAcrossMembersUntilRelease()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        var firstConsumer = new InMemoryShareConsumer<string, string>(
            cluster,
            new InMemoryShareConsumerOptions { AutoOffsetReset = AutoOffsetReset.Earliest, GroupId = "share-leases", MemberId = "a" });
        var secondConsumer = new InMemoryShareConsumer<string, string>(
            cluster,
            new InMemoryShareConsumerOptions { AutoOffsetReset = AutoOffsetReset.Earliest, GroupId = "share-leases", MemberId = "b" });

        await producer.ProduceAsync("leased", "k", "v");
        firstConsumer.Subscribe("leased");
        secondConsumer.Subscribe("leased");

        ShareConsumeResult<string, string> first = await firstConsumer.PollAsync().FirstAsync();
        var blocked = new List<ShareConsumeResult<string, string>>();
        await foreach (ShareConsumeResult<string, string> record in secondConsumer.PollAsync())
        {
            blocked.Add(record);
        }

        firstConsumer.Acknowledge(first, AcknowledgeType.Release);
        await firstConsumer.CommitAsync();
        ShareConsumeResult<string, string> redelivered = await secondConsumer.PollAsync().FirstAsync();

        await Assert.That(blocked).IsEmpty();
        await Assert.That(redelivered.Offset).IsEqualTo(0);
        await Assert.That(redelivered.DeliveryCount).IsEqualTo(2);
    }

    [Test]
    public async Task ConsumerGroupMembersSplitAssignedPartitions()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("balanced", partitionCount: 2);
        var producer = new InMemoryProducer<string, string>(cluster);
        var firstConsumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "balanced-group",
                MemberId = "a",
                AutoOffsetReset = AutoOffsetReset.Earliest
            });
        var secondConsumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "balanced-group",
                MemberId = "b",
                AutoOffsetReset = AutoOffsetReset.Earliest
            });

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = "balanced",
            Partition = 0,
            Key = "k-0",
            Value = "v-0"
        });
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = "balanced",
            Partition = 1,
            Key = "k-1",
            Value = "v-1"
        });

        firstConsumer.Subscribe("balanced");
        secondConsumer.Subscribe("balanced");

        IReadOnlySet<TopicPartition> firstAssignment = firstConsumer.Assignment;
        IReadOnlySet<TopicPartition> secondAssignment = secondConsumer.Assignment;
        ConsumeResult<string, string>? first = await firstConsumer.ConsumeOneAsync(TimeSpan.FromMilliseconds(50));
        ConsumeResult<string, string>? second = await secondConsumer.ConsumeOneAsync(TimeSpan.FromMilliseconds(50));

        await Assert.That(firstAssignment.Intersect(secondAssignment).ToArray()).IsEmpty();
        await Assert.That(firstAssignment.Concat(secondAssignment).Select(item => item.Partition).ToArray())
            .IsEquivalentTo([0, 1]);
        await Assert.That(new[] { first!.Value.Partition, second!.Value.Partition })
            .IsEquivalentTo([0, 1]);
    }

    [Test]
    public async Task ConsumerGroupGeneration_IsScopedAndMonotonic()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.RegisterConsumerGroupMember("tracked", "a", [], out long trackedRegistrationId);
        int initialGeneration = cluster.GetConsumerGroupGeneration("tracked");

        cluster.RegisterConsumerGroupMember("unrelated", "b", [], out long unrelatedRegistrationId);
        cluster.UnregisterConsumerGroupMember("unrelated", "b", unrelatedRegistrationId);

        await Assert.That(cluster.GetConsumerGroupGeneration("tracked"))
            .IsEqualTo(initialGeneration);

        cluster.UnregisterConsumerGroupMember("tracked", "a", trackedRegistrationId);
        await Assert.That(cluster.GetConsumerGroupGeneration("tracked")).IsEqualTo(0);
        cluster.RegisterConsumerGroupMember("tracked", "c", [], out _);

        await Assert.That(cluster.GetConsumerGroupGeneration("tracked"))
            .IsGreaterThan(initialGeneration);
    }

    [Test]
    public async Task ConsumerGroup_DuplicateMemberIdFencesStaleRegistrationWithoutSpinning()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("duplicate-member-topic");
        await using var first = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "duplicate-members",
                MemberId = "member",
                AutoOffsetReset = AutoOffsetReset.Earliest
            });
        await using var replacement = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "duplicate-members",
                MemberId = "member",
                AutoOffsetReset = AutoOffsetReset.Earliest
            });
        first.Subscribe("duplicate-member-topic");
        replacement.Subscribe("duplicate-member-topic");

        // Keep a generation-loop regression bounded instead of hanging the test process.
        ConsumeResult<string, string>? result = await Task.Run(() => first.ConsumeOneAsync(TimeSpan.Zero).AsTask())
            .WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(result).IsNull();
        await Assert.That(first.Assignment).IsEmpty();
    }

    [Test]
    public async Task ConsumerClose_RemainInGroup_DoesNotCreateImmortalInMemoryMember()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("close-remain");
        var producer = new InMemoryProducer<string, string>(cluster);
        var firstConsumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "close-remain-group",
                MemberId = "a-first",
                AutoOffsetReset = AutoOffsetReset.Earliest
            });
        firstConsumer.Subscribe("close-remain");
        await Assert.That(firstConsumer.Assignment).Count().IsEqualTo(1);

        await firstConsumer.CloseAsync(new ConsumerCloseOptions
        {
            GroupMembershipOperation = ConsumerGroupMembershipOperation.RemainInGroup
        });

        await producer.ProduceAsync("close-remain", "key", "value");
        await using var secondConsumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions
            {
                GroupId = "close-remain-group",
                MemberId = "b-second",
                AutoOffsetReset = AutoOffsetReset.Earliest
            });
        secondConsumer.Subscribe("close-remain");

        ConsumeResult<string, string>? result = await secondConsumer.ConsumeOneAsync(TimeSpan.FromMilliseconds(50));

        await Assert.That(secondConsumer.Assignment).Count().IsEqualTo(1);
        await Assert.That(result).IsNotNull();
    }

    [Test]
    public async Task Consumer_AssignWithNone_DefersMissingOffsetFailureUntilConsume()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("strict");
        var consumer = new InMemoryConsumer<string, string>(
            cluster,
            new InMemoryConsumerOptions { AutoOffsetReset = AutoOffsetReset.None });
        var partition = new TopicPartition("strict", 0);

        consumer.Assign(partition);
        consumer.IncrementalAssign([new TopicPartitionOffset("strict", 0, -1)]);

        await Assert.That(consumer.Assignment).Contains(partition);
        await Assert.That(async () => await consumer.ConsumeOneAsync(TimeSpan.Zero)).Throws<KafkaException>();
        await Assert.That(consumer.GetPosition(partition)).IsNull();
    }

    [Test]
    public async Task WaitForRecordsAsync_ReturnsWhenRecordWasAppendedBeforeWait()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);

        await producer.ProduceAsync("wakeups", "k", "v");

        await InvokeWaitForRecordsAsync(cluster, TimeSpan.FromMilliseconds(50), CancellationToken.None);
    }

    [Test]
    public async Task ProduceLatency_ObservesCancellation()
    {
        var cluster = new InMemoryKafkaCluster
        {
            ProduceLatency = TimeSpan.FromSeconds(10)
        };
        var producer = new InMemoryProducer<string, string>(cluster);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(25));

        await Assert.That(async () => await producer.ProduceAsync("slow", "k", "v", cts.Token))
            .Throws<OperationCanceledException>();
    }

    [Test]
    public async Task ProduceFailure_CanBeConfiguredAndCleared()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);

        cluster.FailProduces("failures", new InvalidOperationException("produce failed"));

        await Assert.That(async () => await producer.ProduceAsync("failures", "k", "v"))
            .Throws<InvalidOperationException>();

        await Assert.That(cluster.ClearProduceFailure("failures")).IsTrue();
        RecordMetadata metadata = await producer.ProduceAsync("failures", "k", "v");

        await Assert.That(metadata.Topic).IsEqualTo("failures");
        await Assert.That(cluster.ClearProduceFailure("failures")).IsFalse();
    }

    [Test]
    public async Task FireAsync_DoesNotThrowDeliveryFailure()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        cluster.FailProduces("fire", new InvalidOperationException("produce failed"));

        await producer.FireAsync("fire", "k", "v");
    }

    [Test]
    public async Task AddDekafInMemory_RegistersClientDoubles()
    {
        var services = new ServiceCollection();

        services.AddDekafInMemory(options => options.DefaultPartitionCount = 2);

        await using ServiceProvider provider = services.BuildServiceProvider();
        InMemoryKafkaCluster cluster = provider.GetRequiredService<InMemoryKafkaCluster>();
        IKafkaProducer<string, string> producer = provider.GetRequiredService<IKafkaProducer<string, string>>();
        IKafkaConsumer<string, string> consumer = provider.GetRequiredService<IKafkaConsumer<string, string>>();
        IAdminClient admin = provider.GetRequiredService<IAdminClient>();
        IKafkaShareConsumer<string, string> shareConsumer = provider.GetRequiredService<IKafkaShareConsumer<string, string>>();

        RecordMetadata metadata = await producer.ProduceAsync("di-topic", "k", "v");

        await Assert.That(cluster.Options.DefaultPartitionCount).IsEqualTo(2);
        await Assert.That(metadata.Topic).IsEqualTo("di-topic");
        await Assert.That(consumer).IsTypeOf<InMemoryConsumer<string, string>>();
        await Assert.That(admin).IsTypeOf<InMemoryAdminClient>();
        await Assert.That(shareConsumer).IsTypeOf<InMemoryShareConsumer<string, string>>();
    }

    [Test]
    public async Task AddDekafInMemory_ReplacesClosedClientRegistrations()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IKafkaProducer<string, string>>(_ => throw new InvalidOperationException("real producer"));
        services.AddSingleton<IKafkaConsumer<string, string>>(_ => throw new InvalidOperationException("real consumer"));
        services.AddSingleton<IKafkaShareConsumer<string, string>>(_ => throw new InvalidOperationException("real share consumer"));
        services.AddSingleton<IAdminClient>(_ => throw new InvalidOperationException("real admin"));
        services.AddSingleton<IInitializableKafkaClient>(_ => throw new InvalidOperationException("real initializer"));

        services.AddDekafInMemory();

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKafkaProducer<string, string> producer = provider.GetRequiredService<IKafkaProducer<string, string>>();
        IKafkaConsumer<string, string> consumer = provider.GetRequiredService<IKafkaConsumer<string, string>>();
        IKafkaShareConsumer<string, string> shareConsumer = provider.GetRequiredService<IKafkaShareConsumer<string, string>>();
        IAdminClient admin = provider.GetRequiredService<IAdminClient>();

        await Assert.That(producer).IsTypeOf<InMemoryProducer<string, string>>();
        await Assert.That(consumer).IsTypeOf<InMemoryConsumer<string, string>>();
        await Assert.That(shareConsumer).IsTypeOf<InMemoryShareConsumer<string, string>>();
        await Assert.That(admin).IsTypeOf<InMemoryAdminClient>();
        await Assert.That(provider.GetServices<IInitializableKafkaClient>().ToArray()).IsEmpty();
    }

    private static Task InvokeWaitForRecordsAsync(
        InMemoryKafkaCluster cluster,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        MethodInfo method = typeof(InMemoryKafkaCluster).GetMethod(
            "WaitForRecordsAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        return (Task)method.Invoke(cluster, [timeout, cancellationToken])!;
    }

    private static void ApplySeek(
        InMemoryConsumer<string, string> consumer,
        string seekOperation,
        TopicPartition partition)
    {
        switch (seekOperation)
        {
            case "Seek":
                consumer.Seek(new TopicPartitionOffset(partition.Topic, partition.Partition, 1));
                break;
            case "SeekToBeginning":
                consumer.SeekToBeginning(partition);
                break;
            case "SeekToEnd":
                consumer.SeekToEnd(partition);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(seekOperation), seekOperation, null);
        }
    }

    private sealed class PrefixDeserializer(string prefix) : IDeserializer<string>
    {
        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return $"{prefix}:{Encoding.UTF8.GetString(data.Span)}";
        }
    }

    private sealed class HeaderPresenceDeserializer : IDeserializer<string>
    {
        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return context.Headers is null ? "no-headers" : "headers";
        }
    }

    private sealed class RecordHeaderStringSerializer : ISerializer<string>, IRecordHeaderSerializer
    {
        public bool ProducesRecordHeaders => true;

        public void Serialize<TWriter>(
            string value,
            ref TWriter destination,
            SerializationContext context)
            where TWriter : IBufferWriter<byte>
            , allows ref struct
        {
            context.Headers!.Add("identity", value);
            Serializers.String.Serialize(value, ref destination, context);
        }
    }

    private sealed class RecordHeaderSerializerDecorator<T>(ISerializer<T> inner) :
        ISerializer<T>,
        IRecordHeaderSerializer
    {
        public bool ProducesRecordHeaders =>
            inner is IRecordHeaderSerializer { ProducesRecordHeaders: true };

        public void Serialize<TWriter>(
            T value,
            ref TWriter destination,
            SerializationContext context)
            where TWriter : IBufferWriter<byte>
            , allows ref struct
        {
            inner.Serialize(value, ref destination, context);
        }
    }

    private sealed class AsyncStringDeserializer : IAsyncDeserializer<string>
    {
        public ValueTask<string> DeserializeAsync(
            ReadOnlyMemory<byte> data,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(Encoding.UTF8.GetString(data.Span));
        }
    }

    private readonly struct StructOffsetList(TopicPartitionOffset[] offsets) : IReadOnlyList<TopicPartitionOffset>
    {
        public int Count => offsets.Length;

        public TopicPartitionOffset this[int index]
        {
            get
            {
                return offsets[index];
            }
        }

        public IEnumerator<TopicPartitionOffset> GetEnumerator()
        {
            return ((IEnumerable<TopicPartitionOffset>)offsets).GetEnumerator();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
        {
            return offsets.GetEnumerator();
        }
    }
}
