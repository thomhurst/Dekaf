using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Testing;
using TUnit.Assertions.Enums;

namespace Dekaf.Tests.Unit.Testing;

public sealed class InMemoryRebalanceListenerTests
{
    private static readonly TopicPartition s_partition0 = new("topic", 0);
    private static readonly TopicPartition s_partition1 = new("topic", 1);

    [Test]
    public async Task ConsumeOneAsync_CancelledDuringAssignment_ThrowsOnEmptyPoll()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        using var cancellation = new CancellationTokenSource();
        var listener = new RecordingListener
        {
            OnAssigned = () =>
            {
                cancellation.Cancel();
                return ValueTask.CompletedTask;
            }
        };
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener);
        consumer.Subscribe("topic");

        OperationCanceledException? error = await Assert.ThrowsAsync<OperationCanceledException>(
            () => consumer.ConsumeOneAsync(TimeSpan.Zero, cancellation.Token).AsTask());

        await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.Zero)).IsNull();
    }

    [Test]
    public async Task Subscribe_ReportsAssignedPartitionsOnNextConsume()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 2);
        var listener = new RecordingListener();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener);

        consumer.Subscribe("topic");
        await Assert.That(listener.Events).IsEmpty();

        await consumer.ConsumeOneAsync(TimeSpan.Zero);
        await consumer.ConsumeOneAsync(TimeSpan.Zero);

        await Assert.That(listener.Events).IsEquivalentTo(["assigned topic-0,topic-1"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task MemberJoiningAndLeaving_RevokesAndReassignsPartitions()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 2);
        var firstListener = new RecordingListener();
        var secondListener = new RecordingListener();
        await using InMemoryConsumer<string, string> first = CreateConsumer(cluster, "a", firstListener);
        await using InMemoryConsumer<string, string> second = CreateConsumer(cluster, "b", secondListener);
        first.Subscribe("topic");
        await first.ConsumeOneAsync(TimeSpan.Zero);

        second.Subscribe("topic");
        await first.ConsumeOneAsync(TimeSpan.Zero);
        await second.ConsumeOneAsync(TimeSpan.Zero);

        TopicPartition moved = second.Assignment.Single();
        await Assert.That(first.Assignment).DoesNotContain(moved);
        await Assert.That(firstListener.Events).IsEquivalentTo(["assigned topic-0,topic-1", $"revoked {Format(moved)}"], CollectionOrdering.Matching);
        await Assert.That(secondListener.Events).IsEquivalentTo([$"assigned {Format(moved)}"], CollectionOrdering.Matching);

        second.Unsubscribe();
        await first.ConsumeOneAsync(TimeSpan.Zero);

        await Assert.That(secondListener.Events).IsEquivalentTo([$"assigned {Format(moved)}", $"revoked {Format(moved)}"], CollectionOrdering.Matching);
        await Assert.That(firstListener.Events).IsEquivalentTo(["assigned topic-0,topic-1", $"revoked {Format(moved)}", $"assigned {Format(moved)}"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task MemberJoiningAndLeavingBetweenConsumes_ReportsTheRegainedPartition()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 2);
        var firstListener = new RecordingListener();
        await using InMemoryConsumer<string, string> first = CreateConsumer(cluster, "a", firstListener);
        await using InMemoryConsumer<string, string> second = CreateConsumer(cluster, "b", new RecordingListener());
        first.Subscribe("topic");
        await first.ConsumeOneAsync(TimeSpan.Zero);

        second.Subscribe("topic");
        second.Unsubscribe();
        await first.ConsumeOneAsync(TimeSpan.Zero);

        IReadOnlyList<string> events = firstListener.Events;
        await Assert.That(events).Count().IsEqualTo(3);
        await Assert.That(events[0]).IsEqualTo("assigned topic-0,topic-1");
        await Assert.That(events[1]).StartsWith("revoked ");
        await Assert.That(events[2]).IsEqualTo($"assigned {events[1]["revoked ".Length..]}");
    }

    [Test]
    public async Task CloseFromAConsumeTimeCallback_DoesNotWaitForItself()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 2);
        var listener = new RecordingListener();
        InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener);
        listener.OnAssigned = () => consumer.CloseAsync();
        consumer.Subscribe("topic");

        try
        {
            await consumer.ConsumeOneAsync(TimeSpan.Zero).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (ObjectDisposedException)
        {
            // The consume call resumes after the callback and observes the closed consumer.
        }

        await consumer.DisposeAsync();

        await Assert.That(listener.Events).IsEquivalentTo(["assigned topic-0,topic-1", "revoked topic-0,topic-1"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task CloseFromTheCloseRevocationCallback_DoesNotWaitForItself()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        var listener = new RecordingListener();
        InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener);
        listener.OnRevoked = () => consumer.CloseAsync();
        consumer.Subscribe("topic");
        await consumer.ConsumeOneAsync(TimeSpan.Zero);

        await consumer.CloseAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        await consumer.DisposeAsync();

        await Assert.That(listener.Events).IsEquivalentTo(["assigned topic-0", "revoked topic-0"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task CloseDuringCancelledAssignmentCallback_RevokesTheStartedAssignment()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        var listener = new RecordingListener();
        var assignmentEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAssignment = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener);
        listener.OnAssigned = async () =>
        {
            assignmentEntered.SetResult();
            await releaseAssignment.Task;
            throw new OperationCanceledException();
        };
        consumer.Subscribe("topic");
        Task<ConsumeResult<string, string>?> consume = consumer.ConsumeOneAsync(TimeSpan.Zero).AsTask();
        await assignmentEntered.Task;

        Task close = consumer.CloseAsync().AsTask();
        await Task.Yield();
        releaseAssignment.SetResult();
        await Assert.That(async () => await consume).Throws<OperationCanceledException>();
        await close.WaitAsync(TimeSpan.FromSeconds(30));
        await consumer.DisposeAsync();

        await Assert.That(listener.Events).IsEquivalentTo(["assigned topic-0", "revoked topic-0"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task BlockedConsume_ReportsRevocationWhenAnotherMemberJoins()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 2);
        var firstListener = new RecordingListener();
        await using InMemoryConsumer<string, string> first = CreateConsumer(cluster, "a", firstListener);
        await using InMemoryConsumer<string, string> second = CreateConsumer(cluster, "b", new RecordingListener());
        first.Subscribe("topic");
        await first.ConsumeOneAsync(TimeSpan.Zero);

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Task<ConsumeResult<string, string>?> blocked = first.ConsumeOneAsync(Timeout.InfiniteTimeSpan, cancellation.Token).AsTask();
        second.Subscribe("topic");

        await firstListener.Revoked.Task.WaitAsync(cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.That(async () => await blocked).Throws<OperationCanceledException>();
        await Assert.That(firstListener.Events).Count().IsEqualTo(2);
    }

    [Test]
    public async Task BatchConsume_ReportsAssignmentAndRevocation()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 2);
        await ProduceAsync(cluster, 1);
        var firstListener = new RecordingListener();
        await using InMemoryConsumer<string, string> first = CreateConsumer(cluster, "a", firstListener);
        await using InMemoryConsumer<string, string> second = CreateConsumer(cluster, "b", new RecordingListener());
        first.Subscribe("topic");

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using IAsyncEnumerator<ConsumeBatch<string, string>> batches = first.ConsumeBatchAsync(cancellation.Token).GetAsyncEnumerator(cancellation.Token);
        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(firstListener.Events).IsEquivalentTo(["assigned topic-0,topic-1"], CollectionOrdering.Matching);
        foreach (ConsumeResult<string, string> _ in batches.Current)
        {
        }

        Task<bool> next = batches.MoveNextAsync().AsTask();
        second.Subscribe("topic");

        await firstListener.Revoked.Task.WaitAsync(cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.That(async () => await next).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task MemberJoining_ListenerCommitIncludesEnumeratedBatchProgress()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 2);
        await ProduceAsync(cluster, 2, partition: 1);
        var listener = new RecordingListener();
        await using InMemoryConsumer<string, string> first = CreateConsumer(cluster, "a", listener, OffsetCommitMode.Manual);
        listener.OnRevoked = () => first.CommitAsync();
        first.Subscribe("topic");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (ConsumeBatch<string, string> batch in first.ConsumeBatchAsync(cancellation.Token))
        {
            foreach (ConsumeResult<string, string> _ in batch)
            {
            }

            break;
        }

        await using InMemoryConsumer<string, string> second = CreateConsumer(cluster, "b", new RecordingListener());
        second.Subscribe("topic");
        await first.ConsumeOneAsync(TimeSpan.Zero);

        await Assert.That(listener.Events).IsEquivalentTo(["assigned topic-0,topic-1", "revoked topic-1"], CollectionOrdering.Matching);
        await Assert.That(cluster.GetCommittedOffset("group", s_partition1)).IsEqualTo(2);
    }

    [Test]
    public async Task MemberJoiningDuringActiveBatch_StopsTheRevokedBatch()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 2);
        await ProduceAsync(cluster, 2, partition: 1);
        var listener = new RecordingListener();
        await using InMemoryConsumer<string, string> first = CreateConsumer(cluster, "a", listener);
        await using InMemoryConsumer<string, string> second = CreateConsumer(cluster, "b", new RecordingListener());
        first.Subscribe("topic");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using IAsyncEnumerator<ConsumeBatch<string, string>> batches = first.ConsumeBatchAsync(cancellation.Token).GetAsyncEnumerator(cancellation.Token);
        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        using ConsumeBatch<string, string>.Enumerator records = batches.Current.GetEnumerator();
        await Assert.That(records.MoveNext()).IsTrue();

        second.Subscribe("topic");
        await second.ConsumeOneAsync(TimeSpan.Zero);
        await Assert.That(second.Assignment).IsEquivalentTo([s_partition1]);

        await Assert.That(records.MoveNext()).IsFalse();
    }

    [Test]
    public async Task SnapshotConsume_ReportsAssignmentAndRevocation()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 2);
        await ProduceAsync(cluster, 2);
        var listener = new RecordingListener();
        InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener);
        listener.OnAssigned = () =>
        {
            consumer.Seek(new TopicPartitionOffset("topic", 0, 1));
            return ValueTask.CompletedTask;
        };
        consumer.Subscribe("topic");

        var values = new List<string>();
        await foreach (ConsumeResult<string, string> record in consumer.ConsumeSnapshotAsync())
        {
            values.Add(record.Value!);
        }

        await consumer.CloseAsync();
        await consumer.DisposeAsync();

        await Assert.That(values).IsEquivalentTo(["value-1"], CollectionOrdering.Matching);
        await Assert.That(listener.Events).IsEquivalentTo(["assigned topic-0,topic-1", "revoked topic-0,topic-1"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Unsubscribe_RevokesBeforeLeavingSoTheListenerCanCommit()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        await ProduceAsync(cluster, 2);
        var listener = new RecordingListener();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener, OffsetCommitMode.Manual);
        listener.OnRevoked = () => consumer.CommitAsync();
        consumer.Subscribe("topic");
        await Assert.That((await consumer.ConsumeOneAsync(TimeSpan.Zero))!.Value.Offset).IsEqualTo(0);

        consumer.Unsubscribe();

        await Assert.That(listener.Events).IsEquivalentTo(["assigned topic-0", "revoked topic-0"], CollectionOrdering.Matching);
        await Assert.That(cluster.GetCommittedOffset("group", s_partition0)).IsEqualTo(1);
    }

    [Test]
    public async Task Close_RevokesBeforeLeavingSoTheListenerCanCommit()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        await ProduceAsync(cluster, 2);
        var listener = new RecordingListener();
        InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener, OffsetCommitMode.Manual);
        listener.OnRevoked = () => consumer.CommitAsync();
        consumer.Subscribe("topic");
        await Assert.That((await consumer.ConsumeOneAsync(TimeSpan.Zero))!.Value.Offset).IsEqualTo(0);

        await consumer.CloseAsync();
        await consumer.DisposeAsync();

        await Assert.That(listener.Events).IsEquivalentTo(["assigned topic-0", "revoked topic-0"], CollectionOrdering.Matching);
        await Assert.That(cluster.GetCommittedOffset("group", s_partition0)).IsEqualTo(1);
    }

    [Test]
    public async Task Close_CancelledDuringRevocationIsCancelledNotFaulted()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        await ProduceAsync(cluster, 1);
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = new RecordingListener
        {
            OnRevoked = async () =>
            {
                started.SetResult();
                await Task.Delay(Timeout.Infinite, cancellation.Token);
            }
        };
        InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener);
        consumer.Subscribe("topic");
        await consumer.ConsumeOneAsync(TimeSpan.Zero);

        Task close = consumer.CloseAsync(cancellation.Token).AsTask();
        await started.Task;
        cancellation.Cancel();
        OperationCanceledException? failure = await Assert.ThrowsAsync<OperationCanceledException>(() => close);

        await Assert.That(failure!.CancellationToken).IsEqualTo(cancellation.Token);
        await consumer.DisposeAsync();
    }

    [Test]
    public async Task Close_ListenerOwnCancellationDoesNotFailClose()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        await ProduceAsync(cluster, 1);
        var listener = new RecordingListener { OnRevoked = static () => throw new OperationCanceledException() };
        InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener);
        consumer.Subscribe("topic");
        await consumer.ConsumeOneAsync(TimeSpan.Zero);

        await consumer.CloseAsync();

        await using InMemoryConsumer<string, string> next = CreateConsumer(cluster, "b", new RecordingListener());
        next.Subscribe("topic");
        await next.ConsumeOneAsync(TimeSpan.Zero);
        await Assert.That(next.Assignment).IsEquivalentTo([s_partition0]);
    }

    [Test]
    public async Task CloseDuringConsumeRevocation_WaitsForTheCallbackBeforeRevokingAgain()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 2);
        await ProduceAsync(cluster, 1, partition: 0);
        await ProduceAsync(cluster, 1, partition: 1);
        var listener = new RecordingListener();
        var revocationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRevocation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int running = 0;
        bool overlapped = false;
        InMemoryConsumer<string, string> first = CreateConsumer(cluster, "a", listener, OffsetCommitMode.Manual);
        listener.OnRevoked = async () =>
        {
            if (Interlocked.Increment(ref running) > 1)
            {
                overlapped = true;
            }

            revocationEntered.TrySetResult();
            await releaseRevocation.Task;
            await first.CommitAsync();
            Interlocked.Decrement(ref running);
        };
        first.Subscribe("topic");
        await Assert.That(await first.ConsumeOneAsync(TimeSpan.Zero)).IsNotNull();
        await Assert.That(await first.ConsumeOneAsync(TimeSpan.Zero)).IsNotNull();

        await using InMemoryConsumer<string, string> second = CreateConsumer(cluster, "b", new RecordingListener(), OffsetCommitMode.Manual);
        second.Subscribe("topic");
        Task<ConsumeResult<string, string>?> consume = first.ConsumeOneAsync(TimeSpan.Zero).AsTask();
        await revocationEntered.Task;

        Task close = first.CloseAsync().AsTask();
        await Task.Yield();
        releaseRevocation.SetResult();
        await close;
        try
        {
            // The consume call resumes after the callback and may observe the closed consumer.
            await consume;
        }
        catch (ObjectDisposedException)
        {
        }

        await first.DisposeAsync();

        await Assert.That(overlapped).IsFalse();
        await Assert.That(cluster.GetCommittedOffset("group", s_partition0)).IsEqualTo(1);
        await Assert.That(cluster.GetCommittedOffset("group", s_partition1)).IsEqualTo(1);
    }

    [Test]
    public async Task Unsubscribe_AsynchronousRevocationStillCommitsDepartingOffsets()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        await ProduceAsync(cluster, 2);
        var listener = new RecordingListener();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener, OffsetCommitMode.Manual);
        listener.OnRevoked = async () =>
        {
            await release.Task;
            await consumer.CommitAsync();
        };
        consumer.Subscribe("topic");
        await Assert.That((await consumer.ConsumeOneAsync(TimeSpan.Zero))!.Value.Offset).IsEqualTo(0);

        consumer.Unsubscribe();
        release.SetResult();
        await consumer.CloseAsync();

        await Assert.That(listener.Events).IsEquivalentTo(["assigned topic-0", "revoked topic-0"], CollectionOrdering.Matching);
        await Assert.That(cluster.GetCommittedOffset("group", s_partition0)).IsEqualTo(1);
    }

    [Test]
    public async Task Unsubscribe_CancelledRevocationDropsDepartingOffsets()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        await ProduceAsync(cluster, 2);
        var listener = new RecordingListener { OnRevoked = static () => throw new OperationCanceledException() };
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener, OffsetCommitMode.Manual);
        consumer.Subscribe("topic");
        await Assert.That((await consumer.ConsumeOneAsync(TimeSpan.Zero))!.Value.Offset).IsEqualTo(0);

        consumer.Unsubscribe();
        await consumer.CommitAsync();

        await Assert.That(listener.Events).IsEquivalentTo(["assigned topic-0"], CollectionOrdering.Matching);
        await Assert.That(cluster.GetCommittedOffset("group", s_partition0)).IsNull();
    }

    [Test]
    public async Task MemberJoining_ListenerCommitIncludesRevokedPartitionOffsets()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 2);
        await ProduceAsync(cluster, 1, partition: 0);
        await ProduceAsync(cluster, 1, partition: 1);
        var listener = new RecordingListener();
        await using InMemoryConsumer<string, string> first = CreateConsumer(cluster, "a", listener, OffsetCommitMode.Manual);
        listener.OnRevoked = () => first.CommitAsync();
        first.Subscribe("topic");
        await Assert.That(await first.ConsumeOneAsync(TimeSpan.Zero)).IsNotNull();
        await Assert.That(await first.ConsumeOneAsync(TimeSpan.Zero)).IsNotNull();

        await using InMemoryConsumer<string, string> second = CreateConsumer(cluster, "b", new RecordingListener());
        second.Subscribe("topic");
        await first.ConsumeOneAsync(TimeSpan.Zero);

        TopicPartition moved = second.Assignment.Single();
        await Assert.That(listener.Events).IsEquivalentTo(["assigned topic-0,topic-1", $"revoked {Format(moved)}"], CollectionOrdering.Matching);
        await Assert.That(cluster.GetCommittedOffset("group", moved)).IsEqualTo(1);
    }

    [Test]
    public async Task SwitchingToManualAssignment_ListenerCommitIncludesRevokedPartitionOffsets()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 2);
        await ProduceAsync(cluster, 2);
        var listener = new RecordingListener();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener, OffsetCommitMode.Manual);
        listener.OnRevoked = () => consumer.CommitAsync();
        consumer.Subscribe("topic");
        await Assert.That((await consumer.ConsumeOneAsync(TimeSpan.Zero))!.Value.Offset).IsEqualTo(0);

        consumer.Assign(s_partition1);
        await consumer.ConsumeOneAsync(TimeSpan.Zero);

        await Assert.That(listener.Events).IsEquivalentTo(["assigned topic-0,topic-1", "revoked topic-0,topic-1"], CollectionOrdering.Matching);
        await Assert.That(cluster.GetCommittedOffset("group", s_partition0)).IsEqualTo(1);
    }

    [Test]
    public async Task ManuallyReassigningAnOwnedPartition_ListenerCommitIncludesItsOffset()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        await ProduceAsync(cluster, 2);
        var listener = new RecordingListener();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener, OffsetCommitMode.Manual);
        listener.OnRevoked = () => consumer.CommitAsync();
        consumer.Subscribe("topic");
        await Assert.That((await consumer.ConsumeOneAsync(TimeSpan.Zero))!.Value.Offset).IsEqualTo(0);

        consumer.Assign(s_partition0);
        await consumer.ConsumeOneAsync(TimeSpan.Zero);

        await Assert.That(listener.Events).IsEquivalentTo(["assigned topic-0", "revoked topic-0"], CollectionOrdering.Matching);
        await Assert.That(cluster.GetCommittedOffset("group", s_partition0)).IsEqualTo(1);
    }

    [Test]
    public async Task UnsubscribeDuringRevocation_KeepsTheOffsetsItSaved()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 2);
        await ProduceAsync(cluster, 1, partition: 0);
        await ProduceAsync(cluster, 1, partition: 1);
        var listener = new RecordingListener();
        var joinRevocationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseJoinRevocation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUnsubscribeRevocation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using InMemoryConsumer<string, string> first = CreateConsumer(cluster, "a", listener, OffsetCommitMode.Manual);
        int revocations = 0;
        listener.OnRevoked = async () =>
        {
            if (Interlocked.Increment(ref revocations) == 1)
            {
                joinRevocationEntered.SetResult();
                await releaseJoinRevocation.Task;
                return;
            }

            await releaseUnsubscribeRevocation.Task;
            await first.CommitAsync();
        };
        first.Subscribe("topic");
        await Assert.That(await first.ConsumeOneAsync(TimeSpan.Zero)).IsNotNull();
        await Assert.That(await first.ConsumeOneAsync(TimeSpan.Zero)).IsNotNull();

        await using InMemoryConsumer<string, string> second = CreateConsumer(cluster, "b", new RecordingListener());
        second.Subscribe("topic");
        Task<ConsumeResult<string, string>?> consume = first.ConsumeOneAsync(TimeSpan.Zero).AsTask();
        await joinRevocationEntered.Task;
        TopicPartition kept = first.Assignment.Single(partition => !second.Assignment.Contains(partition));

        first.Unsubscribe();
        releaseJoinRevocation.SetResult();
        await consume;
        releaseUnsubscribeRevocation.SetResult();
        await first.CloseAsync();

        await Assert.That(cluster.GetCommittedOffset("group", kept)).IsEqualTo(1);
    }

    [Test]
    public async Task FailedUnsubscribe_KeepsAsynchronousRevocationPending()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        var listener = new RecordingListener();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener);
        listener.OnRevoked = async () => await release.Task;
        consumer.Subscribe("topic");
        await consumer.ConsumeOneAsync(TimeSpan.Zero);
        cluster.FaultPlan.Fail(new KafkaFaultScope(KafkaFaultOperation.Rebalance), new InvalidOperationException("rebalance"));

        await Assert.That(consumer.Unsubscribe).Throws<InvalidOperationException>();

        Task<ConsumeResult<string, string>?> consume = consumer.ConsumeOneAsync(TimeSpan.Zero).AsTask();
        try
        {
            await Assert.That(consume.IsCompleted).IsFalse();
        }
        finally
        {
            release.SetResult();
        }

        await consume;
        await Assert.That(listener.Events).IsEquivalentTo(
            ["assigned topic-0", "revoked topic-0", "assigned topic-0"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task PendingUnsubscribeRevocation_ConsumeWaitIsCancellable()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        var listener = new RecordingListener();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener);
        listener.OnRevoked = async () => await release.Task;
        consumer.Subscribe("topic");
        await consumer.ConsumeOneAsync(TimeSpan.Zero);
        consumer.Unsubscribe();

        using var cancellation = new CancellationTokenSource();
        Task<ConsumeResult<string, string>?> consume = consumer.ConsumeOneAsync(TimeSpan.Zero, cancellation.Token).AsTask();
        await Assert.That(consume.IsCompleted).IsFalse();
        cancellation.Cancel();

        await Assert.That(async () => await consume).Throws<OperationCanceledException>();
        await Assert.That(listener.Events).IsEquivalentTo(["assigned topic-0"], CollectionOrdering.Matching);

        release.SetResult();
        await consumer.CloseAsync();
        await Assert.That(listener.Events).IsEquivalentTo(["assigned topic-0", "revoked topic-0"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task ListenerException_DoesNotStopConsumption()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        await ProduceAsync(cluster, 1);
        var listener = new RecordingListener { ThrowOnAssigned = true };
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener);
        consumer.Subscribe("topic");

        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.Zero);

        await Assert.That(result!.Value.Offset).IsEqualTo(0);
        await Assert.That(listener.Events).IsEquivalentTo(["assigned topic-0"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task AdministrativeRemoval_ReportsPartitionsLostThenRejoins()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 2);
        var listener = new RecordingListener();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener);
        consumer.Subscribe("topic");
        await consumer.ConsumeOneAsync(TimeSpan.Zero);

        cluster.RemoveConsumerGroupMembers("group", [new ConsumerGroupMemberIdentity { MemberId = "a" }]);
        await consumer.ConsumeOneAsync(TimeSpan.Zero);
        await consumer.CloseAsync();

        // The consumer owns the partitions again after it rejoined, so closing revokes them.
        await Assert.That(listener.Events).IsEquivalentTo(
            ["assigned topic-0,topic-1", "lost topic-0,topic-1", "assigned topic-0,topic-1", "revoked topic-0,topic-1"],
            CollectionOrdering.Matching);
    }

    [Test]
    public async Task AdministrativeRemovalBeforeClose_ReportsPartitionsLostWithoutCommitting()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        await ProduceAsync(cluster, 2);
        var listener = new RecordingListener();
        InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener, OffsetCommitMode.Manual);
        listener.OnRevoked = () => consumer.CommitAsync();
        consumer.Subscribe("topic");
        await Assert.That((await consumer.ConsumeOneAsync(TimeSpan.Zero))!.Value.Offset).IsEqualTo(0);

        cluster.RemoveConsumerGroupMembers("group", [new ConsumerGroupMemberIdentity { MemberId = "a" }]);
        await consumer.CloseAsync();
        await consumer.DisposeAsync();

        await Assert.That(listener.Events).IsEquivalentTo(["assigned topic-0", "lost topic-0"], CollectionOrdering.Matching);
        await Assert.That(cluster.GetCommittedOffset("group", s_partition0)).IsNull();
    }

    [Test]
    public async Task AdministrativeRemovalThenManualAssignment_ReportsPartitionsLostWithoutCommitting()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 2);
        await ProduceAsync(cluster, 2);
        var listener = new RecordingListener();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener, OffsetCommitMode.Manual);
        listener.OnRevoked = () => consumer.CommitAsync();
        consumer.Subscribe("topic");
        await Assert.That((await consumer.ConsumeOneAsync(TimeSpan.Zero))!.Value.Offset).IsEqualTo(0);

        cluster.RemoveConsumerGroupMembers("group", [new ConsumerGroupMemberIdentity { MemberId = "a" }]);
        consumer.Assign(s_partition1);
        await consumer.CommitAsync();
        await consumer.ConsumeOneAsync(TimeSpan.Zero);

        await Assert.That(listener.Events).IsEquivalentTo(["assigned topic-0,topic-1", "lost topic-0,topic-1"], CollectionOrdering.Matching);
        await Assert.That(cluster.GetCommittedOffset("group", s_partition0)).IsNull();
    }

    [Test]
    public async Task AdministrativeRemovalDuringRevocation_DoesNotCommitRevokedOffsets()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 2);
        await ProduceAsync(cluster, 1, partition: 0);
        await ProduceAsync(cluster, 1, partition: 1);
        var listener = new RecordingListener();
        var revocationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRevocation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using InMemoryConsumer<string, string> first = CreateConsumer(cluster, "a", listener, OffsetCommitMode.Manual);
        listener.OnRevoked = async () =>
        {
            revocationEntered.SetResult();
            await releaseRevocation.Task;
            await first.CommitAsync();
        };
        first.Subscribe("topic");
        await Assert.That(await first.ConsumeOneAsync(TimeSpan.Zero)).IsNotNull();
        await Assert.That(await first.ConsumeOneAsync(TimeSpan.Zero)).IsNotNull();

        await using InMemoryConsumer<string, string> second = CreateConsumer(cluster, "b", new RecordingListener(), OffsetCommitMode.Manual);
        second.Subscribe("topic");
        Task<ConsumeResult<string, string>?> consume = first.ConsumeOneAsync(TimeSpan.Zero).AsTask();
        await revocationEntered.Task;
        TopicPartition moved = second.Assignment.Single();

        cluster.RemoveConsumerGroupMembers("group", [new ConsumerGroupMemberIdentity { MemberId = "a" }]);
        await ProduceAsync(cluster, 1, partition: moved.Partition);
        while (second.GetPosition(moved) is not 2)
        {
            await Assert.That(await second.ConsumeOneAsync(TimeSpan.Zero)).IsNotNull();
        }

        await second.CommitAsync();
        releaseRevocation.SetResult();
        await consume;

        await Assert.That(cluster.GetCommittedOffset("group", moved)).IsEqualTo(2);
    }

    [Test]
    public async Task PartitionRegainedDuringRevocation_IsReportedBeforeItsRecordsAreDelivered()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 2);
        var listener = new RecordingListener();
        var revocationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRevocation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using InMemoryConsumer<string, string> first = CreateConsumer(cluster, "a", listener);
        listener.OnRevoked = async () =>
        {
            revocationEntered.SetResult();
            await releaseRevocation.Task;
        };
        first.Subscribe("topic");
        await first.ConsumeOneAsync(TimeSpan.Zero);

        await using InMemoryConsumer<string, string> second = CreateConsumer(cluster, "b", new RecordingListener());
        second.Subscribe("topic");
        Task<ConsumeResult<string, string>?> consume = first.ConsumeOneAsync(TimeSpan.Zero).AsTask();
        await revocationEntered.Task;
        TopicPartition moved = second.Assignment.Single();

        second.Unsubscribe();
        await ProduceAsync(cluster, 1, partition: moved.Partition);
        releaseRevocation.SetResult();
        ConsumeResult<string, string>? result = await consume;
        IReadOnlyList<string> eventsAtDelivery = listener.Events;

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Partition).IsEqualTo(moved.Partition);
        await Assert.That(eventsAtDelivery).IsEquivalentTo(
            ["assigned topic-0,topic-1", $"revoked {Format(moved)}", $"assigned {Format(moved)}"],
            CollectionOrdering.Matching);
    }

    [Test]
    public async Task CancelledAssignmentCallback_IsReportedAgainOnNextConsume()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        var listener = new RecordingListener();
        var assignmentEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAssignment = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener);
        int assignments = 0;
        listener.OnAssigned = async () =>
        {
            if (Interlocked.Increment(ref assignments) != 1)
            {
                return;
            }

            assignmentEntered.SetResult();
            await releaseAssignment.Task;
            throw new OperationCanceledException();
        };
        consumer.Subscribe("topic");
        using var cancellation = new CancellationTokenSource();
        Task<ConsumeResult<string, string>?> consume = consumer.ConsumeOneAsync(TimeSpan.Zero, cancellation.Token).AsTask();
        await assignmentEntered.Task;
        await cancellation.CancelAsync();
        releaseAssignment.SetResult();
        await Assert.That(async () => await consume).Throws<OperationCanceledException>();

        await consumer.ConsumeOneAsync(TimeSpan.Zero);

        await Assert.That(listener.Events).IsEquivalentTo(["assigned topic-0", "assigned topic-0"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task IncrementalAssignOfAnOwnedPartition_ListenerCommitIncludesItsOffset()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        await ProduceAsync(cluster, 2);
        var listener = new RecordingListener();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener, OffsetCommitMode.Manual);
        listener.OnRevoked = () => consumer.CommitAsync();
        consumer.Subscribe("topic");
        await Assert.That((await consumer.ConsumeOneAsync(TimeSpan.Zero))!.Value.Offset).IsEqualTo(0);

        consumer.IncrementalAssign([new TopicPartitionOffset("topic", 0, 0)]);
        await consumer.ConsumeOneAsync(TimeSpan.Zero);

        await Assert.That(listener.Events).IsEquivalentTo(["assigned topic-0", "revoked topic-0"], CollectionOrdering.Matching);
        await Assert.That(cluster.GetCommittedOffset("group", s_partition0)).IsEqualTo(1);
    }

    [Test]
    public async Task SwitchToManualAssignment_ListenerCommitSucceedsWhileGroupHasOtherMembers()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 2);
        var listener = new RecordingListener();
        await using InMemoryConsumer<string, string> switching = CreateConsumer(cluster, "a", listener, OffsetCommitMode.Manual);
        await using InMemoryConsumer<string, string> other = CreateConsumer(
            cluster, "b", new RecordingListener(), OffsetCommitMode.Manual);
        switching.Subscribe("topic");
        other.Subscribe("topic");
        await switching.ConsumeOneAsync(TimeSpan.Zero);
        TopicPartition owned = switching.Assignment.Single();
        listener.OnRevoked = () => switching.CommitAsync([new TopicPartitionOffset(owned.Topic, owned.Partition, 7)]);

        switching.Assign(owned);
        await switching.ConsumeOneAsync(TimeSpan.Zero);

        // KafkaConsumer runs the callback before it leaves the group, so the member still commits.
        await Assert.That(cluster.GetCommittedOffset("group", owned)).IsEqualTo(7);
        await Assert.That(async () => await switching.CommitAsync([new TopicPartitionOffset(owned.Topic, owned.Partition, 8)]))
            .Throws<GroupException>();
        await Assert.That(cluster.GetCommittedOffset("group", owned)).IsEqualTo(7);
    }

    [Test]
    public async Task CancelledRevocation_IsRetriedOnNextConsumeWithItsOffsets()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        cluster.CreateTopic("other", 1);
        await ProduceAsync(cluster, 2);
        var listener = new RecordingListener();
        var revocationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRevocation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener, OffsetCommitMode.Manual);
        int revocations = 0;
        listener.OnRevoked = async () =>
        {
            if (Interlocked.Increment(ref revocations) != 1)
            {
                await consumer.CommitAsync();
                return;
            }

            revocationEntered.SetResult();
            await releaseRevocation.Task;
            throw new OperationCanceledException();
        };
        consumer.Subscribe("topic");
        await Assert.That((await consumer.ConsumeOneAsync(TimeSpan.Zero))!.Value.Offset).IsEqualTo(0);

        consumer.Subscribe("other");
        using var cancellation = new CancellationTokenSource();
        Task<ConsumeResult<string, string>?> consume = consumer.ConsumeOneAsync(TimeSpan.Zero, cancellation.Token).AsTask();
        await revocationEntered.Task;
        await cancellation.CancelAsync();
        releaseRevocation.SetResult();
        await Assert.That(async () => await consume).Throws<OperationCanceledException>();

        await consumer.ConsumeOneAsync(TimeSpan.Zero);

        await Assert.That(listener.Events).IsEquivalentTo(["assigned topic-0", "revoked topic-0", "assigned other-0"], CollectionOrdering.Matching);
        await Assert.That(cluster.GetCommittedOffset("group", s_partition0)).IsEqualTo(1);
    }

    [Test]
    public async Task CloseDuringCancelledConsumeRevocation_RevokesTheInterruptedPartitions()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        cluster.CreateTopic("other", 1);
        await ProduceAsync(cluster, 2);
        var listener = new RecordingListener();
        var revocationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRevocation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener, OffsetCommitMode.Manual);
        int revocations = 0;
        listener.OnRevoked = async () =>
        {
            if (Interlocked.Increment(ref revocations) != 1)
            {
                await consumer.CommitAsync();
                return;
            }

            revocationEntered.SetResult();
            await releaseRevocation.Task;
            throw new OperationCanceledException();
        };
        consumer.Subscribe("topic");
        await Assert.That((await consumer.ConsumeOneAsync(TimeSpan.Zero))!.Value.Offset).IsEqualTo(0);

        consumer.Subscribe("other");
        Task<ConsumeResult<string, string>?> consume = consumer.ConsumeOneAsync(TimeSpan.Zero).AsTask();
        await revocationEntered.Task;
        Task close = consumer.CloseAsync().AsTask();
        await Task.Yield();
        releaseRevocation.SetResult();
        await Assert.That(async () => await consume).Throws<OperationCanceledException>();
        await close;

        await Assert.That(listener.Events).IsEquivalentTo(["assigned topic-0", "revoked topic-0"], CollectionOrdering.Matching);
        await Assert.That(cluster.GetCommittedOffset("group", s_partition0)).IsEqualTo(1);
    }

    [Test]
    public async Task ListenerOwnCancellation_PropagatesAndIsReportedAgain()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        var listener = new RecordingListener();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener);
        int assignments = 0;
        listener.OnAssigned = () => Interlocked.Increment(ref assignments) == 1
            ? throw new OperationCanceledException()
            : ValueTask.CompletedTask;
        consumer.Subscribe("topic");

        await Assert.That(async () => await consumer.ConsumeOneAsync(TimeSpan.Zero)).Throws<OperationCanceledException>();
        await consumer.ConsumeOneAsync(TimeSpan.Zero);

        await Assert.That(listener.Events).IsEquivalentTo(["assigned topic-0", "assigned topic-0"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task SeveralListeners_CancelledAssignmentResumesAtTheInterruptedListener()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        RecordingListener[] listeners = [new(), new(), new()];
        await using InMemoryConsumer<string, string> consumer =
            CreateConsumer(cluster, "a", new CompositeRebalanceListener(listeners));
        listeners[1].OnAssigned = CancelFirstCall();
        consumer.Subscribe("topic");

        await Assert.That(async () => await consumer.ConsumeOneAsync(TimeSpan.Zero)).Throws<OperationCanceledException>();
        await consumer.ConsumeOneAsync(TimeSpan.Zero);

        await Assert.That(listeners[0].Events).IsEquivalentTo(["assigned topic-0"], CollectionOrdering.Matching);
        await Assert.That(listeners[1].Events).IsEquivalentTo(["assigned topic-0", "assigned topic-0"], CollectionOrdering.Matching);
        await Assert.That(listeners[2].Events).IsEquivalentTo(["assigned topic-0"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task SeveralListeners_CancelledRevocationResumesAtTheInterruptedListener()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        cluster.CreateTopic("other", 1);
        RecordingListener[] listeners = [new(), new()];
        await using InMemoryConsumer<string, string> consumer =
            CreateConsumer(cluster, "a", new CompositeRebalanceListener(listeners));
        listeners[1].OnRevoked = CancelFirstCall();
        consumer.Subscribe("topic");
        await consumer.ConsumeOneAsync(TimeSpan.Zero);
        consumer.Subscribe("other");

        await Assert.That(async () => await consumer.ConsumeOneAsync(TimeSpan.Zero)).Throws<OperationCanceledException>();
        await consumer.ConsumeOneAsync(TimeSpan.Zero);

        // The second listener records a revocation only when it completes.
        foreach (RecordingListener listener in listeners)
        {
            await Assert.That(listener.Events).IsEquivalentTo(
                ["assigned topic-0", "revoked topic-0", "assigned other-0"], CollectionOrdering.Matching);
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task SeveralListeners_OwnCancellationWhileLeavingStillNotifiesLaterListeners(bool close, bool lost)
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        RecordingListener[] listeners = [new(), new()];
        await using InMemoryConsumer<string, string> consumer =
            CreateConsumer(cluster, "a", new CompositeRebalanceListener(listeners));
        int cancelled = 0;
        Func<ValueTask> cancel = () =>
        {
            cancelled++;
            throw new OperationCanceledException();
        };
        listeners[0].OnRevoked = cancel;
        listeners[0].OnLost = cancel;
        consumer.Subscribe("topic");
        await consumer.ConsumeOneAsync(TimeSpan.Zero);
        if (lost)
        {
            cluster.RemoveConsumerGroupMembers("group", [new ConsumerGroupMemberIdentity { MemberId = "a" }]);
        }

        if (close)
        {
            await consumer.CloseAsync();
        }
        else
        {
            consumer.Unsubscribe();
        }

        await Assert.That(cancelled).IsEqualTo(1);
        await Assert.That(listeners[0].Events).IsEquivalentTo(["assigned topic-0"], CollectionOrdering.Matching);
        await Assert.That(listeners[1].Events).IsEquivalentTo(
            ["assigned topic-0", lost ? "lost topic-0" : "revoked topic-0"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task SeveralListeners_CancelledCloseStopsAtTheInterruptedListener()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        RecordingListener[] listeners = [new(), new()];
        await using InMemoryConsumer<string, string> consumer =
            CreateConsumer(cluster, "a", new CompositeRebalanceListener(listeners));
        using var cancellation = new CancellationTokenSource();
        listeners[0].OnRevoked = () =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        };
        consumer.Subscribe("topic");
        await consumer.ConsumeOneAsync(TimeSpan.Zero);

        await Assert.That(async () => await consumer.CloseAsync(cancellation.Token)).Throws<OperationCanceledException>();

        await Assert.That(listeners[1].Events).IsEquivalentTo(["assigned topic-0"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task SeveralListeners_ResubscribingAfterACancelledAssignmentNotifiesEveryListener()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        RecordingListener[] listeners = [new(), new()];
        await using InMemoryConsumer<string, string> consumer =
            CreateConsumer(cluster, "a", new CompositeRebalanceListener(listeners));
        listeners[1].OnAssigned = CancelFirstCall();
        consumer.Subscribe("topic");
        await Assert.That(async () => await consumer.ConsumeOneAsync(TimeSpan.Zero)).Throws<OperationCanceledException>();

        consumer.Unsubscribe();
        consumer.Subscribe("topic");
        await consumer.ConsumeOneAsync(TimeSpan.Zero);

        foreach (RecordingListener listener in listeners)
        {
            await Assert.That(listener.Events).IsEquivalentTo(
                ["assigned topic-0", "revoked topic-0", "assigned topic-0"], CollectionOrdering.Matching);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SeveralListeners_PartitionRegainedAfterACancelledAssignmentIsReportedAgain(bool cancelRevocation)
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 2);
        RecordingListener[] listeners = [new(), new()];
        await using InMemoryConsumer<string, string> consumer =
            CreateConsumer(cluster, "a", new CompositeRebalanceListener(listeners));
        listeners[1].OnAssigned = CancelFirstCall();
        consumer.Subscribe("topic");
        await Assert.That(async () => await consumer.ConsumeOneAsync(TimeSpan.Zero)).Throws<OperationCanceledException>();

        // Another member takes topic-1 and gives it back before the next consume call.
        await using (InMemoryConsumer<string, string> other = CreateConsumer(cluster, "b", new RecordingListener()))
        {
            other.Subscribe("topic");
        }

        if (cancelRevocation)
        {
            // The listener records a revocation only when it completes.
            listeners[0].OnRevoked = CancelFirstCall();
            await Assert.That(async () => await consumer.ConsumeOneAsync(TimeSpan.Zero)).Throws<OperationCanceledException>();
        }

        await consumer.ConsumeOneAsync(TimeSpan.Zero);

        await Assert.That(listeners[0].Events).IsEquivalentTo(
            ["assigned topic-0,topic-1", "revoked topic-1", "assigned topic-1"], CollectionOrdering.Matching);
        await Assert.That(listeners[1].Events).IsEquivalentTo(
            ["assigned topic-0,topic-1", "revoked topic-1", "assigned topic-0,topic-1"], CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SeveralListeners_LeavingAfterACancelledAssignmentRevokesWhatListenersSaw(bool close)
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        RecordingListener[] listeners = [new(), new(), new()];
        await using InMemoryConsumer<string, string> consumer =
            CreateConsumer(cluster, "a", new CompositeRebalanceListener(listeners));
        listeners[1].OnAssigned = CancelFirstCall();
        consumer.Subscribe("topic");
        await Assert.That(async () => await consumer.ConsumeOneAsync(TimeSpan.Zero)).Throws<OperationCanceledException>();

        if (close)
        {
            await consumer.CloseAsync();
        }
        else
        {
            consumer.Unsubscribe();
        }

        await Assert.That(listeners[0].Events).IsEquivalentTo(["assigned topic-0", "revoked topic-0"], CollectionOrdering.Matching);
        await Assert.That(listeners[1].Events).IsEquivalentTo(["assigned topic-0", "revoked topic-0"], CollectionOrdering.Matching);
        await Assert.That(listeners[2].Events).IsEmpty();
    }

    [Test]
    [Arguments(1, false)]
    [Arguments(1, true)]
    [Arguments(2, false)]
    [Arguments(2, true)]
    public async Task LeavingAfterTheFirstListenerCancelsItsAssignment_RevokesIt(int listenerCount, bool close)
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        RecordingListener[] listeners = [.. Enumerable.Range(0, listenerCount).Select(static _ => new RecordingListener())];
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(
            cluster, "a", listenerCount == 1 ? listeners[0] : new CompositeRebalanceListener(listeners));
        listeners[0].OnAssigned = CancelFirstCall();
        consumer.Subscribe("topic");
        await Assert.That(async () => await consumer.ConsumeOneAsync(TimeSpan.Zero)).Throws<OperationCanceledException>();

        if (close)
        {
            await consumer.CloseAsync();
        }
        else
        {
            consumer.Unsubscribe();
        }

        await Assert.That(listeners[0].Events).IsEquivalentTo(["assigned topic-0", "revoked topic-0"], CollectionOrdering.Matching);
        foreach (RecordingListener listener in listeners.Skip(1))
        {
            await Assert.That(listener.Events).IsEmpty();
        }
    }

    [Test]
    public async Task SeveralListeners_PartitionTakenAfterACancelledAssignmentIsRevoked()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 2);
        RecordingListener[] listeners = [new(), new(), new()];
        await using InMemoryConsumer<string, string> consumer =
            CreateConsumer(cluster, "a", new CompositeRebalanceListener(listeners));
        listeners[1].OnAssigned = CancelFirstCall();
        consumer.Subscribe("topic");
        await Assert.That(async () => await consumer.ConsumeOneAsync(TimeSpan.Zero)).Throws<OperationCanceledException>();

        await using InMemoryConsumer<string, string> other = CreateConsumer(cluster, "b", new RecordingListener());
        other.Subscribe("topic");
        await consumer.ConsumeOneAsync(TimeSpan.Zero);

        string kept = Format(consumer.Assignment);
        string taken = kept == "topic-0" ? "topic-1" : "topic-0";
        await Assert.That(listeners[0].Events).IsEquivalentTo(
            ["assigned topic-0,topic-1", $"revoked {taken}"], CollectionOrdering.Matching);
        await Assert.That(listeners[1].Events).IsEquivalentTo(
            ["assigned topic-0,topic-1", $"revoked {taken}", $"assigned {kept}"], CollectionOrdering.Matching);
        await Assert.That(listeners[2].Events).IsEquivalentTo([$"assigned {kept}"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task SeveralListeners_RemovalAfterACancelledAssignmentReportsPartitionsLost()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        RecordingListener[] listeners = [new(), new()];
        await using InMemoryConsumer<string, string> consumer =
            CreateConsumer(cluster, "a", new CompositeRebalanceListener(listeners));
        listeners[1].OnAssigned = CancelFirstCall();
        consumer.Subscribe("topic");
        await Assert.That(async () => await consumer.ConsumeOneAsync(TimeSpan.Zero)).Throws<OperationCanceledException>();

        cluster.RemoveConsumerGroupMembers("group", [new ConsumerGroupMemberIdentity { MemberId = "a" }]);
        consumer.Assign(s_partition0);
        await consumer.ConsumeOneAsync(TimeSpan.Zero);

        foreach (RecordingListener listener in listeners)
        {
            await Assert.That(listener.Events).IsEquivalentTo(["assigned topic-0", "lost topic-0"], CollectionOrdering.Matching);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SeveralListeners_LeavingFromAnAssignedCallbackSkipsLaterListeners(bool close)
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        RecordingListener[] listeners = [new(), new(), new()];
        await using InMemoryConsumer<string, string> consumer =
            CreateConsumer(cluster, "a", new CompositeRebalanceListener(listeners));
        listeners[1].OnAssigned = async () =>
        {
            if (close)
            {
                await consumer.CloseAsync();
            }
            else
            {
                consumer.Unsubscribe();
            }
        };
        consumer.Subscribe("topic");

        try
        {
            await consumer.ConsumeOneAsync(TimeSpan.Zero).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (ObjectDisposedException) when (close)
        {
            // The consume call resumes after the callback and observes the closed consumer.
        }

        await Assert.That(listeners[0].Events).IsEquivalentTo(["assigned topic-0", "revoked topic-0"], CollectionOrdering.Matching);
        await Assert.That(listeners[1].Events).IsEquivalentTo(["assigned topic-0", "revoked topic-0"], CollectionOrdering.Matching);
        await Assert.That(listeners[2].Events).IsEmpty();
    }

    [Test]
    public async Task ManualAssignment_DoesNotInvokeTheListener()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 2);
        var listener = new RecordingListener();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener);

        consumer.Assign(s_partition0, s_partition1);
        await consumer.ConsumeOneAsync(TimeSpan.Zero);
        consumer.Unassign();
        await consumer.CloseAsync();

        await Assert.That(listener.Events).IsEmpty();
    }

    [Test]
    public async Task SwitchingToManualAssignment_RevokesSubscribedPartitions()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 2);
        var listener = new RecordingListener();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener);
        consumer.Subscribe("topic");
        await consumer.ConsumeOneAsync(TimeSpan.Zero);

        consumer.Assign(s_partition0);
        await consumer.ConsumeOneAsync(TimeSpan.Zero);
        await consumer.CloseAsync();

        await Assert.That(listener.Events).IsEquivalentTo(["assigned topic-0,topic-1", "revoked topic-0,topic-1"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task EmptyIncrementalAssign_RevokesSubscribedPartitions()
    {
        InMemoryKafkaCluster cluster = CreateCluster(partitions: 1);
        var listener = new RecordingListener();
        await using InMemoryConsumer<string, string> consumer = CreateConsumer(cluster, "a", listener);
        consumer.Subscribe("topic");
        await consumer.ConsumeOneAsync(TimeSpan.Zero);

        consumer.IncrementalAssign([]);
        await consumer.ConsumeOneAsync(TimeSpan.Zero);

        await Assert.That(listener.Events).IsEquivalentTo(["assigned topic-0", "revoked topic-0"], CollectionOrdering.Matching);
    }

    private static InMemoryKafkaCluster CreateCluster(int partitions)
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("topic", partitions);
        return cluster;
    }

    private static InMemoryConsumer<string, string> CreateConsumer(
        InMemoryKafkaCluster cluster,
        string memberId,
        IRebalanceListener listener,
        OffsetCommitMode mode = OffsetCommitMode.Auto)
    {
        return new(cluster, new InMemoryConsumerOptions
        {
            GroupId = "group",
            MemberId = memberId,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            OffsetCommitMode = mode,
            RebalanceListener = listener
        });
    }

    private static Func<ValueTask> CancelFirstCall()
    {
        int calls = 0;
        return () => Interlocked.Increment(ref calls) == 1
            ? throw new OperationCanceledException()
            : ValueTask.CompletedTask;
    }

    private static async Task ProduceAsync(InMemoryKafkaCluster cluster, int count, int partition = 0)
    {
        await using var producer = new InMemoryProducer<string, string>(cluster);
        for (int i = 0; i < count; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = "topic",
                Partition = partition,
                Key = "key",
                Value = $"value-{i}"
            });
        }
    }

    private static string Format(IEnumerable<TopicPartition> partitions)
    {
        return string.Join(',', partitions
            .OrderBy(static partition => partition.Topic, StringComparer.Ordinal)
            .ThenBy(static partition => partition.Partition)
            .Select(Format));
    }

    private static string Format(TopicPartition partition)
    {
        return $"{partition.Topic}-{partition.Partition}";
    }

    private sealed class RecordingListener : IRebalanceListener
    {
        private readonly Lock _gate = new();
        private readonly List<string> _events = [];

        public Func<ValueTask>? OnRevoked
        {
            get; set;
        }

        public Func<ValueTask>? OnLost
        {
            get; set;
        }

        public Func<ValueTask>? OnAssigned
        {
            get; set;
        }

        public bool ThrowOnAssigned
        {
            get; init;
        }

        public TaskCompletionSource Revoked
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<string> Events
        {
            get
            {
                lock (_gate)
                {
                    return _events.ToArray();
                }
            }
        }

        public async ValueTask OnPartitionsAssignedAsync(
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            Record("assigned", partitions);
            if (ThrowOnAssigned)
            {
                throw new InvalidOperationException("listener failure");
            }

            if (OnAssigned is { } onAssigned)
            {
                await onAssigned();
            }
        }

        public async ValueTask OnPartitionsRevokedAsync(
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            if (OnRevoked is { } onRevoked)
            {
                await onRevoked();
            }

            Record("revoked", partitions);
            Revoked.TrySetResult();
        }

        public async ValueTask OnPartitionsLostAsync(
            IEnumerable<TopicPartition> partitions,
            CancellationToken cancellationToken)
        {
            if (OnLost is { } onLost)
            {
                await onLost();
            }

            Record("lost", partitions);
        }

        private void Record(string kind, IEnumerable<TopicPartition> partitions)
        {
            lock (_gate)
            {
                _events.Add($"{kind} {Format(partitions)}");
            }
        }
    }
}
