using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Dekaf.Consumer;
using Dekaf.Protocol.Records;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// Rebalance callbacks run inside a read, as in librdkafka and the Java client: a callback that
/// the heartbeat makes due while the application is between reads waits for its next read.
/// </summary>
public sealed partial class ConsumerAssignmentFastPathTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(10_000)]
    public async Task ZeroTimeoutPoll_AfterFenceOrOverdueRevocation_ClearsLostAssignmentWithoutRejoining(
        bool overdue, CancellationToken cancellationToken)
    {
        var listener = new CallbackListener();
        await using CallbackHarness harness = await CreateCallbackHarnessAsync(
            listener,
            AssignedResponse(1, 0, 1),
            overdue ? AssignedResponse(2, 0) : FencedResponse());
        KafkaConsumer<string, string> consumer = harness.Consumer;
        MarkInitialized(consumer);
        ConsumerCoordinator coordinator = GetCoordinator(consumer);
        InvokePrivate(consumer, "EnqueuePendingFetch", CreateFetch(s_partition0, baseOffset: 10));
        int losses = 0;
        listener.OnLost = _ => losses++;
        if (overdue)
        {
            await InvokeSteadyHeartbeatAsync(coordinator);
            s_lastPollTimestampField.SetValue(coordinator, Stopwatch.GetTimestamp() - (Stopwatch.Frequency * 600L));
        }
        else
        {
            // The heartbeat loop converts the broker's fence into a queued loss.
            const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Instance;
            typeof(ConsumerCoordinator).GetField("_heartbeatIntervalMs", Flags)!.SetValue(coordinator, 1);
            await (Task)typeof(ConsumerCoordinator).GetMethod("ConsumerProtocolHeartbeatLoopAsync", Flags)!
                .Invoke(coordinator, [cancellationToken])!;
        }

        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.Zero, cancellationToken)).IsNull();
        await Assert.That(losses).IsEqualTo(1);
        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Unjoined);
        await Assert.That(coordinator.IsMembershipLost).IsTrue();
        await Assert.That(consumer.Assignment).IsEmpty();
        await Assert.That(GetPendingFetches(consumer)).IsEmpty();
        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.Zero, cancellationToken)).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(10_000)]
    public async Task BufferedBatch_DeliversRevocationBeforeNextRetainedBatch(bool raw, CancellationToken cancellationToken)
    {
        var listener = new CallbackListener();
        await using CallbackHarness harness = await CreateCallbackHarnessAsync(
            listener,
            AssignedResponse(1, 0, 1),
            AssignedResponse(2, 0));
        KafkaConsumer<string, string> consumer = harness.Consumer;
        MarkInitialized(consumer);
        InvokePrivate(consumer, "EnqueuePendingFetch", CreateFetch(s_partition0, baseOffset: 10));

        if (raw)
        {
            await VerifyAsync(consumer.ConsumeRawBatchAsync(cancellationToken), static batch => batch.First().Offset);
        }
        else
        {
            await VerifyAsync(consumer.ConsumeBatchAsync(cancellationToken), static batch => batch.First().Offset);
        }

        async Task VerifyAsync<TBatch>(IAsyncEnumerable<TBatch> stream, Func<TBatch, long> readFirstOffset)
        {
            await using IAsyncEnumerator<TBatch> batches = stream.GetAsyncEnumerator(cancellationToken);
            await Assert.That(await batches.MoveNextAsync()).IsTrue();
            await Assert.That(readFirstOffset(batches.Current)).IsEqualTo(10);
            int revocations = 0;
            listener.OnRevoked = _ => revocations++;
            await InvokeSteadyHeartbeatAsync(GetCoordinator(consumer));
            await Assert.That(revocations).IsEqualTo(0);

            await Assert.That(await batches.MoveNextAsync()).IsTrue();
            await Assert.That(revocations).IsEqualTo(1);
            await Assert.That(consumer.Assignment).DoesNotContain(s_partition1);
            await Assert.That(readFirstOffset(batches.Current)).IsEqualTo(11);
        }
    }

    [Test]
    [Timeout(10_000)]
    public async Task BufferedStream_DeliversRevocationBeforeNextRetainedRecord(CancellationToken cancellationToken)
    {
        var listener = new CallbackListener();
        await using CallbackHarness harness = await CreateCallbackHarnessAsync(
            listener,
            AssignedResponse(1, 0, 1),
            AssignedResponse(2, 0));
        KafkaConsumer<string, string> consumer = harness.Consumer;
        MarkInitialized(consumer);
        InvokePrivate(consumer, "EnqueuePendingFetch", CreateFetch(s_partition0, baseOffset: 10));
        await using IAsyncEnumerator<ConsumeResult<string, string>> records = consumer.ConsumeAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);

        await Assert.That(await records.MoveNextAsync()).IsTrue();
        await Assert.That(records.Current.Offset).IsEqualTo(10);
        int revocations = 0;
        listener.OnRevoked = _ => revocations++;
        await InvokeSteadyHeartbeatAsync(GetCoordinator(consumer));
        await Assert.That(revocations).IsEqualTo(0);

        await Assert.That(await records.MoveNextAsync()).IsTrue();
        await Assert.That(revocations).IsEqualTo(1);
        await Assert.That(consumer.Assignment).DoesNotContain(s_partition1);
        await Assert.That(records.Current.Offset).IsEqualTo(11);
        await Assert.That(await records.MoveNextAsync()).IsTrue();
        await Assert.That(records.Current.Offset).IsEqualTo(12);
        await Assert.That(revocations).IsEqualTo(1);
    }

    [Test]
    public async Task ZeroTimeoutPoll_ProtectsMembershipOnlyDuringCallbackDelivery()
    {
        var listener = new CallbackListener();
        await using CallbackHarness harness = await CreateCallbackHarnessAsync(
            listener,
            AssignedResponse(1, 0, 1),
            AssignedResponse(2, 0));
        KafkaConsumer<string, string> consumer = harness.Consumer;
        MarkInitialized(consumer);
        ConsumerCoordinator coordinator = GetCoordinator(consumer);

        bool protectedDuringCallback = false;
        listener.OnRevoked = _ => protectedDuringCallback = CanPollAfterDeadline();
        await InvokeSteadyHeartbeatAsync(coordinator);

        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.Zero)).IsNull();
        await Assert.That(protectedDuringCallback).IsTrue();
        await Assert.That(CanPollAfterDeadline()).IsFalse();

        bool CanPollAfterDeadline()
        {
            // Simulate crossing the max-poll deadline without waiting for a heartbeat.
            s_lastPollTimestampField.SetValue(
                coordinator,
                Stopwatch.GetTimestamp() - (Stopwatch.Frequency * 600L));
            return coordinator.TryRecordPollFast();
        }
    }

    [Test]
    public async Task ZeroTimeoutPoll_DeliversQueuedRevocationAndResumesBufferedReads()
    {
        var listener = new CallbackListener();
        await using CallbackHarness harness = await CreateCallbackHarnessAsync(
            listener,
            AssignedResponse(1, 0, 1),
            AssignedResponse(2, 0));
        KafkaConsumer<string, string> consumer = harness.Consumer;
        // Callback delivery wakes the heartbeat loop. Only the scripted heartbeat should
        // update the assignment between these non-blocking polls.
        ConsumerCoordinator coordinator = GetCoordinator(consumer);
        await coordinator.StopHeartbeatAsync();
        MarkInitialized(consumer);
        InvokePrivate(consumer, "EnqueuePendingFetch", CreateFetch(s_partition0, baseOffset: 10));

        int revocations = 0;
        listener.OnRevoked = _ => revocations++;
        await InvokeSteadyHeartbeatAsync(coordinator);
        await Assert.That(revocations).IsEqualTo(0);

        await Assert.That(async () => await consumer.ConsumeOneAsync(TimeSpan.Zero, new CancellationToken(canceled: true)))
            .Throws<OperationCanceledException>();
        await Assert.That(revocations).IsEqualTo(0);

        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.Zero)).IsNull();
        await Assert.That(revocations).IsEqualTo(1);
        await Assert.That(consumer.Assignment).DoesNotContain(s_partition1);

        ConsumeResult<string, string>? next = await consumer.ConsumeOneAsync(TimeSpan.Zero);
        await Assert.That(next!.Value.Offset).IsEqualTo(10);
        await Assert.That(revocations).IsEqualTo(1);
    }

    [Test]
    public async Task HeartbeatRevocation_WhileApplicationIsBetweenReads_RunsOnlyInTheNextRead()
    {
        var listener = new CallbackListener();
        await using CallbackHarness harness = await CreateCallbackHarnessAsync(
            listener,
            AssignedResponse(1, 0, 1),
            AssignedResponse(2, 0));
        KafkaConsumer<string, string> consumer = harness.Consumer;
        MarkInitialized(consumer);
        InvokePrivate(consumer, "EnqueuePendingFetch", CreateFetch(s_partition0, baseOffset: 10));
        InvokePrivate(consumer, "EnqueuePendingFetch", CreateFetch(s_partition1, baseOffset: 20));

        bool insideRead = false;
        var revocations = new List<(bool InsideRead, string Partitions)>();
        listener.OnRevoked = partitions =>
            revocations.Add((Volatile.Read(ref insideRead), string.Join(",", partitions.Select(static partition => partition.Partition))));

        ConsumeResult<string, string>? first = await ReadAsync();
        await Assert.That(first!.Value.Partition).IsEqualTo(0);
        await Assert.That(first!.Value.Offset).IsEqualTo(10);

        // The application is processing offset 10 when the heartbeat revokes p1.
        await InvokeSteadyHeartbeatAsync(GetCoordinator(consumer));
        await Assert.That(revocations).IsEmpty();

        // Its next read delivers the revocation, before it returns a record.
        ConsumeResult<string, string>? next = await ReadAsync();
        await Assert.That(revocations).Count().IsEqualTo(1);
        await Assert.That(revocations[0].InsideRead).IsTrue();
        await Assert.That(revocations[0].Partitions).IsEqualTo("1");

        // No read after the callback returns a record of the revoked partition.
        await Assert.That(next!.Value.Partition).IsEqualTo(0);
        await Assert.That(next!.Value.Offset).IsEqualTo(11);
        await Assert.That(GetQueuedFetches(consumer).Any(static fetch => fetch.TopicPartition == s_partition1)).IsFalse();
        for (long offset = 12; offset <= 13; offset++)
        {
            ConsumeResult<string, string>? result = await ReadAsync();
            await Assert.That(result!.Value.Partition).IsEqualTo(0);
            await Assert.That(result!.Value.Offset).IsEqualTo(offset);
        }

        await Assert.That(revocations).Count().IsEqualTo(1);

        async Task<ConsumeResult<string, string>?> ReadAsync()
        {
            Volatile.Write(ref insideRead, true);
            try
            {
                return await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                Volatile.Write(ref insideRead, false);
            }
        }
    }

    [Test]
    public async Task PrefetchLoopSync_WithCallbacksQueued_DeliversNothingAndLeavesTheAssignment()
    {
        var listener = new CallbackListener();
        await using CallbackHarness harness = await CreateCallbackHarnessAsync(
            listener,
            AssignedResponse(1, 0),
            AssignedResponse(2, 0, 1));
        KafkaConsumer<string, string> consumer = harness.Consumer;
        ConsumerCoordinator coordinator = GetCoordinator(consumer);
        int assignedCallbacks = 0;
        listener.OnAssigned = _ => Interlocked.Increment(ref assignedCallbacks);

        // The heartbeat assigns p1: the callback waits for a read.
        await InvokeSteadyHeartbeatAsync(coordinator);
        await Assert.That(coordinator.AwaitsRead).IsTrue();

        // The prefetch loop's sync neither delivers it nor joins.
        await coordinator.EnsureActiveGroupAsync(
            new HashSet<string> { "test-topic" },
            null,
            coordinator.SubscriptionGeneration,
            deliverRebalanceCallbacks: false,
            CancellationToken.None);
        await Assert.That(Volatile.Read(ref assignedCallbacks)).IsEqualTo(0);
        await Assert.That(consumer.Assignment).DoesNotContain(s_partition1);

        // The read delivers it, then synchronizes the assignment.
        await consumer.EnsureAssignmentAsync(CancellationToken.None);
        await Assert.That(Volatile.Read(ref assignedCallbacks)).IsEqualTo(1);
        await Assert.That(consumer.Assignment).Contains(s_partition1);
        await Assert.That(coordinator.AwaitsRead).IsFalse();
    }

    private static void MarkInitialized(KafkaConsumer<string, string> consumer)
    {
        typeof(KafkaConsumer<string, string>)
            .GetField("_initialized", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(consumer, true);
    }

    private static PendingFetchData CreateFetch(TopicPartition partition, long baseOffset)
    {
        return PendingFetchData.Create(
            partition.Topic,
            partition.Partition,
            [
                new RecordBatch
                {
                    BaseOffset = baseOffset,
                    LastOffsetDelta = 3,
                    Records = Enumerable.Range(0, 4)
                        .Select(static delta => new Record
                        {
                            OffsetDelta = delta,
                            IsKeyNull = true,
                            Value = Encoding.UTF8.GetBytes($"value-{delta}")
                        })
                        .ToArray()
                }
            ]);
    }

    /// <summary>One steady heartbeat round trip, as the coordinator's heartbeat loop sends it.</summary>
    private static async Task InvokeSteadyHeartbeatAsync(ConsumerCoordinator coordinator)
    {
        MethodInfo method = typeof(ConsumerCoordinator).GetMethod(
            "SendConsumerGroupHeartbeatAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        int coordinatorId = (int)typeof(ConsumerCoordinator)
            .GetField("_coordinatorId", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(coordinator)!;
        object result = method.Invoke(
            coordinator,
            [coordinatorId, false, true, new StrongBox<int>(), CancellationToken.None])!;
        await (Task)result.GetType().GetMethod("AsTask")!.Invoke(result, null)!;
    }
}
