using Dekaf.Consumer;
using Dekaf.Serialization;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// Unit tests for incremental assignment functionality.
/// </summary>
public class IncrementalAssignmentTests
{
    private static ConsumerOptions CreateTestOptions(string? groupId = null)
    {
        return new()
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "test-consumer",
            GroupId = groupId
        };
    }

    [Test]
    public async Task IncrementalAssign_AddsPartitionsToEmptyAssignment()
    {
        // Arrange
        await using var consumer = new KafkaConsumer<string, string>(
            CreateTestOptions(),
            Serializers.String,
            Serializers.String);

        TopicPartitionOffset[] partitions = new[]
        {
            new TopicPartitionOffset("topic1", 0, 100),
            new TopicPartitionOffset("topic1", 1, 200)
        };

        // Act
        consumer.IncrementalAssign(partitions);

        // Assert
        await Assert.That(consumer.Assignment).Count().IsEqualTo(2);
        await Assert.That(consumer.Assignment.Contains(new TopicPartition("topic1", 0))).IsTrue();
        await Assert.That(consumer.Assignment.Contains(new TopicPartition("topic1", 1))).IsTrue();
    }

    [Test]
    public async Task IncrementalAssign_AddsPartitionsToExistingAssignment()
    {
        // Arrange
        await using var consumer = new KafkaConsumer<string, string>(
            CreateTestOptions(),
            Serializers.String,
            Serializers.String);

        // First assignment
        consumer.Assign(new TopicPartition("topic1", 0));

        // Act - incremental assignment should add, not replace
        consumer.IncrementalAssign(new[]
        {
            new TopicPartitionOffset("topic1", 1, 0),
            new TopicPartitionOffset("topic2", 0, 0)
        });

        // Assert
        await Assert.That(consumer.Assignment).Count().IsEqualTo(3);
        await Assert.That(consumer.Assignment.Contains(new TopicPartition("topic1", 0))).IsTrue();
        await Assert.That(consumer.Assignment.Contains(new TopicPartition("topic1", 1))).IsTrue();
        await Assert.That(consumer.Assignment.Contains(new TopicPartition("topic2", 0))).IsTrue();
    }

    [Test]
    public async Task IncrementalAssign_ClearsSubscription()
    {
        // Arrange
        await using var consumer = new KafkaConsumer<string, string>(
            CreateTestOptions("test-group"),
            Serializers.String,
            Serializers.String);

        consumer.Subscribe("topic1", "topic2");
        await Assert.That(consumer.Subscription).Count().IsEqualTo(2);

        // Act
        consumer.IncrementalAssign(new[] { new TopicPartitionOffset("topic1", 0, 0) });

        // Assert - subscription should be cleared when doing manual assignment
        await Assert.That(consumer.Subscription).Count().IsEqualTo(0);
        await Assert.That(consumer.Assignment).Count().IsEqualTo(1);
    }

    [Test]
    public async Task IncrementalAssign_SetsPositionWhenOffsetSpecified()
    {
        // Arrange
        await using var consumer = new KafkaConsumer<string, string>(
            CreateTestOptions(),
            Serializers.String,
            Serializers.String);

        TopicPartitionOffset[] partitions = new[]
        {
            new TopicPartitionOffset("topic1", 0, 12345)
        };

        // Act
        consumer.IncrementalAssign(partitions);

        // Assert
        long? position = consumer.GetPosition(new TopicPartition("topic1", 0));
        await Assert.That(position).IsEqualTo(12345);
    }

    [Test]
    public async Task IncrementalAssign_DoesNotSetPositionWhenOffsetNegative()
    {
        // Arrange
        await using var consumer = new KafkaConsumer<string, string>(
            CreateTestOptions(),
            Serializers.String,
            Serializers.String);

        // Using -1 to indicate "no specific offset" - should be initialized lazily
        TopicPartitionOffset[] partitions = new[]
        {
            new TopicPartitionOffset("topic1", 0, -1)
        };

        // Act
        consumer.IncrementalAssign(partitions);

        // Assert - position should be null (not yet set, will be initialized lazily)
        long? position = consumer.GetPosition(new TopicPartition("topic1", 0));
        await Assert.That(position).IsNull();
    }

    [Test]
    public async Task IncrementalAssign_DoesNotDuplicateExistingPartitions()
    {
        // Arrange
        await using var consumer = new KafkaConsumer<string, string>(
            CreateTestOptions(),
            Serializers.String,
            Serializers.String);

        consumer.Assign(new TopicPartition("topic1", 0));

        // Act - assign same partition again
        consumer.IncrementalAssign(new[] { new TopicPartitionOffset("topic1", 0, 500) });

        // Assert - should still have only 1 partition (set semantics)
        await Assert.That(consumer.Assignment).Count().IsEqualTo(1);

        // Position should be updated to the new offset
        long? position = consumer.GetPosition(new TopicPartition("topic1", 0));
        await Assert.That(position).IsEqualTo(500);
    }

    [Test]
    public async Task IncrementalUnassign_RemovesSpecifiedPartitions()
    {
        // Arrange
        await using var consumer = new KafkaConsumer<string, string>(
            CreateTestOptions(),
            Serializers.String,
            Serializers.String);

        consumer.Assign(
            new TopicPartition("topic1", 0),
            new TopicPartition("topic1", 1),
            new TopicPartition("topic2", 0));

        // Act
        consumer.IncrementalUnassign(new[] { new TopicPartition("topic1", 1) });

        // Assert
        await Assert.That(consumer.Assignment).Count().IsEqualTo(2);
        await Assert.That(consumer.Assignment.Contains(new TopicPartition("topic1", 0))).IsTrue();
        await Assert.That(consumer.Assignment.Contains(new TopicPartition("topic1", 1))).IsFalse();
        await Assert.That(consumer.Assignment.Contains(new TopicPartition("topic2", 0))).IsTrue();
    }

    [Test]
    public async Task IncrementalUnassign_RemovesMultiplePartitions()
    {
        // Arrange
        await using var consumer = new KafkaConsumer<string, string>(
            CreateTestOptions(),
            Serializers.String,
            Serializers.String);

        consumer.Assign(
            new TopicPartition("topic1", 0),
            new TopicPartition("topic1", 1),
            new TopicPartition("topic2", 0),
            new TopicPartition("topic2", 1));

        // Act
        consumer.IncrementalUnassign(new[]
        {
            new TopicPartition("topic1", 1),
            new TopicPartition("topic2", 0)
        });

        // Assert
        await Assert.That(consumer.Assignment).Count().IsEqualTo(2);
        await Assert.That(consumer.Assignment.Contains(new TopicPartition("topic1", 0))).IsTrue();
        await Assert.That(consumer.Assignment.Contains(new TopicPartition("topic2", 1))).IsTrue();
    }

    [Test]
    public async Task IncrementalUnassign_RemovesPausedState()
    {
        // Arrange
        await using var consumer = new KafkaConsumer<string, string>(
            CreateTestOptions(),
            Serializers.String,
            Serializers.String);

        consumer.Assign(
            new TopicPartition("topic1", 0),
            new TopicPartition("topic1", 1));

        consumer.Pause(new TopicPartition("topic1", 1));
        await Assert.That(consumer.Paused.Contains(new TopicPartition("topic1", 1))).IsTrue();

        // Act
        consumer.IncrementalUnassign(new[] { new TopicPartition("topic1", 1) });

        // Assert - paused state should be cleared for removed partition
        await Assert.That(consumer.Paused.Contains(new TopicPartition("topic1", 1))).IsFalse();
    }

    [Test]
    public async Task GetWatermarkOffsets_ReturnsNull_WhenPartitionNeverFetched()
    {
        // Arrange
        await using var consumer = new KafkaConsumer<string, string>(
            CreateTestOptions(),
            Serializers.String,
            Serializers.String);

        consumer.Assign(
            new TopicPartition("topic1", 0),
            new TopicPartition("topic1", 1));

        // Limitation: _watermarks is only populated by fetch responses (private path),
        // so this test can only verify the public API returns null — it cannot inject a
        // stale entry to prove TryRemove fires. Full regression coverage requires an
        // integration test with a real Kafka broker.
        await Assert.That(consumer.GetWatermarkOffsets(new TopicPartition("topic1", 0))).IsNull();
        await Assert.That(consumer.GetWatermarkOffsets(new TopicPartition("topic1", 1))).IsNull();

        // Act
        consumer.IncrementalUnassign(new[] { new TopicPartition("topic1", 1) });

        // Assert - GetWatermarkOffsets should still return null (no stale entry)
        await Assert.That(consumer.GetWatermarkOffsets(new TopicPartition("topic1", 1))).IsNull();
    }

    [Test]
    public async Task IncrementalUnassign_RetainsPausedStateForKeptPartitions()
    {
        // Arrange
        await using var consumer = new KafkaConsumer<string, string>(
            CreateTestOptions(),
            Serializers.String,
            Serializers.String);

        consumer.Assign(
            new TopicPartition("topic1", 0),
            new TopicPartition("topic1", 1),
            new TopicPartition("topic1", 2));

        consumer.Pause(new TopicPartition("topic1", 0));
        consumer.Pause(new TopicPartition("topic1", 1));

        // Act - remove only partition 1
        consumer.IncrementalUnassign(new[] { new TopicPartition("topic1", 1) });

        // Assert - partition 0 should still be paused, partition 1 should not
        await Assert.That(consumer.Paused.Contains(new TopicPartition("topic1", 0))).IsTrue();
        await Assert.That(consumer.Paused.Contains(new TopicPartition("topic1", 1))).IsFalse();
    }

    [Test]
    public async Task IncrementalUnassign_ClearsPositionForRemovedPartitions()
    {
        // Arrange
        await using var consumer = new KafkaConsumer<string, string>(
            CreateTestOptions(),
            Serializers.String,
            Serializers.String);

        consumer.IncrementalAssign(new[]
        {
            new TopicPartitionOffset("topic1", 0, 100),
            new TopicPartitionOffset("topic1", 1, 200)
        });

        // Verify positions are set
        await Assert.That(consumer.GetPosition(new TopicPartition("topic1", 0))).IsEqualTo(100);
        await Assert.That(consumer.GetPosition(new TopicPartition("topic1", 1))).IsEqualTo(200);

        // Act
        consumer.IncrementalUnassign(new[] { new TopicPartition("topic1", 1) });

        // Assert
        await Assert.That(consumer.GetPosition(new TopicPartition("topic1", 0))).IsEqualTo(100);
        await Assert.That(consumer.GetPosition(new TopicPartition("topic1", 1))).IsNull();
    }

    [Test]
    public async Task IncrementalUnassign_HandlesNonExistentPartitions()
    {
        // Arrange
        await using var consumer = new KafkaConsumer<string, string>(
            CreateTestOptions(),
            Serializers.String,
            Serializers.String);

        consumer.Assign(new TopicPartition("topic1", 0));

        // Act - try to unassign non-existent partition
        consumer.IncrementalUnassign(new[]
        {
            new TopicPartition("topic1", 99), // doesn't exist
            new TopicPartition("topic99", 0)  // doesn't exist
        });

        // Assert - should not throw, existing assignment unchanged
        await Assert.That(consumer.Assignment).Count().IsEqualTo(1);
        await Assert.That(consumer.Assignment.Contains(new TopicPartition("topic1", 0))).IsTrue();
    }

    [Test]
    public async Task IncrementalUnassign_EmptyEnumerable_DoesNothing()
    {
        // Arrange
        await using var consumer = new KafkaConsumer<string, string>(
            CreateTestOptions(),
            Serializers.String,
            Serializers.String);

        consumer.Assign(
            new TopicPartition("topic1", 0),
            new TopicPartition("topic1", 1));

        // Act
        consumer.IncrementalUnassign(Array.Empty<TopicPartition>());

        // Assert
        await Assert.That(consumer.Assignment).Count().IsEqualTo(2);
    }

    [Test]
    public async Task IncrementalAssign_AllowsSequentialCalls()
    {
        // Arrange
        await using var consumer = new KafkaConsumer<string, string>(
            CreateTestOptions(),
            Serializers.String,
            Serializers.String);

        // Act
        consumer.IncrementalAssign(new[] { new TopicPartitionOffset("topic1", 0, 0) });
        consumer.IncrementalAssign(new[] { new TopicPartitionOffset("topic1", 1, 0) });
        consumer.IncrementalAssign(new[] { new TopicPartitionOffset("topic2", 0, 0) });

        // Assert
        await Assert.That(consumer.Assignment).Count().IsEqualTo(3);
    }

    [Test]
    public async Task IncrementalUnassign_AllowsSequentialCalls()
    {
        // Arrange
        await using var consumer = new KafkaConsumer<string, string>(
            CreateTestOptions(),
            Serializers.String,
            Serializers.String);

        consumer.Assign(
            new TopicPartition("topic1", 0),
            new TopicPartition("topic1", 1),
            new TopicPartition("topic2", 0));

        // Act
        consumer.IncrementalUnassign(new[] { new TopicPartition("topic1", 0) });
        consumer.IncrementalUnassign(new[] { new TopicPartition("topic1", 1) });

        // Assert
        await Assert.That(consumer.Assignment).Count().IsEqualTo(1);
    }

    [Test]
    public async Task IncrementalAssign_AfterUnassign_WorksCorrectly()
    {
        // Arrange
        await using var consumer = new KafkaConsumer<string, string>(
            CreateTestOptions(),
            Serializers.String,
            Serializers.String);

        // Full assign
        consumer.Assign(
            new TopicPartition("topic1", 0),
            new TopicPartition("topic1", 1));

        // Full unassign
        consumer.Unassign();
        await Assert.That(consumer.Assignment).Count().IsEqualTo(0);

        // Act - incremental assign after full unassign
        consumer.IncrementalAssign(new[] { new TopicPartitionOffset("topic2", 0, 0) });

        // Assert
        await Assert.That(consumer.Assignment).Count().IsEqualTo(1);
        await Assert.That(consumer.Assignment.Contains(new TopicPartition("topic2", 0))).IsTrue();
    }

    [Test]
    public async Task IncrementalUnassign_AllPartitions_LeavesEmptyAssignment()
    {
        // Arrange
        await using var consumer = new KafkaConsumer<string, string>(
            CreateTestOptions(),
            Serializers.String,
            Serializers.String);

        consumer.Assign(
            new TopicPartition("topic1", 0),
            new TopicPartition("topic1", 1));

        // Act
        consumer.IncrementalUnassign(new[]
        {
            new TopicPartition("topic1", 0),
            new TopicPartition("topic1", 1)
        });

        // Assert
        await Assert.That(consumer.Assignment).Count().IsEqualTo(0);
    }

    [Test]
    public async Task IncrementalUnassign_WhileSubscribedToTopics_ThrowsAndKeepsSubscription()
    {
        await using var consumer = new KafkaConsumer<string, string>(
            CreateTestOptions("test-group"),
            Serializers.String,
            Serializers.String);

        consumer.Subscribe("topic1");

        await Assert.That(() => consumer.IncrementalUnassign([new TopicPartition("topic1", 0)]))
            .Throws<InvalidOperationException>();
        await Assert.That(consumer.Subscription).Count().IsEqualTo(1);
    }

    [Test]
    public async Task IncrementalUnassign_WhileSubscribedWithTopicFilter_Throws()
    {
        await using var consumer = new KafkaConsumer<string, string>(
            CreateTestOptions("test-group"),
            Serializers.String,
            Serializers.String);

        consumer.Subscribe(topic => topic.StartsWith("topic", StringComparison.Ordinal));

        await Assert.That(() => consumer.IncrementalUnassign([new TopicPartition("topic1", 0)]))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task IncrementalUnassign_AfterUnsubscribe_RemovesManualPartitions()
    {
        await using var consumer = new KafkaConsumer<string, string>(
            CreateTestOptions("test-group"),
            Serializers.String,
            Serializers.String);

        consumer.Subscribe("topic1");
        consumer.Unsubscribe();
        consumer.Assign(new TopicPartition("topic1", 0), new TopicPartition("topic1", 1));

        consumer.IncrementalUnassign([new TopicPartition("topic1", 1)]);

        await Assert.That(consumer.Assignment).Count().IsEqualTo(1);
        await Assert.That(consumer.Assignment.Contains(new TopicPartition("topic1", 0))).IsTrue();
    }

    [Test]
    public async Task InMemoryConsumer_IncrementalAssign_ClearsSubscription()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("topic1", partitionCount: 2);
        await using var consumer = new InMemoryConsumer<string, string>(
            cluster, new InMemoryConsumerOptions { GroupId = "test-group" });

        consumer.Subscribe("topic1");
        consumer.IncrementalAssign([new TopicPartitionOffset("topic1", 0, 0)]);

        await Assert.That(consumer.Subscription).Count().IsEqualTo(0);
    }

    [Test]
    public async Task InMemoryConsumer_IncrementalUnassign_WhileSubscribed_ThrowsAndKeepsAssignment()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("topic1", partitionCount: 2);
        await using var consumer = new InMemoryConsumer<string, string>(
            cluster, new InMemoryConsumerOptions { GroupId = "test-group" });

        consumer.Subscribe("topic1");

        await Assert.That(() => consumer.IncrementalUnassign([new TopicPartition("topic1", 0)]))
            .Throws<InvalidOperationException>();
        await Assert.That(consumer.Assignment).Count().IsEqualTo(2);
    }

    [Test]
    public async Task InMemoryConsumer_IncrementalUnassign_WhileFilterSubscriptionMatchesNoTopics_Throws()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("topic1", partitionCount: 2);
        await using var consumer = new InMemoryConsumer<string, string>(
            cluster, new InMemoryConsumerOptions { GroupId = "test-group" });

        consumer.Subscribe(topic => topic.StartsWith("missing", StringComparison.Ordinal));

        await Assert.That(() => consumer.IncrementalUnassign([new TopicPartition("topic1", 0)]))
            .Throws<InvalidOperationException>();
    }
}
