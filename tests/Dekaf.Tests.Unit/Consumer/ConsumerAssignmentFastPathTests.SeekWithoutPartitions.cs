using Dekaf.Consumer;
using Dekaf.Networking;
using NSubstitute;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// <c>SeekToBeginning()</c> and <c>SeekToEnd()</c> without partitions move every assigned partition.
/// </summary>
public sealed partial class ConsumerAssignmentFastPathTests
{
    [Test]
    [Arguments(SeekKind.Beginning)]
    [Arguments(SeekKind.End)]
    public async Task SeekWithoutPartitions_MovesEveryAssignedPartition(SeekKind kind)
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        await using Dekaf.Metadata.MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        TopicPartition unassigned = new("test-topic", 2);
        consumer.IncrementalAssign(
        [
            new TopicPartitionOffset("test-topic", 0, 5),
            new TopicPartitionOffset("test-topic", 1, 6),
            new TopicPartitionOffset("test-topic", 2, 7)
        ]);
        consumer.IncrementalUnassign([unassigned]);

        SeekWithoutPartitions(consumer.Positions, kind);

        foreach (TopicPartition partition in new[] { s_partition0, s_partition1 })
        {
            await Assert.That(consumer.GetRawPosition(partition)).IsEqualTo(ExpectedSeekOffset(kind));
            await Assert.That(GetPositionMap(consumer, "_fetchPositions")[partition]).IsEqualTo(ExpectedSeekOffset(kind));
            await Assert.That(consumer.GetPosition(partition)).IsNull();
        }

        await Assert.That(consumer.GetRawPosition(unassigned)).IsNull();
    }

    [Test]
    [Arguments(SeekKind.Beginning)]
    [Arguments(SeekKind.End)]
    public async Task SeekWithoutPartitions_WithoutAssignment_DoesNothing(SeekKind kind)
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        await using Dekaf.Metadata.MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);

        SeekWithoutPartitions(consumer.Positions, kind);

        await Assert.That(GetPositionMap(consumer, "_positions")).IsEmpty();
        await Assert.That(GetPositionMap(consumer, "_fetchPositions")).IsEmpty();
    }

    [Test]
    [Arguments(SeekKind.Beginning, false)]
    [Arguments(SeekKind.Beginning, true)]
    [Arguments(SeekKind.End, false)]
    [Arguments(SeekKind.End, true)]
    public async Task SeekWithoutPartitions_InAssignedCallback_IncludesRetainedAndAnnouncedPartitions(
        SeekKind kind,
        bool useCallbackView)
    {
        var listener = new CallbackListener();
        await using CallbackHarness harness = useCallbackView
            ? await CreateCallbackHarnessAsync(
                consumerAwareListener: listener,
                AssignedResponse(1, 0),
                AssignedResponse(2, 0, 1))
            : await CreateCallbackHarnessAsync(
                listener: listener,
                AssignedResponse(1, 0),
                AssignedResponse(2, 0, 1));
        KafkaConsumer<string, string> consumer = harness.Consumer;
        consumer.Seek(new TopicPartitionOffset("test-topic", 0, 5));

        IReadOnlyCollection<TopicPartition>? announced = null;
        listener.OnAssigned = partitions =>
        {
            announced = partitions;
            SeekWithoutPartitions(consumer.Positions, kind);
        };
        listener.OnAssignedConsumer = (view, partitions) =>
        {
            announced = partitions;
            if (kind == SeekKind.Beginning)
            {
                view.SeekToBeginning();
            }
            else
            {
                view.SeekToEnd();
            }
        };

        await harness.HeartbeatAsync();
        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        await Assert.That(announced!).IsEquivalentTo([s_partition1]);
        await Assert.That(consumer.GetRawPosition(s_partition0)).IsEqualTo(ExpectedSeekOffset(kind));
        await Assert.That(consumer.GetRawPosition(s_partition1)).IsEqualTo(ExpectedSeekOffset(kind));
    }

    [Test]
    public async Task SeekWithoutPartitions_AfterCallbackReplacedAssignment_MovesOnlyTheNewAssignment()
    {
        var listener = new CallbackListener();
        await using CallbackHarness harness = await CreateCallbackHarnessAsync(
            listener: listener,
            AssignedResponse(1, 0),
            AssignedResponse(2, 0, 1));
        KafkaConsumer<string, string> consumer = harness.Consumer;
        listener.OnAssigned = _ =>
        {
            consumer.Assign(s_partition0);
            consumer.Positions.SeekToBeginning();
        };

        await harness.HeartbeatAsync();

        await Assert.That(consumer.GetRawPosition(s_partition0)).IsEqualTo(TopicPartitionTimestamp.Earliest);
        await Assert.That(consumer.GetRawPosition(s_partition1)).IsNull();
        await Assert.That(GetPendingRebalanceSeekCount(consumer)).IsEqualTo(0);
    }

    private static void SeekWithoutPartitions(IConsumerPositions positions, SeekKind kind)
    {
        if (kind == SeekKind.Beginning)
        {
            positions.SeekToBeginning();
        }
        else
        {
            positions.SeekToEnd();
        }
    }
}
