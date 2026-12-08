using System.Collections.Concurrent;
using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using NSubstitute;

namespace Dekaf.Tests.Unit.Consumer;

public sealed partial class ConsumerRackAwarenessTests
{
    [Test]
    [Arguments(AutoOffsetReset.Earliest, "earliest", false)]
    [Arguments(AutoOffsetReset.Latest, "latest", false)]
    [Arguments(AutoOffsetReset.None, null, false)]
    [Arguments(AutoOffsetReset.Earliest, "earliest", true)]
    [Arguments(AutoOffsetReset.Latest, "latest", true)]
    [Arguments(AutoOffsetReset.None, null, true)]
    public async Task OffsetOutOfRange_CountsTheReset(AutoOffsetReset reset, string? policyTag, bool prefetch)
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection leader = Substitute.For<IKafkaConnection>();
        leader.SendAsync<FetchRequest, FetchResponse>(
                Arg.Any<FetchRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<FetchResponse>(CreateFetchResponse(-1, ErrorCode.OffsetOutOfRange)));
        leader.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<ListOffsetsResponse>(new ListOffsetsResponse
            {
                Topics = [new ListOffsetsResponseTopic
                {
                    Name = Topic,
                    Partitions = [new ListOffsetsResponsePartition { PartitionIndex = 0, ErrorCode = ErrorCode.None, Offset = 10 }]
                }]
            }));
        pool.GetConnectionByIndexAsync(1, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(leader));
        await using Dekaf.Metadata.MetadataManager metadata = CreateMetadataManager(pool);
        metadata.SetApiVersion(ApiKey.ListOffsets, ListOffsetsRequest.LowestSupportedVersion, ListOffsetsRequest.HighestSupportedVersion);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadata, "rack-a", reset);
        consumer.Assign(s_partition);
        SetInitialFetchPosition(consumer, 42);
        using var recorder = new OffsetResetRecorder();

        if (reset == AutoOffsetReset.None)
        {
            await Assert.That(async () => await InvokeReplicaFetchAsync(consumer, 1, prefetch)).Throws<KafkaException>();
            await Assert.That(recorder.Resets).IsEmpty();
            return;
        }

        await InvokeReplicaFetchAsync(consumer, 1, prefetch);
        await Assert.That(recorder.Resets).IsEmpty();

        // The next fetch looks up the offset first. Its own out-of-range error starts another reset.
        await InvokeReplicaFetchAsync(consumer, 1, prefetch);

        await Assert.That(recorder.Resets).IsEquivalentTo(
            [new OffsetReset(Topic, "0", Group: null, "out_of_range", policyTag)]);
    }

    [Test]
    [Arguments(false, 0)]
    [Arguments(true, 0)]
    [Arguments(false, 1)]
    [Arguments(true, 1)]
    [Arguments(false, 2)]
    [Arguments(true, 2)]
    public async Task OffsetOutOfRange_MissingRequestLeaderRetriesBeforeApplyingNone(bool prefetch, int gap)
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection previousLeader = Substitute.For<IKafkaConnection>();
        IKafkaConnection currentLeader = Substitute.For<IKafkaConnection>();
        pool.GetConnectionByIndexAsync(1, 0, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(previousLeader));
        pool.GetConnectionByIndexAsync(2, 0, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(currentLeader));
        await using Dekaf.Metadata.MetadataManager metadata = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadata, "rack-a", AutoOffsetReset.None);
        consumer.Assign(s_partition);
        SetInitialFetchPosition(consumer, 42);
        await Assert.That(await InvokeGroupPartitionsByBrokerAsync(consumer)).ContainsKey(1);

        var recoveredMetadata = new MetadataResponse
        {
            Brokers =
            [
                new BrokerMetadata { NodeId = 1, Host = "broker-1", Port = 9093, Rack = "rack-b" },
                new BrokerMetadata { NodeId = 2, Host = "broker-2", Port = 9094, Rack = "rack-a" }
            ],
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = Topic,
                    Partitions =
                    [
                        new PartitionMetadata
                        {
                            ErrorCode = ErrorCode.None,
                            PartitionIndex = 0,
                            LeaderId = 2,
                            LeaderEpoch = 6,
                            ReplicaNodes = [1, 2],
                            IsrNodes = [1, 2]
                        }
                    ]
                }
            ]
        };
        // Cover an absent topic, an out-of-range partition, and a null partition slot.
        // Broker grouping precedes the gap; request construction observes the gap.
        metadata.Metadata.Update(new MetadataResponse
        {
            Brokers = recoveredMetadata.Brokers,
            Topics = gap == 0 ? [] :
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = Topic,
                    Partitions = gap == 1 ? [] :
                    [
                        new PartitionMetadata
                        {
                            ErrorCode = ErrorCode.None,
                            PartitionIndex = 1,
                            LeaderId = 2,
                            LeaderEpoch = 6,
                            ReplicaNodes = [1, 2],
                            IsrNodes = [1, 2]
                        }
                    ]
                }
            ]
        });
        long retryOffset = -1;
        previousLeader.SendAsync<FetchRequest, FetchResponse>(
                Arg.Any<FetchRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                metadata.Metadata.Update(recoveredMetadata);
                return new ValueTask<FetchResponse>(CreateFetchResponse(-1, ErrorCode.OffsetOutOfRange));
            });
        currentLeader.SendAsync<FetchRequest, FetchResponse>(
                Arg.Any<FetchRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                retryOffset = call.Arg<FetchRequest>().Topics[0].Partitions[0].FetchOffset;
                return new ValueTask<FetchResponse>(CreateFetchResponse(-1, ErrorCode.OffsetOutOfRange));
            });

        // An unverified broker cannot authorize either a reset or the None exception.
        await InvokeReplicaFetchAsync(consumer, 1, prefetch);
        await Assert.That(GetFetchPosition(consumer)).IsEqualTo(42);
        await Assert.That(consumer.GetPosition(s_partition)).IsEqualTo(42);
        Dictionary<int, List<TopicPartition>> routing = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(routing).ContainsKey(2);
        await Assert.That(routing).DoesNotContainKey(1);
        await Assert.That(async () => await InvokeReplicaFetchAsync(consumer, 2, prefetch))
            .Throws<KafkaException>();
        await Assert.That(retryOffset).IsEqualTo(42);
        await Assert.That(GetFetchPosition(consumer)).IsEqualTo(42);
    }

    [Test]
    [Arguments(AutoOffsetReset.Earliest, false)]
    [Arguments(AutoOffsetReset.Latest, false)]
    [Arguments(AutoOffsetReset.None, false)]
    [Arguments(AutoOffsetReset.Earliest, true)]
    [Arguments(AutoOffsetReset.Latest, true)]
    [Arguments(AutoOffsetReset.None, true)]
    public async Task OffsetOutOfRange_StaleLeaderRoutingRetriesCurrentLeaderBeforeReset(
        AutoOffsetReset reset, bool prefetch)
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection previousLeader = Substitute.For<IKafkaConnection>();
        IKafkaConnection currentLeader = Substitute.For<IKafkaConnection>();
        long previousLeaderOffset = -1;
        long currentLeaderOffset = -1;
        previousLeader.SendAsync<FetchRequest, FetchResponse>(
                Arg.Any<FetchRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                previousLeaderOffset = call.Arg<FetchRequest>().Topics[0].Partitions[0].FetchOffset;
                return new ValueTask<FetchResponse>(CreateFetchResponse(-1, ErrorCode.OffsetOutOfRange));
            });
        currentLeader.SendAsync<FetchRequest, FetchResponse>(
                Arg.Any<FetchRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                currentLeaderOffset = call.Arg<FetchRequest>().Topics[0].Partitions[0].FetchOffset;
                return new ValueTask<FetchResponse>(CreateFetchResponse(-1, ErrorCode.OffsetOutOfRange));
            });
        pool.GetConnectionByIndexAsync(1, 0, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(previousLeader));
        pool.GetConnectionByIndexAsync(2, 0, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(currentLeader));
        await using Dekaf.Metadata.MetadataManager metadata = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadata, "rack-a", reset);
        consumer.Assign(s_partition);
        SetInitialFetchPosition(consumer, 42);

        // Cache routing without ever selecting a preferred replica. Metadata changes
        // after grouping selected broker 1, but before that fetch captures its snapshot.
        Dictionary<int, List<TopicPartition>> originalRouting = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(originalRouting).ContainsKey(1);
        await Assert.That(metadata.TryUpdatePartitionLeader(Topic, 0, 2, 6)).IsTrue();
        await InvokeReplicaFetchAsync(consumer, 1, prefetch);

        await Assert.That(previousLeaderOffset).IsEqualTo(42);
        await Assert.That(GetFetchPosition(consumer)).IsEqualTo(42);
        await Assert.That(consumer.GetPosition(s_partition)).IsEqualTo(42);
        Dictionary<int, List<TopicPartition>> retryRouting = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(retryRouting).ContainsKey(2);
        await Assert.That(retryRouting).DoesNotContainKey(1);
        if (reset == AutoOffsetReset.None)
        {
            await Assert.That(async () => await InvokeReplicaFetchAsync(consumer, 2, prefetch))
                .Throws<KafkaException>();
            await Assert.That(GetFetchPosition(consumer)).IsEqualTo(42);
        }
        else
        {
            await InvokeReplicaFetchAsync(consumer, 2, prefetch);
            long expected = reset == AutoOffsetReset.Earliest ? -2L : -1L;
            await Assert.That(GetFetchPosition(consumer)).IsEqualTo(expected);
            await Assert.That(consumer.GetRawPosition(s_partition)).IsEqualTo(expected);
        }

        await Assert.That(currentLeaderOffset).IsEqualTo(42);
    }

    [Test]
    [Arguments(AutoOffsetReset.Earliest, false)]
    [Arguments(AutoOffsetReset.Latest, false)]
    [Arguments(AutoOffsetReset.None, false)]
    [Arguments(AutoOffsetReset.Earliest, true)]
    [Arguments(AutoOffsetReset.Latest, true)]
    [Arguments(AutoOffsetReset.None, true)]
    public async Task FollowerOffsetOutOfRange_RetriesLeaderBeforeReset(
        AutoOffsetReset reset, bool prefetch)
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection leader = Substitute.For<IKafkaConnection>();
        IKafkaConnection follower = Substitute.For<IKafkaConnection>();
        bool leaderReturnsError = false;
        long leaderRequestedOffset = -1;
        long followerRequestedOffset = -1;
        leader.SendAsync<FetchRequest, FetchResponse>(
                Arg.Any<FetchRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                leaderRequestedOffset = call.Arg<FetchRequest>().Topics[0].Partitions[0].FetchOffset;
                return new ValueTask<FetchResponse>(CreateFetchResponse(2,
                    leaderReturnsError ? ErrorCode.OffsetOutOfRange : ErrorCode.None));
            });
        follower.SendAsync<FetchRequest, FetchResponse>(
                Arg.Any<FetchRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                followerRequestedOffset = call.Arg<FetchRequest>().Topics[0].Partitions[0].FetchOffset;
                return new ValueTask<FetchResponse>(CreateFetchResponse(-1, ErrorCode.OffsetOutOfRange));
            });
        pool.GetConnectionByIndexAsync(1, 0, Arg.Any<CancellationToken>()).Returns(new ValueTask<IKafkaConnection>(leader));
        pool.GetConnectionByIndexAsync(2, 0, Arg.Any<CancellationToken>()).Returns(new ValueTask<IKafkaConnection>(follower));
        await using Dekaf.Metadata.MetadataManager metadata = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadata, "rack-a", reset);
        consumer.Assign(s_partition);
        SetInitialFetchPosition(consumer, 42);

        await InvokeReplicaFetchAsync(consumer, 1, prefetch);
        await Assert.That(await InvokeGroupPartitionsByBrokerAsync(consumer)).ContainsKey(2);
        await InvokeReplicaFetchAsync(consumer, 2, prefetch);

        await Assert.That(followerRequestedOffset).IsEqualTo(42);
        await Assert.That(GetFetchPosition(consumer)).IsEqualTo(42);
        await Assert.That(consumer.GetPosition(s_partition)).IsEqualTo(42);
        await Assert.That(await InvokeGroupPartitionsByBrokerAsync(consumer)).ContainsKey(1);

        leaderReturnsError = true;
        if (reset == AutoOffsetReset.None)
        {
            await Assert.That(async () => await InvokeReplicaFetchAsync(consumer, 1, prefetch))
                .Throws<KafkaException>();
            await Assert.That(GetFetchPosition(consumer)).IsEqualTo(42);
        }
        else
        {
            await InvokeReplicaFetchAsync(consumer, 1, prefetch);
            long expected = reset == AutoOffsetReset.Earliest ? -2L : -1L;
            await Assert.That(GetFetchPosition(consumer)).IsEqualTo(expected);
            await Assert.That(consumer.GetRawPosition(s_partition)).IsEqualTo(expected);
        }

        await Assert.That(leaderRequestedOffset).IsEqualTo(42);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OffsetOutOfRange_UnrelatedMetadataRefreshStillAllowsLeaderReset(bool prefetch)
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        TaskCompletionSource started = NewFetchSignal();
        var response = new TaskCompletionSource<FetchResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.SendAsync<FetchRequest, FetchResponse>(
                Arg.Any<FetchRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                started.TrySetResult();
                return new ValueTask<FetchResponse>(response.Task);
            });
        pool.GetConnectionByIndexAsync(1, 0, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(connection));
        await using Dekaf.Metadata.MetadataManager metadata = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadata, "rack-a", AutoOffsetReset.Latest);
        consumer.Assign(s_partition);
        SetInitialFetchPosition(consumer, 42);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Dekaf.Metadata.ClusterMetadataSnapshot snapshot = metadata.Metadata.CaptureSnapshot();
        Task fetch = InvokeReplicaFetchAsync(consumer, 1, prefetch).AsTask();
        try
        {
            await started.Task.WaitAsync(timeout.Token);
            // Replace the cluster snapshot while preserving this partition's leader and epoch.
            metadata.Metadata.Update(new MetadataResponse
            {
                Brokers =
                [
                    new BrokerMetadata { NodeId = 1, Host = "broker-1", Port = 9093, Rack = "rack-b" },
                    new BrokerMetadata { NodeId = 2, Host = "broker-2", Port = 9094, Rack = "rack-a" }
                ],
                Topics = []
            }, mergeTopics: true);
            await Assert.That(ReferenceEquals(snapshot, metadata.Metadata.CaptureSnapshot())).IsFalse();
        }
        finally
        {
            response.TrySetResult(CreateFetchResponse(-1, ErrorCode.OffsetOutOfRange));
            await fetch.WaitAsync(timeout.Token);
        }

        await Assert.That(GetFetchPosition(consumer)).IsEqualTo(-1);
        await Assert.That(consumer.GetRawPosition(s_partition)).IsEqualTo(-1);
    }
    [Test]
    [Arguments(false, 1, 2, AutoOffsetReset.None)]
    [Arguments(false, 1, 2, AutoOffsetReset.Earliest)]
    [Arguments(false, 1, 2, AutoOffsetReset.Latest)]
    [Arguments(true, 1, 2, AutoOffsetReset.None)]
    [Arguments(true, 1, 2, AutoOffsetReset.Earliest)]
    [Arguments(true, 1, 2, AutoOffsetReset.Latest)]
    [Arguments(false, 2, 2, AutoOffsetReset.None)]
    [Arguments(false, 2, 2, AutoOffsetReset.Earliest)]
    [Arguments(false, 2, 2, AutoOffsetReset.Latest)]
    [Arguments(true, 2, 2, AutoOffsetReset.None)]
    [Arguments(true, 2, 2, AutoOffsetReset.Earliest)]
    [Arguments(true, 2, 2, AutoOffsetReset.Latest)]
    [Arguments(false, 1, 1, AutoOffsetReset.None)]
    [Arguments(false, 1, 1, AutoOffsetReset.Earliest)]
    [Arguments(false, 1, 1, AutoOffsetReset.Latest)]
    [Arguments(true, 1, 1, AutoOffsetReset.None)]
    [Arguments(true, 1, 1, AutoOffsetReset.Earliest)]
    [Arguments(true, 1, 1, AutoOffsetReset.Latest)]
    public async Task OffsetOutOfRange_ChangedLeaderOrEpochCannotReset(
        bool prefetch, int requestedBroker, int newLeader, AutoOffsetReset reset)
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        TaskCompletionSource started = NewFetchSignal();
        var response = new TaskCompletionSource<FetchResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.SendAsync<FetchRequest, FetchResponse>(
                Arg.Any<FetchRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                started.TrySetResult();
                return new ValueTask<FetchResponse>(response.Task);
            });
        pool.GetConnectionByIndexAsync(requestedBroker, 0, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(connection));
        await using Dekaf.Metadata.MetadataManager metadata = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadata, "rack-a", reset);
        consumer.Assign(s_partition);
        SetInitialFetchPosition(consumer, 42);
        // Populate routing before the response is held across the metadata change.
        await Assert.That(await InvokeGroupPartitionsByBrokerAsync(consumer)).ContainsKey(1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task fetch = InvokeReplicaFetchAsync(consumer, requestedBroker, prefetch).AsTask();
        try
        {
            await started.Task.WaitAsync(timeout.Token);
            await Assert.That(metadata.TryUpdatePartitionLeader(Topic, 0, newLeader, 6)).IsTrue();
        }
        finally
        {
            response.TrySetResult(CreateFetchResponse(-1, ErrorCode.OffsetOutOfRange));
            await fetch.WaitAsync(timeout.Token);
        }

        await Assert.That(GetFetchPosition(consumer)).IsEqualTo(42);
        await Assert.That(consumer.GetPosition(s_partition)).IsEqualTo(42);
        await Assert.That(await InvokeGroupPartitionsByBrokerAsync(consumer)).ContainsKey(newLeader);
    }

    [Test]
    [Arguments(false, 1, 0, AutoOffsetReset.None)]
    [Arguments(false, 1, 0, AutoOffsetReset.Earliest)]
    [Arguments(false, 1, 0, AutoOffsetReset.Latest)]
    [Arguments(true, 1, 0, AutoOffsetReset.None)]
    [Arguments(true, 1, 0, AutoOffsetReset.Earliest)]
    [Arguments(true, 1, 0, AutoOffsetReset.Latest)]
    [Arguments(false, 2, 0, AutoOffsetReset.None)]
    [Arguments(false, 2, 0, AutoOffsetReset.Earliest)]
    [Arguments(false, 2, 0, AutoOffsetReset.Latest)]
    [Arguments(true, 2, 0, AutoOffsetReset.None)]
    [Arguments(true, 2, 0, AutoOffsetReset.Earliest)]
    [Arguments(true, 2, 0, AutoOffsetReset.Latest)]
    [Arguments(false, 1, 1, AutoOffsetReset.None)]
    [Arguments(false, 1, 1, AutoOffsetReset.Earliest)]
    [Arguments(false, 1, 1, AutoOffsetReset.Latest)]
    [Arguments(true, 1, 1, AutoOffsetReset.None)]
    [Arguments(true, 1, 1, AutoOffsetReset.Earliest)]
    [Arguments(true, 1, 1, AutoOffsetReset.Latest)]
    [Arguments(false, 2, 1, AutoOffsetReset.None)]
    [Arguments(false, 2, 1, AutoOffsetReset.Earliest)]
    [Arguments(false, 2, 1, AutoOffsetReset.Latest)]
    [Arguments(true, 2, 1, AutoOffsetReset.None)]
    [Arguments(true, 2, 1, AutoOffsetReset.Earliest)]
    [Arguments(true, 2, 1, AutoOffsetReset.Latest)]
    [Arguments(false, 1, 2, AutoOffsetReset.None)]
    [Arguments(false, 1, 2, AutoOffsetReset.Earliest)]
    [Arguments(false, 1, 2, AutoOffsetReset.Latest)]
    [Arguments(true, 1, 2, AutoOffsetReset.None)]
    [Arguments(true, 1, 2, AutoOffsetReset.Earliest)]
    [Arguments(true, 1, 2, AutoOffsetReset.Latest)]
    [Arguments(false, 2, 2, AutoOffsetReset.None)]
    [Arguments(false, 2, 2, AutoOffsetReset.Earliest)]
    [Arguments(false, 2, 2, AutoOffsetReset.Latest)]
    [Arguments(true, 2, 2, AutoOffsetReset.None)]
    [Arguments(true, 2, 2, AutoOffsetReset.Earliest)]
    [Arguments(true, 2, 2, AutoOffsetReset.Latest)]
    public async Task OffsetOutOfRange_StaleResponseCannotOverwriteSeekOrAssignment(
        bool prefetch, int requestedBroker, int mutation, AutoOffsetReset reset)
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        TaskCompletionSource started = NewFetchSignal();
        var response = new TaskCompletionSource<FetchResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.SendAsync<FetchRequest, FetchResponse>(
                Arg.Any<FetchRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                started.TrySetResult();
                return new ValueTask<FetchResponse>(response.Task);
            });
        pool.GetConnectionByIndexAsync(requestedBroker, 0, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(connection));
        await using Dekaf.Metadata.MetadataManager metadata = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadata, "rack-a", reset);
        consumer.Assign(s_partition);
        SetInitialFetchPosition(consumer, 42);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task fetch = InvokeReplicaFetchAsync(consumer, requestedBroker, prefetch).AsTask();
        try
        {
            await started.Task.WaitAsync(timeout.Token);
            if (mutation == 0)
            {
                consumer.Seek(new TopicPartitionOffset(Topic, 0, 99));
            }
            else
            {
                consumer.Unassign();
                if (mutation == 2)
                {
                    consumer.Assign(s_partition);
                    SetInitialFetchPosition(consumer, 99);
                }
            }
        }
        finally
        {
            response.TrySetResult(CreateFetchResponse(-1, ErrorCode.OffsetOutOfRange));
            await fetch.WaitAsync(timeout.Token);
        }

        if (mutation == 1)
        {
            await Assert.That(consumer.GetPosition(s_partition)).IsNull();
            await Assert.That(FetchPositions(consumer)).DoesNotContainKey(s_partition);
        }
        else
        {
            await Assert.That(GetFetchPosition(consumer)).IsEqualTo(99);
            await Assert.That(consumer.GetPosition(s_partition)).IsEqualTo(99);
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task OffsetOutOfRange_DurationLookupRechecksLeaderAndSeek(bool prefetch, bool seek)
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        TaskCompletionSource lookupStarted = NewFetchSignal();
        var lookup = new TaskCompletionSource<ListOffsetsResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.SendAsync<FetchRequest, FetchResponse>(
                Arg.Any<FetchRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<FetchResponse>(CreateFetchResponse(-1, ErrorCode.OffsetOutOfRange)));
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                lookupStarted.TrySetResult();
                return new ValueTask<ListOffsetsResponse>(lookup.Task);
            });
        // Offset-control requests use a separate connection index from fetches.
        pool.GetConnectionByIndexAsync(1, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new ValueTask<IKafkaConnection>(connection));
        await using Dekaf.Metadata.MetadataManager metadata = CreateMetadataManager(pool);
        metadata.SetApiVersion(ApiKey.ListOffsets, ListOffsetsRequest.LowestSupportedVersion, ListOffsetsRequest.HighestSupportedVersion);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadata, "rack-a", AutoOffsetReset.ByDuration);
        consumer.Assign(s_partition);
        SetInitialFetchPosition(consumer, 42);
        await Assert.That(await InvokeGroupPartitionsByBrokerAsync(consumer)).ContainsKey(1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task fetch = InvokeReplicaFetchAsync(consumer, 1, prefetch).AsTask();
        try
        {
            await lookupStarted.Task.WaitAsync(timeout.Token);
            if (seek)
            {
                consumer.Seek(new TopicPartitionOffset(Topic, 0, 99));
            }
            else
            {
                await Assert.That(metadata.TryUpdatePartitionLeader(Topic, 0, 2, 6)).IsTrue();
            }
        }
        finally
        {
            lookup.TrySetResult(new ListOffsetsResponse
            {
                Topics =
                [
                    new ListOffsetsResponseTopic
                    {
                        Name = Topic,
                        Partitions = [new ListOffsetsResponsePartition { PartitionIndex = 0, ErrorCode = ErrorCode.None, Offset = 10 }]
                    }
                ]
            });
            await fetch.WaitAsync(timeout.Token);
        }

        await Assert.That(GetFetchPosition(consumer)).IsEqualTo(seek ? 99 : 42);
        await Assert.That(consumer.GetPosition(s_partition)).IsEqualTo(seek ? 99 : 42);
        await Assert.That(await InvokeGroupPartitionsByBrokerAsync(consumer)).ContainsKey(seek ? 1 : 2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ManualAssignmentInitialization_SeekDuringOffsetLookupWins(bool seek)
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        TaskCompletionSource lookupStarted = NewFetchSignal();
        var lookup = new TaskCompletionSource<ListOffsetsResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                lookupStarted.TrySetResult();
                return new ValueTask<ListOffsetsResponse>(lookup.Task);
            });
        pool.GetConnectionByIndexAsync(1, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new ValueTask<IKafkaConnection>(connection));
        await using Dekaf.Metadata.MetadataManager metadata = CreateMetadataManager(pool);
        metadata.SetApiVersion(ApiKey.ListOffsets, ListOffsetsRequest.LowestSupportedVersion, ListOffsetsRequest.HighestSupportedVersion);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadata, "rack-a", AutoOffsetReset.ByDuration);
        consumer.Assign(s_partition);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task initialize = ((ValueTask)typeof(KafkaConsumer<string, string>)
            .GetMethod("InitializeManualAssignmentPositionsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(consumer, [new List<TopicPartition> { s_partition }, CancellationToken.None])!).AsTask();
        try
        {
            // Seek does not take the assignment lock that initialization holds.
            await lookupStarted.Task.WaitAsync(timeout.Token);
            if (seek)
            {
                consumer.Seek(new TopicPartitionOffset(Topic, 0, 99));
            }
        }
        finally
        {
            lookup.TrySetResult(new ListOffsetsResponse
            {
                Topics =
                [
                    new ListOffsetsResponseTopic
                    {
                        Name = Topic,
                        Partitions = [new ListOffsetsResponsePartition { PartitionIndex = 0, ErrorCode = ErrorCode.None, Offset = 10 }]
                    }
                ]
            });
            await initialize.WaitAsync(timeout.Token);
        }

        await Assert.That(GetFetchPosition(consumer)).IsEqualTo(seek ? 99 : 10);
        await Assert.That(consumer.GetPosition(s_partition)).IsEqualTo(seek ? 99 : 10);
    }

    [Test]
    public async Task ManualAssignmentInitialization_SeekBeforeResetSkipsNonePolicy()
    {
        // A Seek that lands while the OffsetFetch awaits leaves the partition positioned when the
        // reset branch runs; AutoOffsetReset.None must not throw for it.
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using Dekaf.Metadata.MetadataManager metadata = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadata, "rack-a", AutoOffsetReset.None);
        consumer.Assign(s_partition);
        consumer.Seek(new TopicPartitionOffset(Topic, 0, 99));

        await ((ValueTask)typeof(KafkaConsumer<string, string>)
            .GetMethod("InitializeManualAssignmentPositionsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(consumer, [new List<TopicPartition> { s_partition }, CancellationToken.None])!);

        await Assert.That(GetFetchPosition(consumer)).IsEqualTo(99);
        await Assert.That(consumer.GetPosition(s_partition)).IsEqualTo(99);
        await pool.DidNotReceiveWithAnyArgs().GetConnectionByIndexAsync(default, default, default);
    }

    private static TaskCompletionSource NewFetchSignal()
    {
        return new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    [Test]
    [Arguments(false, AutoOffsetReset.Earliest)]
    [Arguments(true, AutoOffsetReset.Earliest)]
    [Arguments(false, AutoOffsetReset.Latest)]
    [Arguments(true, AutoOffsetReset.Latest)]
    [Arguments(false, AutoOffsetReset.ByDuration)]
    [Arguments(true, AutoOffsetReset.ByDuration)]
    [Arguments(false, AutoOffsetReset.None)]
    [Arguments(true, AutoOffsetReset.None)]
    public async Task OffsetOutOfRange_LeaderCannotChangeBetweenValidationAndCommit(bool prefetch, AutoOffsetReset reset)
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        connection.SendAsync<FetchRequest, FetchResponse>(
                Arg.Any<FetchRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<FetchResponse>(CreateFetchResponse(-1, ErrorCode.OffsetOutOfRange)));
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<ListOffsetsResponse>(new ListOffsetsResponse
            {
                Topics = [new ListOffsetsResponseTopic
                {
                    Name = Topic,
                    Partitions = [new ListOffsetsResponsePartition { PartitionIndex = 0, ErrorCode = ErrorCode.None, Offset = 10 }]
                }]
            }));
        pool.GetConnectionByIndexAsync(1, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(connection));
        await using Dekaf.Metadata.MetadataManager metadata = CreateMetadataManager(pool);
        metadata.SetApiVersion(ApiKey.ListOffsets, ListOffsetsRequest.LowestSupportedVersion, ListOffsetsRequest.HighestSupportedVersion);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadata, "rack-a", reset);
        consumer.Assign(s_partition);
        SetInitialFetchPosition(consumer, 42);
        int probes = 0;
        bool leaderChangedBeforeCommit = false;
        // The mock transport and duration lookup complete synchronously. Run the
        // cold-path hook on that same thread; a separate thread attempts publication.
        await Task.Run(async () =>
        {
            KafkaConsumer<string, string>.BeforeOffsetResetCommitForTest = () =>
            {
                probes++;
                var publisher = new Thread(() =>
                {
                    if (!Monitor.TryEnter(metadata.Metadata.UpdateLock))
                    {
                        return;
                    }

                    try
                    {
                        leaderChangedBeforeCommit = metadata.TryUpdatePartitionLeader(Topic, 0, 2, 6);
                    }
                    finally
                    {
                        Monitor.Exit(metadata.Metadata.UpdateLock);
                    }
                })
                {
                    IsBackground = true
                };
                publisher.Start();
                if (!publisher.Join(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("Metadata publication probe did not finish.");
                }
            };
            try
            {
                if (reset == AutoOffsetReset.None)
                {
                    await Assert.That(async () => await InvokeReplicaFetchAsync(consumer, 1, prefetch))
                        .Throws<KafkaException>();
                }
                else
                {
                    await InvokeReplicaFetchAsync(consumer, 1, prefetch);
                }
            }
            finally
            {
                KafkaConsumer<string, string>.BeforeOffsetResetCommitForTest = null;
            }
        });
        await Assert.That(probes).IsEqualTo(1);
        await Assert.That(leaderChangedBeforeCommit).IsFalse();
        long expected = reset switch
        {
            AutoOffsetReset.Earliest => -2L,
            AutoOffsetReset.Latest => -1L,
            AutoOffsetReset.None => 42L,
            _ => 10L
        };
        await Assert.That(GetFetchPosition(consumer)).IsEqualTo(expected);
        await Assert.That(consumer.GetRawPosition(s_partition)).IsEqualTo(expected);
        // Publication must be possible again once the reset has committed.
        await Assert.That(metadata.TryUpdatePartitionLeader(Topic, 0, 2, 6)).IsTrue();
    }

    /// <summary>
    /// Fetches from <paramref name="brokerId"/>, then throws the partition error the fetch queued,
    /// if any, as the consume call that reaches it would: with auto.offset.reset 'none', an
    /// out-of-range position becomes a queued error of the partition, not an exception of the fetch.
    /// </summary>
    private static async ValueTask InvokeReplicaFetchAsync(KafkaConsumer<string, string> consumer, int brokerId, bool prefetch)
    {
        if (!prefetch)
        {
            List<PendingFetchData>? fetched = await InvokeFetchFromBrokerForItemsAsync(consumer, brokerId, [s_partition]);
            try
            {
                ThrowQueuedPartitionError(fetched ?? []);
            }
            finally
            {
                DisposeAndReturn(fetched);
            }

            return;
        }

        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "PrefetchFromBrokerAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (ValueTask)method.Invoke(consumer,
            [brokerId, new List<TopicPartition> { s_partition }, 0, 1, 0, GetFetchBufferEpoch(consumer), CancellationToken.None])!;

        var buffer = (MpscFetchBuffer)typeof(KafkaConsumer<string, string>)
            .GetField("_prefetchBuffer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(consumer)!;
        var prefetched = new List<PendingFetchData>();
        while (buffer.TryRead(out PendingFetchData? item))
        {
            prefetched.Add(item);
        }

        try
        {
            ThrowQueuedPartitionError(prefetched);
        }
        finally
        {
            foreach (PendingFetchData item in prefetched)
            {
                item.Dispose();
            }
        }
    }

    private static void ThrowQueuedPartitionError(List<PendingFetchData> fetched)
    {
        foreach (PendingFetchData pending in fetched)
        {
            if (pending.IsError)
            {
                pending.EagerParseAll();
            }
        }
    }

    private static void SetInitialFetchPosition(KafkaConsumer<string, string> consumer, long offset)
    {
        // Install initial state without staging Seek's pending-buffer-clear marker.
        FetchPositions(consumer)[s_partition] = offset;
        typeof(KafkaConsumer<string, string>).GetMethod("SetPosition", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(consumer, [s_partition, offset, false]);
    }

    private static long GetFetchPosition(KafkaConsumer<string, string> consumer)
    {
        return FetchPositions(consumer)[s_partition];
    }

    private static ConcurrentDictionary<TopicPartition, long> FetchPositions(KafkaConsumer<string, string> consumer)
    {
        return (ConcurrentDictionary<TopicPartition, long>)typeof(KafkaConsumer<string, string>)
            .GetField("_fetchPositions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(consumer)!;
    }
}
