using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>The <c>dekaf.consumer.offset_resets</c> counter (#4714).</summary>
public sealed partial class ConsumerAssignmentFastPathTests
{
    [Test]
    [Arguments(AutoOffsetReset.Earliest, "earliest", false)]
    [Arguments(AutoOffsetReset.Latest, "latest", false)]
    [Arguments(AutoOffsetReset.ByDuration, "by_duration", false)]
    [Arguments(AutoOffsetReset.Earliest, "earliest", true)]
    [Arguments(AutoOffsetReset.Latest, "latest", true)]
    [Arguments(AutoOffsetReset.ByDuration, "by_duration", true)]
    public async Task OffsetResets_NoCommittedOffset_CountsAndLogsEachPartitionOnce(
        AutoOffsetReset policy,
        string policyTag,
        bool manualAssignment)
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        await using Dekaf.Metadata.MetadataManager metadata = SetupOffsetResetCluster(connection, (0, -1), (1, -1));
        var logger = new CapturingLogger();
        using var loggerFactory = new SingleLoggerFactory(logger);
        await using KafkaConsumer<string, string> consumer = CreateOffsetResetConsumer(
            connection, metadata, policy, loggerFactory: loggerFactory);
        AssignOrSubscribe(consumer, manualAssignment);
        using var recorder = new OffsetResetRecorder();

        await consumer.EnsureAssignmentAsync(CancellationToken.None);
        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        await Assert.That(recorder.Resets).IsEquivalentTo(
        [
            new OffsetReset("test-topic", "0", "group-a", "no_committed_offset", policyTag),
            new OffsetReset("test-topic", "1", "group-a", "no_committed_offset", policyTag)
        ]);
        string[] messages = logger.Messages
            .Where(static entry => entry.Level == LogLevel.Information && entry.Message.StartsWith("No committed offset", StringComparison.Ordinal))
            .Select(static entry => entry.Message)
            .ToArray();
        await Assert.That(messages).IsEquivalentTo(
        [
            $"No committed offset for test-topic-0, starting at offset 100 (auto.offset.reset: {policyTag})",
            $"No committed offset for test-topic-1, starting at offset 101 (auto.offset.reset: {policyTag})"
        ]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OffsetResets_CommittedPartition_IsNotCounted(bool manualAssignment)
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        await using Dekaf.Metadata.MetadataManager metadata = SetupOffsetResetCluster(connection, (0, 10), (1, -1));
        await using KafkaConsumer<string, string> consumer = CreateOffsetResetConsumer(connection, metadata);
        AssignOrSubscribe(consumer, manualAssignment);
        using var recorder = new OffsetResetRecorder();

        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        await Assert.That(recorder.Resets.Select(static reset => reset.Partition)).IsEquivalentTo(["1"]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OffsetResets_SeekDuringTheLookup_IsNotCounted(bool manualAssignment)
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        await using Dekaf.Metadata.MetadataManager metadata = SetupOffsetResetCluster(connection, (0, -1), (1, -1));
        await using KafkaConsumer<string, string> consumer = CreateOffsetResetConsumer(connection, metadata);
        AssignOrSubscribe(consumer, manualAssignment);
        SetupListOffsets(connection, _ => consumer.Seek(new TopicPartitionOffset("test-topic", 0, 42)));
        using var recorder = new OffsetResetRecorder();

        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        await Assert.That(consumer.GetPosition(new TopicPartition("test-topic", 0))).IsEqualTo(42L);
        await Assert.That(recorder.Resets.Select(static reset => reset.Partition)).IsEquivalentTo(["1"]);
    }

    [Test]
    public async Task OffsetResets_SeekFromTheAssignedCallback_IsNotCounted()
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        await using Dekaf.Metadata.MetadataManager metadata = SetupOffsetResetCluster(connection, (0, -1), (1, -1));
        var listener = new CallbackListener();
        await using KafkaConsumer<string, string> consumer = CreateOffsetResetConsumer(
            connection, metadata, rebalanceListener: listener);
        listener.OnAssigned = _ => consumer.Seek(new TopicPartitionOffset("test-topic", 0, 42));
        consumer.Subscribe("test-topic");
        using var recorder = new OffsetResetRecorder();

        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        await Assert.That(consumer.GetPosition(new TopicPartition("test-topic", 0))).IsEqualTo(42L);
        await Assert.That(recorder.Resets.Select(static reset => reset.Partition)).IsEquivalentTo(["1"]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OffsetResets_FailedLookup_IsCountedOnlyWhenTheRetrySucceeds(bool manualAssignment)
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        await using Dekaf.Metadata.MetadataManager metadata = SetupOffsetResetCluster(connection, (0, -1), (1, -1));
        await using KafkaConsumer<string, string> consumer = CreateOffsetResetConsumer(connection, metadata);
        AssignOrSubscribe(consumer, manualAssignment);
        bool fail = true;
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call => ValueTask.FromResult(CreateOffsetResetResponse(
                call.Arg<ListOffsetsRequest>(),
                partition => fail && partition.PartitionIndex == 0
                    ? (-1, ErrorCode.TopicAuthorizationFailed)
                    : (100, ErrorCode.None))));
        using var recorder = new OffsetResetRecorder();

        await Assert.That(async () => await consumer.EnsureAssignmentAsync(CancellationToken.None)).Throws<KafkaException>();
        await Assert.That(recorder.Resets.Select(static reset => reset.Partition)).IsEquivalentTo(["1"]);

        fail = false;
        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        await Assert.That(recorder.Resets.Select(static reset => reset.Partition)).IsEquivalentTo(["1", "0"]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OffsetResets_PolicyNone_IsNotCounted(bool manualAssignment)
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        await using Dekaf.Metadata.MetadataManager metadata = SetupOffsetResetCluster(connection, (0, -1), (1, -1));
        await using KafkaConsumer<string, string> consumer = CreateOffsetResetConsumer(connection, metadata, AutoOffsetReset.None);
        AssignOrSubscribe(consumer, manualAssignment);
        using var recorder = new OffsetResetRecorder();

        await Assert.That(async () => await consumer.EnsureAssignmentAsync(CancellationToken.None)).Throws<KafkaException>();

        await Assert.That(recorder.Resets).IsEmpty();
    }

    [Test]
    public async Task OffsetResets_PartitionAddedLater_ReportsItsOwnPolicy()
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        await using Dekaf.Metadata.MetadataManager metadata = SetupOffsetResetCluster(connection, (0, -1), (1, -1));
        SetupConsumerGroupHeartbeat(connection, CreateAssignmentWithNewPartitions([0, 1], [1]));
        await using KafkaConsumer<string, string> consumer = CreateOffsetResetConsumer(
            connection, metadata, AutoOffsetReset.Latest, newPartitionsPolicy: AutoOffsetReset.Earliest);
        consumer.Subscribe("test-topic");
        using var recorder = new OffsetResetRecorder();

        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        await Assert.That(recorder.Resets.Select(static reset => $"{reset.Partition}:{reset.Policy}"))
            .IsEquivalentTo(["0:latest", "1:earliest"]);
    }

    [Test]
    public async Task OffsetResets_ThrowingListener_DoesNotStopPositionInitialization()
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        await using Dekaf.Metadata.MetadataManager metadata = SetupOffsetResetCluster(connection, (0, -1), (1, -1));
        await using KafkaConsumer<string, string> consumer = CreateOffsetResetConsumer(connection, metadata);
        consumer.Subscribe("test-topic");
        using var recorder = new OffsetResetRecorder(throwOnMeasurement: true);

        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        await Assert.That(recorder.Resets).Count().IsEqualTo(2);
        await Assert.That(GetFetchPositions(consumer)[new TopicPartition("test-topic", 0)]).IsEqualTo(100L);
        await Assert.That(GetFetchPositions(consumer)[new TopicPartition("test-topic", 1)]).IsEqualTo(101L);
    }

    [Test]
    [Arguments(AutoOffsetReset.Earliest)]
    [Arguments(AutoOffsetReset.None)]
    public async Task OffsetResets_LogTruncation_HasNoPolicyAndIsNotCountedForNone(AutoOffsetReset policy)
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        await using Dekaf.Metadata.MetadataManager metadata = SetupOffsetResetCluster(connection);
        await using KafkaConsumer<string, string> consumer = CreateOffsetResetConsumer(connection, metadata, policy);
        var partition = new TopicPartition("test-topic", 0);
        consumer.IncrementalAssign([new TopicPartitionOffset(partition.Topic, partition.Partition, 50)]);
        StageDivergingEpochReset(consumer, partition, endOffset: 42, epoch: 7, GetFetchBufferEpoch(consumer));
        CompleteDivergingEpochResets(consumer);
        using var recorder = new OffsetResetRecorder();

        if (policy == AutoOffsetReset.None)
        {
            await Assert.That(() => ClearFetchBufferForPendingCoordinatorRevocations(consumer)).ThrowsException();
            await Assert.That(recorder.Resets).IsEmpty();
            return;
        }

        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        await Assert.That(recorder.Resets).IsEquivalentTo(
            [new OffsetReset("test-topic", "0", "group-a", "log_truncation", Policy: null)]);
    }

    [Test]
    [Arguments(AutoOffsetReset.Earliest, "earliest")]
    [Arguments(AutoOffsetReset.Latest, "latest")]
    [Arguments(AutoOffsetReset.ByDuration, "by_duration")]
    public async Task OffsetResets_RecreatedTopic_IsNotReportedAsOutOfRange(AutoOffsetReset policy, string policyTag)
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        await using Dekaf.Metadata.MetadataManager metadata = SetupOffsetResetCluster(connection);
        await using KafkaConsumer<string, string> consumer = CreateOffsetResetConsumer(connection, metadata, policy);
        consumer.IncrementalAssign([new TopicPartitionOffset("test-topic", 0, 10)]);
        await InvokeHandleTopicIdentityChangesAsync(consumer);
        metadata.Metadata.Update(CreateMetadataResponse(Guid.NewGuid(), partitionCount: 2));
        using var recorder = new OffsetResetRecorder();

        await InvokeHandleTopicIdentityChangesAsync(consumer);
        await InvokeResolveSpecialOffsetsAsync(consumer, [s_partition0]);
        await InvokeResolveSpecialOffsetsAsync(consumer, [s_partition0]);

        await Assert.That(recorder.Resets).IsEquivalentTo(
            [new OffsetReset("test-topic", "0", "group-a", "topic_recreated", policyTag)]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OffsetResets_SeekDuringTheLookupOfAnAppliedReset_IsNotCounted(bool seekToBeginning)
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        await using Dekaf.Metadata.MetadataManager metadata = SetupOffsetResetCluster(connection);
        await using KafkaConsumer<string, string> consumer = CreateOffsetResetConsumer(connection, metadata);
        using var recorder = new OffsetResetRecorder();
        await ResetRecreatedTopicAsync(consumer, metadata);
        SetupListOffsets(connection, _ =>
        {
            if (seekToBeginning)
            {
                // Writes the same marker as the reset, so only the dropped reason tells them apart.
                consumer.SeekToBeginning(s_partition0);
            }
            else
            {
                consumer.Seek(new TopicPartitionOffset("test-topic", 0, 42));
            }
        });

        await InvokeResolveSpecialOffsetsAsync(consumer, [s_partition0]);

        await Assert.That(GetFetchPositions(consumer)[s_partition0]).IsEqualTo(seekToBeginning ? 100L : 42L);
        await Assert.That(recorder.Resets).IsEmpty();
    }

    [Test]
    public async Task OffsetResets_FailedLookupOfAnAppliedReset_IsCountedOnlyWhenTheRetrySucceeds()
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        await using Dekaf.Metadata.MetadataManager metadata = SetupOffsetResetCluster(connection);
        await using KafkaConsumer<string, string> consumer = CreateOffsetResetConsumer(connection, metadata);
        using var recorder = new OffsetResetRecorder();
        await ResetRecreatedTopicAsync(consumer, metadata);
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call => ValueTask.FromResult(CreateOffsetResetResponse(
                call.Arg<ListOffsetsRequest>(),
                static _ => (-1, ErrorCode.TopicAuthorizationFailed))));

        await Assert.That(async () => await InvokeResolveSpecialOffsetsAsync(consumer, [s_partition0])).Throws<KafkaException>();
        await Assert.That(recorder.Resets).IsEmpty();

        SetupListOffsets(connection);
        await InvokeResolveSpecialOffsetsAsync(consumer, [s_partition0]);

        await Assert.That(recorder.Resets).IsEquivalentTo(
            [new OffsetReset("test-topic", "0", "group-a", "topic_recreated", "earliest")]);
    }

    private static async Task ResetRecreatedTopicAsync(
        KafkaConsumer<string, string> consumer,
        Dekaf.Metadata.MetadataManager metadata)
    {
        consumer.IncrementalAssign([new TopicPartitionOffset("test-topic", 0, 10)]);
        await InvokeHandleTopicIdentityChangesAsync(consumer);
        metadata.Metadata.Update(CreateMetadataResponse(Guid.NewGuid(), partitionCount: 2));
        await InvokeHandleTopicIdentityChangesAsync(consumer);
    }

    private static Dekaf.Metadata.MetadataManager SetupOffsetResetCluster(
        IKafkaConnection connection,
        params (int Partition, long Offset)[] committedOffsets)
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        SetupConnectionPool(pool, connection);
        Dekaf.Metadata.MetadataManager metadata = CreateMetadataManager(pool);
        metadata.SetApiVersion(
            ApiKey.ListOffsets,
            ListOffsetsRequest.LowestSupportedVersion,
            ListOffsetsRequest.HighestSupportedVersion);
        SetupFindCoordinator(connection);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0, 1));
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(CreateOffsetFetchResponse(committedOffsets)));
        SetupListOffsets(connection);
        return metadata;
    }

    private static void SetupListOffsets(IKafkaConnection connection, Action<ListOffsetsRequest>? onRequest = null)
    {
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                ListOffsetsRequest request = call.Arg<ListOffsetsRequest>();
                onRequest?.Invoke(request);
                return ValueTask.FromResult(CreateOffsetResetResponse(
                    request,
                    static partition => (100 + partition.PartitionIndex, ErrorCode.None)));
            });
    }

    private static KafkaConsumer<string, string> CreateOffsetResetConsumer(
        IKafkaConnection connection,
        Dekaf.Metadata.MetadataManager metadata,
        AutoOffsetReset policy = AutoOffsetReset.Earliest,
        AutoOffsetReset? newPartitionsPolicy = null,
        IRebalanceListener? rebalanceListener = null,
        ILoggerFactory? loggerFactory = null)
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        SetupConnectionPool(pool, connection);
        return CreateGroupConsumer(
            pool,
            metadata,
            autoOffsetResetNewPartitions: newPartitionsPolicy,
            autoOffsetReset: policy,
            autoOffsetResetDuration: policy == AutoOffsetReset.ByDuration ? TimeSpan.FromMinutes(1) : null,
            rebalanceListener: rebalanceListener,
            loggerFactory: loggerFactory);
    }

    private static void AssignOrSubscribe(KafkaConsumer<string, string> consumer, bool manualAssignment)
    {
        if (manualAssignment)
        {
            consumer.Assign(new TopicPartition("test-topic", 0), new TopicPartition("test-topic", 1));
        }
        else
        {
            consumer.Subscribe("test-topic");
        }
    }
}
