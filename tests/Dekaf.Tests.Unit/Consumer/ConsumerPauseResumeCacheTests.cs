using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Dekaf.Consumer;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using NSubstitute;

namespace Dekaf.Tests.Unit.Consumer;

public sealed class ConsumerPauseResumeCacheTests
{
    private const string PrefetchedTopic = "prefetched-topic";

    private sealed class CallbackOnceDeserializer(Action callback) : IDeserializer<string>
    {
        private Action? _callback = callback;

        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            Interlocked.Exchange(ref _callback, null)?.Invoke();
            return Serializers.String.Deserialize(data, context);
        }
    }

    private static readonly MethodInfo s_buildFetchRequestTopicsMethod =
        typeof(KafkaConsumer<string, string>).GetMethod(
            "BuildFetchRequestTopics",
            BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("BuildFetchRequestTopics method not found");

    private static readonly MethodInfo s_groupPartitionsByBrokerMethod =
        typeof(KafkaConsumer<string, string>).GetMethod(
            "GroupPartitionsByBrokerAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("GroupPartitionsByBrokerAsync method not found");

    private static readonly MethodInfo s_publishPausedSnapshotMethod =
        typeof(KafkaConsumer<string, string>).GetMethod(
            "PublishPausedSnapshot",
            BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("PublishPausedSnapshot method not found");

    private static readonly FieldInfo s_cachedPartitionsByBrokerField =
        typeof(KafkaConsumer<string, string>).GetField(
            "_cachedPartitionsByBroker",
            BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("_cachedPartitionsByBroker field not found");

    private static readonly FieldInfo s_fetchRequestTemplateCacheField =
        typeof(KafkaConsumer<string, string>).GetField(
            "_fetchRequestTemplateCache",
            BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("_fetchRequestTemplateCache field not found");

    private static readonly FieldInfo s_preferredReadReplicasField =
        typeof(KafkaConsumer<string, string>).GetField(
            "_preferredReadReplicas",
            BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("_preferredReadReplicas field not found");

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Resume_WakesIdlePrefetchOnce(bool resumeBeforeWait)
    {
        var partition = new TopicPartition("topic-a", 0);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        consumer.Assign(partition);
        consumer.Pause(partition);
        consumer.PrefetchIdleTimeoutForTest = static () => Timeout.Infinite;

        if (resumeBeforeWait)
        {
            consumer.Resume(partition);
        }

        ValueTask<bool> wake = consumer.WaitForPrefetchResumeAsync();
        if (!resumeBeforeWait)
        {
            await Assert.That(wake.IsCompleted).IsFalse();
            consumer.Resume(partition);
        }

        await Assert.That(wake.IsCompletedSuccessfully).IsTrue();
        await Assert.That(await wake).IsTrue();

        consumer.Resume(partition);
        consumer.PrefetchIdleTimeoutForTest = static () => 0;
        await Assert.That(await consumer.WaitForPrefetchResumeAsync()).IsFalse();
    }

    [Test]
    public async Task PauseResume_WhenCachesAreEmpty_LeavesCachesEmpty()
    {
        var partition0 = new TopicPartition("topic-a", 0);
        IConnectionPool pool = Substitute.For<IConnectionPool>();

        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        consumer.Assign(partition0);

        consumer.Pause(partition0);

        await Assert.That(GetCachedPartitionsByBroker(consumer)).IsNull();
        await Assert.That(GetFetchRequestTemplateCacheCount(consumer)).IsEqualTo(0);

        consumer.Resume(partition0);

        await Assert.That(GetCachedPartitionsByBroker(consumer)).IsNull();
        await Assert.That(GetFetchRequestTemplateCacheCount(consumer)).IsEqualTo(0);
    }

    [Test]
    public async Task PauseSnapshot_CapturesMutationAfterWaitingForPublication()
    {
        var partition0 = new TopicPartition("topic-a", 0);
        var partition1 = new TopicPartition("topic-a", 1);
        IConnectionPool pool = Substitute.For<IConnectionPool>();

        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        consumer.Assign(partition0, partition1);
        var paused = (ConcurrentDictionary<TopicPartition, byte>)GetField("_paused").GetValue(consumer)!;
        var epoch = (BatchIterationEpoch)GetField("_batchIterationEpoch").GetValue(consumer)!;
        using var publisherMutated = new ManualResetEventSlim();
        Exception? publisherFailure = null;
        var publisher = new Thread(() =>
        {
            try
            {
                paused.TryAdd(partition0, 0);
                publisherMutated.Set();
                s_publishPausedSnapshotMethod.Invoke(consumer, null);
            }
            catch (Exception exception)
            {
                publisherFailure = exception;
            }
            finally
            {
                publisherMutated.Set();
            }
        })
        {
            IsBackground = true
        };

        epoch.BeginPublication();
        try
        {
            publisher.Start();
            publisherMutated.Wait();
            paused.TryAdd(partition1, 0);
        }
        finally
        {
            epoch.EndPublication();
        }

        publisher.Join();
        var snapshot = (HashSet<TopicPartition>)GetField("_pausedSnapshot").GetValue(consumer)!;

        await Assert.That(publisherFailure).IsNull();
        await Assert.That(snapshot.Contains(partition0)).IsTrue();
        await Assert.That(snapshot.Contains(partition1)).IsTrue();
    }

    [Test]
    public async Task PausedPartition_WithPendingClear_UsesDiscardPriority()
    {
        var partition = new TopicPartition("topic-a", 0);
        IConnectionPool pool = Substitute.For<IConnectionPool>();

        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        consumer.Assign(partition);
        consumer.Pause(partition);
        MethodInfo stagePendingClear = typeof(KafkaConsumer<string, string>).GetMethod(
            "StagePendingFetchClear",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("StagePendingFetchClear method not found");
        MethodInfo canContinueWithPause = typeof(KafkaConsumer<string, string>).GetMethod(
            "CanContinueBatchIterationWithPause",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("CanContinueBatchIterationWithPause method not found");
        stagePendingClear.Invoke(consumer, [partition]);
        object?[] arguments = [partition, false];

        bool canContinue = (bool)canContinueWithPause.Invoke(consumer, arguments)!;

        await Assert.That(canContinue).IsFalse();
        await Assert.That((bool)arguments[1]!).IsFalse();
    }

    [Test]
    public async Task PauseResume_UpdatesPartitionBrokerCacheIncrementally()
    {
        var partition0 = new TopicPartition("topic-a", 0);
        var partition1 = new TopicPartition("topic-a", 1);
        IConnectionPool pool = Substitute.For<IConnectionPool>();

        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        consumer.Assign(partition0, partition1);

        Dictionary<int, List<TopicPartition>> groups = await InvokeGroupPartitionsByBrokerAsync(consumer).ConfigureAwait(false);
        await Assert.That(groups[1].Count).IsEqualTo(2);

        consumer.Pause(partition0);

        Dictionary<int, List<TopicPartition>>? pausedCache = GetCachedPartitionsByBroker(consumer);
        await Assert.That(pausedCache).IsNotNull();
        await Assert.That(pausedCache![1].Count).IsEqualTo(1);
        await Assert.That(pausedCache[1].Contains(partition1)).IsTrue();
        await Assert.That(pausedCache[1].Contains(partition0)).IsFalse();

        consumer.Resume(partition0);

        Dictionary<int, List<TopicPartition>>? resumedCache = GetCachedPartitionsByBroker(consumer);
        await Assert.That(resumedCache).IsNotNull();
        await Assert.That(resumedCache![1].Count).IsEqualTo(2);
        await Assert.That(resumedCache[1].Contains(partition0)).IsTrue();
        await Assert.That(resumedCache[1].Contains(partition1)).IsTrue();
    }

    [Test]
    public async Task Resume_WithPreferredReadReplica_InvalidatesPartitionBrokerCache()
    {
        var partition0 = new TopicPartition("topic-a", 0);
        var partition1 = new TopicPartition("topic-a", 1);
        IConnectionPool pool = Substitute.For<IConnectionPool>();

        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        consumer.Assign(partition0, partition1);

        _ = await InvokeGroupPartitionsByBrokerAsync(consumer).ConfigureAwait(false);
        consumer.Pause(partition0);
        await Assert.That(GetCachedPartitionsByBroker(consumer)).IsNotNull();

        AddPreferredReadReplica(consumer, partition1, replicaId: 2);
        consumer.Resume(partition0);

        await Assert.That(GetCachedPartitionsByBroker(consumer)).IsNull();
    }

    [Test]
    public async Task Resume_WithUnknownLeader_InvalidatesPartitionBrokerCache()
    {
        var knownPartition = new TopicPartition("topic-a", 0);
        var missingLeaderPartition = new TopicPartition("topic-a", 99);
        IConnectionPool pool = Substitute.For<IConnectionPool>();

        await using MetadataManager metadataManager = CreateMetadataManager(
            pool,
            new PartitionMetadataSeed("topic-a", 0, 1));
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        consumer.Assign(knownPartition, missingLeaderPartition);

        consumer.Pause(missingLeaderPartition);
        _ = await InvokeGroupPartitionsByBrokerAsync(consumer).ConfigureAwait(false);
        await Assert.That(GetCachedPartitionsByBroker(consumer)).IsNotNull();

        consumer.Resume(missingLeaderPartition);

        await Assert.That(GetCachedPartitionsByBroker(consumer)).IsNull();
    }

    [Test]
    public async Task Pause_AllPartitionsInBrokerBucket_DropsBucketFromPartitionBrokerCache()
    {
        var partition0 = new TopicPartition("topic-a", 0);
        var partition1 = new TopicPartition("topic-a", 1);
        IConnectionPool pool = Substitute.For<IConnectionPool>();

        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        consumer.Assign(partition0, partition1);

        _ = await InvokeGroupPartitionsByBrokerAsync(consumer).ConfigureAwait(false);

        consumer.Pause(partition0, partition1);

        Dictionary<int, List<TopicPartition>>? pausedCache = GetCachedPartitionsByBroker(consumer);
        await Assert.That(pausedCache).IsNotNull();
        await Assert.That(pausedCache!.Count).IsEqualTo(0);
    }

    [Test]
    public async Task PauseResume_InvalidatesFetchRequestTemplateCache()
    {
        var partition0 = new TopicPartition("topic-a", 0);
        var partition1 = new TopicPartition("topic-a", 1);
        var partitions = new List<TopicPartition> { partition0, partition1 };
        IConnectionPool pool = Substitute.For<IConnectionPool>();

        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        consumer.Assign(partition0, partition1);

        List<FetchRequestTopic> fetchTopics = InvokeBuildFetchRequestTopics(consumer, partitions);
        ConsumerFetchPools.ReturnFetchRequestTopics(fetchTopics);
        await Assert.That(GetFetchRequestTemplateCacheCount(consumer)).IsEqualTo(1);

        consumer.Pause(partition0);

        await Assert.That(GetFetchRequestTemplateCacheCount(consumer)).IsEqualTo(0);
        List<FetchRequestTopic> pausedFetchTopics = InvokeBuildFetchRequestTopics(consumer, [partition1]);
        ConsumerFetchPools.ReturnFetchRequestTopics(pausedFetchTopics);
        await Assert.That(GetFetchRequestTemplateCacheCount(consumer)).IsEqualTo(1);

        consumer.Resume(partition0);

        await Assert.That(GetFetchRequestTemplateCacheCount(consumer)).IsEqualTo(0);
    }

    [Test]
    public async Task Pause_AllPartitionsInTopicBucket_ClearsFetchRequestTemplateCache()
    {
        var partition0 = new TopicPartition("topic-a", 0);
        var partition1 = new TopicPartition("topic-a", 1);
        var partitions = new List<TopicPartition> { partition0, partition1 };
        IConnectionPool pool = Substitute.For<IConnectionPool>();

        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        consumer.Assign(partition0, partition1);

        List<FetchRequestTopic> fetchTopics = InvokeBuildFetchRequestTopics(consumer, partitions);
        ConsumerFetchPools.ReturnFetchRequestTopics(fetchTopics);

        consumer.Pause(partition0, partition1);

        await Assert.That(GetFetchRequestTemplateCacheCount(consumer)).IsEqualTo(0);
    }

    [Test]
    public async Task PauseResume_WithMultipleBrokersAndTopics_UpdatesBrokerCacheAndInvalidatesFetchTemplateCache()
    {
        var topicA0 = new TopicPartition("topic-a", 0);
        var topicB0 = new TopicPartition("topic-b", 0);
        var topicB1 = new TopicPartition("topic-b", 1);
        var partitions = new List<TopicPartition> { topicA0, topicB0, topicB1 };
        IConnectionPool pool = Substitute.For<IConnectionPool>();

        await using MetadataManager metadataManager = CreateMetadataManager(
            pool,
            new PartitionMetadataSeed("topic-a", 0, 1),
            new PartitionMetadataSeed("topic-b", 0, 2),
            new PartitionMetadataSeed("topic-b", 1, 2));
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        consumer.Assign(topicA0, topicB0, topicB1);

        _ = await InvokeGroupPartitionsByBrokerAsync(consumer).ConfigureAwait(false);
        List<FetchRequestTopic> fetchTopics = InvokeBuildFetchRequestTopics(consumer, partitions);
        ConsumerFetchPools.ReturnFetchRequestTopics(fetchTopics);
        await Assert.That(GetFetchRequestTemplateCacheCount(consumer)).IsEqualTo(1);

        consumer.Pause(topicB0);

        Dictionary<int, List<TopicPartition>>? pausedBrokerCache = GetCachedPartitionsByBroker(consumer);
        await Assert.That(pausedBrokerCache).IsNotNull();
        await Assert.That(pausedBrokerCache![1]).IsEquivalentTo(new[] { topicA0 });
        await Assert.That(pausedBrokerCache[2]).IsEquivalentTo(new[] { topicB1 });
        await Assert.That(GetFetchRequestTemplateCacheCount(consumer)).IsEqualTo(0);

        consumer.Resume(topicB0);

        Dictionary<int, List<TopicPartition>>? resumedBrokerCache = GetCachedPartitionsByBroker(consumer);
        await Assert.That(resumedBrokerCache).IsNotNull();
        await Assert.That(resumedBrokerCache![1]).IsEquivalentTo(new[] { topicA0 });
        await Assert.That(resumedBrokerCache[2]).IsEquivalentTo(new[] { topicB1, topicB0 });
        await Assert.That(GetFetchRequestTemplateCacheCount(consumer)).IsEqualTo(0);
    }

    [Test]
    public async Task ConsumeAsync_PausedPrefetchedPartition_PreservesRecordsAndAllowsOtherPartition()
    {
        var pausedPartition = new TopicPartition(PrefetchedTopic, 0);
        var activePartition = new TopicPartition(PrefetchedTopic, 1);
        await using KafkaConsumer<string, string> consumer = CreatePrefetchedConsumer(
            CreatePendingFetch(pausedPartition, 10, 2),
            CreatePendingFetch(activePartition, 20, 1),
            CreatePendingFetch(pausedPartition, 12, 1));

        consumer.Pause(pausedPartition);
        await using IAsyncEnumerator<ConsumeResult<string, string>> records = consumer.ConsumeAsync().GetAsyncEnumerator();

        await Assert.That(await records.MoveNextAsync()).IsTrue();
        await Assert.That(records.Current.Topic).IsEqualTo(activePartition.Topic);
        await Assert.That(records.Current.Partition).IsEqualTo(activePartition.Partition);

        consumer.Resume(pausedPartition);

        await Assert.That(await records.MoveNextAsync()).IsTrue();
        await Assert.That(records.Current.Topic).IsEqualTo(pausedPartition.Topic);
        await Assert.That(records.Current.Partition).IsEqualTo(pausedPartition.Partition);
        await Assert.That(records.Current.Offset).IsEqualTo(10);
        await Assert.That(await records.MoveNextAsync()).IsTrue();
        await Assert.That(records.Current.Topic).IsEqualTo(pausedPartition.Topic);
        await Assert.That(records.Current.Partition).IsEqualTo(pausedPartition.Partition);
        await Assert.That(records.Current.Offset).IsEqualTo(11);
        await Assert.That(await records.MoveNextAsync()).IsTrue();
        await Assert.That(records.Current.Offset).IsEqualTo(12);
    }

    [Test]
    public async Task PrefetchDrain_PausePublicationBetweenSamePartitionFetches_PreservesFifo()
    {
        var partition = new TopicPartition(PrefetchedTopic, 0);
        await using KafkaConsumer<string, string> consumer = CreatePrefetchedConsumer();
        consumer.Assign(partition);
        var fetchPositions = (ConcurrentDictionary<TopicPartition, long>)GetField("_fetchPositions").GetValue(consumer)!;
        fetchPositions[partition] = 0;
        MethodInfo enqueue = typeof(KafkaConsumer<string, string>).GetMethod(
            "EnqueuePendingFetch",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("EnqueuePendingFetch method not found");
        MethodInfo prepare = typeof(KafkaConsumer<string, string>).GetMethod(
            "PreparePendingFetchesForDelivery",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("PreparePendingFetchesForDelivery method not found");

        enqueue.Invoke(consumer, [CreatePendingFetch(partition, 10, 1)]);
        consumer.Pause(partition);
        enqueue.Invoke(consumer, [CreatePendingFetch(partition, 20, 1)]);
        consumer.Resume(partition);
        prepare.Invoke(consumer, null);

        var active = (Queue<PendingFetchData>)GetField("_pendingFetches").GetValue(consumer)!;
        PendingFetchData[] ordered = active.ToArray();
        await Assert.That(ordered).Count().IsEqualTo(2);
        await Assert.That(ordered[0].GetBatches()[0].BaseOffset).IsEqualTo(10L);
        await Assert.That(ordered[1].GetBatches()[0].BaseOffset).IsEqualTo(20L);
    }

    [Test]
    public async Task BatchIteration_UnassignedPartitionWithStalePause_IsStoppedNotPaused()
    {
        var partition = new TopicPartition(PrefetchedTopic, 0);
        await using KafkaConsumer<string, string> consumer = CreatePrefetchedConsumer(CreatePendingFetch(partition, 10, 1));
        consumer.Pause(partition);
        var assignment = (HashSet<TopicPartition>)GetField("_assignment").GetValue(consumer)!;
        assignment.Remove(partition);
        MethodInfo publishAssignment = typeof(KafkaConsumer<string, string>).GetMethod(
            "PublishAssignmentSnapshot",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("PublishAssignmentSnapshot method not found");
        publishAssignment.Invoke(consumer, null);
        MethodInfo canContinue = typeof(KafkaConsumer<string, string>).GetMethod(
            "CanContinueBatchIterationWithPause",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("CanContinueBatchIterationWithPause method not found");
        object?[] arguments = [partition, false];

        bool result = (bool)canContinue.Invoke(consumer, arguments)!;

        await Assert.That(result).IsFalse();
        await Assert.That((bool)arguments[1]!).IsFalse();
    }

    [Test]
    public async Task ConsumeAsync_PauseDuringDeserialization_ReplaysSuppressedRecordAfterResume()
    {
        var pausedPartition = new TopicPartition(PrefetchedTopic, 0);
        var activePartition = new TopicPartition(PrefetchedTopic, 1);
        KafkaConsumer<string, string>? consumer = null;
        var deserializer = new CallbackOnceDeserializer(() => consumer!.Pause(pausedPartition));
        KafkaConsumer<string, string> createdConsumer = CreatePrefetchedConsumer(
            deserializer,
            CreatePendingFetch(pausedPartition, 10, 1),
            CreatePendingFetch(activePartition, 20, 1));
        consumer = createdConsumer;
        await using KafkaConsumer<string, string> ownedConsumer = createdConsumer;
        await using IAsyncEnumerator<ConsumeResult<string, string>> records = createdConsumer.ConsumeAsync().GetAsyncEnumerator();

        await Assert.That(await records.MoveNextAsync()).IsTrue();
        await Assert.That(records.Current.Partition).IsEqualTo(activePartition.Partition);

        createdConsumer.Resume(pausedPartition);

        await Assert.That(await records.MoveNextAsync()).IsTrue();
        await Assert.That(records.Current.Partition).IsEqualTo(pausedPartition.Partition);
        await Assert.That(records.Current.Offset).IsEqualTo(10);
    }

    private sealed class AsyncCallbackOnceDeserializer(Action callback) : IAsyncDeserializer<string>
    {
        private Action? _callback = callback;

        public ValueTask<string> DeserializeAsync(
            ReadOnlyMemory<byte> data,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Exchange(ref _callback, null)?.Invoke();
            return new ValueTask<string>(Serializers.String.Deserialize(data, context));
        }
    }

    [Test]
    public async Task ConsumeOneAsync_PausedPrefetchedPartition_PreservesRecordAndAllowsOtherPartition()
    {
        var pausedPartition = new TopicPartition(PrefetchedTopic, 0);
        var activePartition = new TopicPartition(PrefetchedTopic, 1);
        await using KafkaConsumer<string, string> consumer = CreatePrefetchedConsumer(
            CreatePendingFetch(pausedPartition, 10, 1),
            CreatePendingFetch(activePartition, 20, 1));

        consumer.Pause(pausedPartition);

        ConsumeResult<string, string>? active = await consumer.ConsumeOneAsync(Timeout.InfiniteTimeSpan);
        await Assert.That(active).IsNotNull();
        await Assert.That(active!.Value.Topic).IsEqualTo(activePartition.Topic);
        await Assert.That(active.Value.Partition).IsEqualTo(activePartition.Partition);
        await Assert.That(active.Value.Offset).IsEqualTo(20);

        consumer.Resume(pausedPartition);

        ConsumeResult<string, string>? resumed = await consumer.ConsumeOneAsync(Timeout.InfiniteTimeSpan);
        await Assert.That(resumed).IsNotNull();
        await Assert.That(resumed!.Value.Topic).IsEqualTo(pausedPartition.Topic);
        await Assert.That(resumed.Value.Partition).IsEqualTo(pausedPartition.Partition);
        await Assert.That(resumed.Value.Offset).IsEqualTo(10);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task DirectPausedDelay_ResumeCompletesAndCancellationPropagates(
        bool callerCancellation,
        bool internalCancellation)
    {
        var partition = new TopicPartition(PrefetchedTopic, 0);
        await using KafkaConsumer<string, string> consumer = CreatePrefetchedConsumer(CreatePendingFetch(partition, 10, 1));
        consumer.Pause(partition);
        int version = (int)GetField("_pausedSnapshotVersion").GetValue(consumer)!;
        FieldInfo pausedDirectFetchCancellationSource = GetField("_pausedDirectFetchCancellationSource");
        Func<int, CancellationTokenSource, CancellationToken, ValueTask> delay = typeof(KafkaConsumer<string, string>)
            .GetMethod("DelayPausedDirectFetchAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<int, CancellationTokenSource, CancellationToken, ValueTask>>(consumer);
        var exceptionCount = new StrongBox<int>();
        var observedOperation = new AsyncLocal<StrongBox<int>?>();

        void ObserveException(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs args)
        {
            if (args.Exception is OperationCanceledException && observedOperation.Value is { } count)
            {
                Interlocked.Increment(ref count.Value);
            }
        }

        AppDomain.CurrentDomain.FirstChanceException += ObserveException;
        try
        {
            observedOperation.Value = exceptionCount;
            // The paused delay is a fixed 100 ms. A starved thread pool can let it elapse
            // before the test wakes it, which tests nothing; repeat until the wake lands first.
            while (true)
            {
                using var consumeSource = new CancellationTokenSource();
                using var callerSource = new CancellationTokenSource();
                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                ValueTask wait = delay(version, consumeSource, callerSource.Token);
                if (wait.IsCompleted)
                {
                    await wait;
                    pausedDirectFetchCancellationSource.SetValue(consumer, null);
                    continue;
                }

                if (callerCancellation)
                {
                    callerSource.Cancel();
                }

                if (internalCancellation)
                {
                    consumeSource.Cancel();
                }
                else
                {
                    consumer.Resume(partition);
                }

                if (!callerCancellation && !internalCancellation)
                {
                    await wait;
                    break;
                }

                try
                {
                    await wait;
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                // Swallowing the cancellation is a defect unless the delay itself had elapsed.
                await Assert.That(stopwatch.Elapsed).IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(100));
                pausedDirectFetchCancellationSource.SetValue(consumer, null);
                if (!internalCancellation)
                {
                    // Resume ran this attempt; pause again under a fresh snapshot version.
                    consumer.Pause(partition);
                    version = (int)GetField("_pausedSnapshotVersion").GetValue(consumer)!;
                }
            }

            if (!callerCancellation && !internalCancellation)
            {
                await Assert.That(exceptionCount.Value).IsEqualTo(0);
            }
        }
        finally
        {
            observedOperation.Value = null;
            AppDomain.CurrentDomain.FirstChanceException -= ObserveException;
            pausedDirectFetchCancellationSource.SetValue(consumer, null);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DirectFetch_ResumeBeforeFetchWithParkedFetch_DeliversEachOffsetOnce(bool recreateOtherTopic)
    {
        // Pausing parks the partly delivered fetch and rewinds the direct fetch position to the
        // consumed offset. A resume that lands after the batch loop applied the snapshot but
        // before the direct fetch must not refetch the records the parked fetch still holds.
        // Recreating another assigned topic makes the fetch's grouping step apply that resume
        // itself, moving the parked fetch back to the active queue before the fetch is built.
        var partition = new TopicPartition("topic-a", 0);
        // Beyond topic-b's partition count, so its recreation needs no offset reset request.
        var recreatedPartition = new TopicPartition("topic-b", 1);
        var requestedOffsets = new List<long>();
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        connection.SendAsync<FetchRequest, FetchResponse>(
                Arg.Any<FetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                long fetchOffset = call.Arg<FetchRequest>().Topics[0].Partitions[0].FetchOffset;
                requestedOffsets.Add(fetchOffset);
                return ValueTask.FromResult(CreateFetchResponse(partition, fetchOffset, endOffsetExclusive: 10));
            });
        pool.GetConnectionByIndexAsync(1, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(connection));

        await using MetadataManager metadataManager = CreateMetadataManager(pool, new PartitionMetadataSeed("topic-a", 0, 1));
        await using var consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                ClientId = "test-consumer",
                EnableFetchSessions = false,
                QueuedMinMessages = 1
            },
            Serializers.String,
            Serializers.String,
            pool,
            metadataManager);
        if (recreateOtherTopic)
        {
            metadataManager.Metadata.Update(
                new MetadataResponse
                {
                    Brokers = [new BrokerMetadata { NodeId = 1, Host = "broker-1", Port = 9091 }],
                    Topics =
                    [
                        new TopicMetadata
                        {
                            ErrorCode = ErrorCode.None,
                            Name = recreatedPartition.Topic,
                            TopicId = Guid.NewGuid(),
                            Partitions =
                            [
                                new PartitionMetadata
                                {
                                    ErrorCode = ErrorCode.None,
                                    PartitionIndex = 0,
                                    LeaderId = 1,
                                    LeaderEpoch = 5,
                                    ReplicaNodes = [1],
                                    IsrNodes = [1]
                                }
                            ]
                        }
                    ]
                },
                mergeTopics: true);
            consumer.Assign(partition, recreatedPartition);
            // The other topic stays paused, so the fetch never resolves a leader for it.
            consumer.Pause(recreatedPartition);
            ((Dictionary<string, Guid>)GetField("_observedTopicIds").GetValue(consumer)!)[recreatedPartition.Topic] = Guid.NewGuid();
        }
        else
        {
            consumer.Assign(partition);
        }

        GetField("_initialized").SetValue(consumer, true);
        var fetchPositions = (ConcurrentDictionary<TopicPartition, long>)GetField("_fetchPositions").GetValue(consumer)!;
        fetchPositions[partition] = 10;
        ((Queue<PendingFetchData>)GetField("_pendingFetches").GetValue(consumer)!).Enqueue(CreatePendingFetch(partition, 0, 10));
        GetField("_pendingFetchDepth").SetValue(consumer, 1);
        Action prepareDelivery = typeof(KafkaConsumer<string, string>)
            .GetMethod("PreparePendingFetchesForDelivery", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Action>(consumer);
        Func<CancellationToken, ValueTask> fetchRecords = typeof(KafkaConsumer<string, string>)
            .GetMethod("FetchRecordsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<CancellationToken, ValueTask>>(consumer);

        var delivered = new List<long>();
        for (int i = 0; i < 3; i++)
        {
            await Assert.That(TryConsumeOneFromPendingFetches(consumer, out ConsumeResult<string, string> result)).IsTrue();
            delivered.Add(result.Offset);
        }

        consumer.Pause(partition);
        prepareDelivery();
        await Assert.That(fetchPositions[partition]).IsEqualTo(3L);

        // Resume is published but not yet applied by the batch loop when the direct fetch runs.
        consumer.Resume(partition);
        await fetchRecords(CancellationToken.None);

        prepareDelivery();
        while (TryConsumeOneFromPendingFetches(consumer, out ConsumeResult<string, string> result))
        {
            delivered.Add(result.Offset);
        }

        await fetchRecords(CancellationToken.None);
        prepareDelivery();
        while (TryConsumeOneFromPendingFetches(consumer, out ConsumeResult<string, string> result))
        {
            delivered.Add(result.Offset);
        }

        await Assert.That(delivered).IsEquivalentTo([0L, 1L, 2L, 3L, 4L, 5L, 6L, 7L, 8L, 9L]);
        await Assert.That(requestedOffsets).IsEquivalentTo([10L]);
    }

    private static FetchResponse CreateFetchResponse(TopicPartition partition, long fetchOffset, long endOffsetExclusive)
    {
        int recordCount = (int)Math.Max(0, endOffsetExclusive - fetchOffset);
        var records = new Record[recordCount];
        for (int i = 0; i < records.Length; i++)
        {
            records[i] = new Record { OffsetDelta = i, Value = Encoding.UTF8.GetBytes($"value-{fetchOffset + i}") };
        }

        return new FetchResponse
        {
            Responses =
            [
                new FetchResponseTopic
                {
                    Topic = partition.Topic,
                    Partitions =
                    [
                        new FetchResponsePartition
                        {
                            PartitionIndex = partition.Partition,
                            HighWatermark = endOffsetExclusive,
                            Records = recordCount == 0
                                ? []
                                : [new RecordBatch { BaseOffset = fetchOffset, BaseTimestamp = 1_700_000_000_000, Records = records }]
                        }
                    ]
                }
            ]
        };
    }

    [Test]
    public async Task DirectPausedDelay_ResumePublishedBeforeVersionCapture_CompletesWithoutCancellation()
    {
        // Resume publishes its version, then updates the partition cache, then wakes the waiter.
        // A fetch that starts in between captures the new version with the stale all-paused cache.
        var partition = new TopicPartition(PrefetchedTopic, 0);
        await using KafkaConsumer<string, string> consumer = CreatePrefetchedConsumer(CreatePendingFetch(partition, 10, 1));
        consumer.Pause(partition);
        int version = (int)GetField("_pausedSnapshotVersion").GetValue(consumer)!;
        Func<int, CancellationTokenSource, CancellationToken, ValueTask> delay = typeof(KafkaConsumer<string, string>)
            .GetMethod("DelayPausedDirectFetchAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<int, CancellationTokenSource, CancellationToken, ValueTask>>(consumer);
        Action wake = typeof(KafkaConsumer<string, string>)
            .GetMethod("WakePausedDirectFetch", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Action>(consumer);

        // The delay can elapse before the wake on a starved thread pool; repeat until the wake lands first.
        bool woken = false;
        while (!woken)
        {
            using var consumeSource = new CancellationTokenSource();
            try
            {
                ValueTask wait = delay(version, consumeSource, CancellationToken.None);
                woken = !wait.IsCompleted;
                wake();
                await wait;
                await Assert.That(consumeSource.IsCancellationRequested).IsTrue();
            }
            finally
            {
                GetField("_pausedDirectFetchCancellationSource").SetValue(consumer, null);
            }
        }
    }

    [Test]
    public async Task ConsumeOneAsync_ResumeDuringDirectPausedDelay_WakesRetainedRecord()
    {
        var partition = new TopicPartition(PrefetchedTopic, 0);
        await using KafkaConsumer<string, string> consumer = CreatePrefetchedConsumer(CreatePendingFetch(partition, 10, 1));
        consumer.Pause(partition);

        using var cancellationSource = new CancellationTokenSource();
        Task<ConsumeResult<string, string>?> consume = consumer.ConsumeOneAsync(Timeout.InfiniteTimeSpan, cancellationSource.Token).AsTask();
        FieldInfo pausedDirectFetchCancellationSource = GetField("_pausedDirectFetchCancellationSource");
        try
        {
            await TestWait.UntilAsync(
                () => pausedDirectFetchCancellationSource.GetValue(consumer) is not null,
                CancellationToken.None);

            consumer.Resume(partition);

            ConsumeResult<string, string>? resumed = await consume;
            await Assert.That(resumed).IsNotNull();
            await Assert.That(resumed!.Value.Topic).IsEqualTo(partition.Topic);
            await Assert.That(resumed.Value.Partition).IsEqualTo(partition.Partition);
            await Assert.That(resumed.Value.Offset).IsEqualTo(10);
            await Assert.That(pausedDirectFetchCancellationSource.GetValue(consumer)).IsNull();
        }
        finally
        {
            cancellationSource.Cancel();
            Task consumeCleanup = consume;
            await consumeCleanup.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    public async Task ConsumeOneAsync_PauseDuringDeserialization_ReplaysSuppressedRecordAfterResume()
    {
        var pausedPartition = new TopicPartition(PrefetchedTopic, 0);
        var activePartition = new TopicPartition(PrefetchedTopic, 1);
        KafkaConsumer<string, string>? consumer = null;
        var deserializer = new CallbackOnceDeserializer(() => consumer!.Pause(pausedPartition));
        KafkaConsumer<string, string> createdConsumer = CreatePrefetchedConsumer(
            deserializer,
            CreatePendingFetch(pausedPartition, 10, 1),
            CreatePendingFetch(activePartition, 20, 1));
        consumer = createdConsumer;
        await using KafkaConsumer<string, string> ownedConsumer = createdConsumer;

        ConsumeResult<string, string>? active = await createdConsumer.ConsumeOneAsync(Timeout.InfiniteTimeSpan);
        await Assert.That(active).IsNotNull();
        await Assert.That(active!.Value.Topic).IsEqualTo(activePartition.Topic);
        await Assert.That(active.Value.Partition).IsEqualTo(activePartition.Partition);

        createdConsumer.Resume(pausedPartition);

        ConsumeResult<string, string>? resumed = await createdConsumer.ConsumeOneAsync(Timeout.InfiniteTimeSpan);
        await Assert.That(resumed).IsNotNull();
        await Assert.That(resumed!.Value.Topic).IsEqualTo(pausedPartition.Topic);
        await Assert.That(resumed.Value.Partition).IsEqualTo(pausedPartition.Partition);
        await Assert.That(resumed.Value.Offset).IsEqualTo(10);
    }

    [Test]
    public async Task ConsumeOneBuffered_PausedHeadContinuesToActiveFetchSynchronously()
    {
        var pausedPartition = new TopicPartition(PrefetchedTopic, 0);
        var activePartition = new TopicPartition(PrefetchedTopic, 1);
        KafkaConsumer<string, string>? consumer = null;
        var deserializer = new CallbackOnceDeserializer(() => consumer!.Pause(pausedPartition));
        KafkaConsumer<string, string> createdConsumer = CreatePrefetchedConsumer(
            deserializer,
            CreatePendingFetch(pausedPartition, 10, 1),
            CreatePendingFetch(activePartition, 20, 1));
        consumer = createdConsumer;
        await using KafkaConsumer<string, string> ownedConsumer = createdConsumer;

        bool consumed = TryConsumeOneFromPendingFetches(createdConsumer, out ConsumeResult<string, string> result);

        await Assert.That(consumed).IsTrue();
        await Assert.That(result.Partition).IsEqualTo(activePartition.Partition);
        await Assert.That(result.Offset).IsEqualTo(20L);
    }

    [Test]
    public async Task ConsumeOneAsync_PauseOtherPartitionDuringDeserialization_SuppressesItsNextRecord()
    {
        var firstActivePartition = new TopicPartition(PrefetchedTopic, 0);
        var pausedPartition = new TopicPartition(PrefetchedTopic, 1);
        var secondActivePartition = new TopicPartition(PrefetchedTopic, 2);
        KafkaConsumer<string, string>? consumer = null;
        var deserializer = new CallbackOnceDeserializer(() => consumer!.Pause(pausedPartition));
        KafkaConsumer<string, string> createdConsumer = CreatePrefetchedConsumer(
            deserializer,
            CreatePendingFetch(firstActivePartition, 10, 1),
            CreatePendingFetch(pausedPartition, 20, 1),
            CreatePendingFetch(secondActivePartition, 30, 1));
        consumer = createdConsumer;
        await using KafkaConsumer<string, string> ownedConsumer = createdConsumer;

        ConsumeResult<string, string>? first = await createdConsumer.ConsumeOneAsync(Timeout.InfiniteTimeSpan);
        await Assert.That(first).IsNotNull();
        await Assert.That(first!.Value.Partition).IsEqualTo(firstActivePartition.Partition);

        ConsumeResult<string, string>? second = await createdConsumer.ConsumeOneAsync(Timeout.InfiniteTimeSpan);
        await Assert.That(second).IsNotNull();
        await Assert.That(second!.Value.Partition).IsEqualTo(secondActivePartition.Partition);

        createdConsumer.Resume(pausedPartition);

        ConsumeResult<string, string>? resumed = await createdConsumer.ConsumeOneAsync(Timeout.InfiniteTimeSpan);
        await Assert.That(resumed).IsNotNull();
        await Assert.That(resumed!.Value.Partition).IsEqualTo(pausedPartition.Partition);
        await Assert.That(resumed.Value.Offset).IsEqualTo(20);
    }

    [Test]
    public async Task ConsumeOneAsync_PauseDuringAsyncDeserialization_ReplaysSuppressedRecordAfterResume()
    {
        var pausedPartition = new TopicPartition(PrefetchedTopic, 0);
        var activePartition = new TopicPartition(PrefetchedTopic, 1);
        KafkaConsumer<string, string>? consumer = null;
        var deserializer = new AsyncCallbackOnceDeserializer(() => consumer!.Pause(pausedPartition));
        KafkaConsumer<string, string> createdConsumer = CreatePrefetchedConsumer(
            deserializer,
            CreatePendingFetch(pausedPartition, 10, 1),
            CreatePendingFetch(activePartition, 20, 1));
        consumer = createdConsumer;
        await using KafkaConsumer<string, string> ownedConsumer = createdConsumer;

        ConsumeResult<string, string>? active = await createdConsumer.ConsumeOneAsync(Timeout.InfiniteTimeSpan);
        await Assert.That(active).IsNotNull();
        await Assert.That(active!.Value.Topic).IsEqualTo(activePartition.Topic);
        await Assert.That(active.Value.Partition).IsEqualTo(activePartition.Partition);

        createdConsumer.Resume(pausedPartition);

        ConsumeResult<string, string>? resumed = await createdConsumer.ConsumeOneAsync(Timeout.InfiniteTimeSpan);
        await Assert.That(resumed).IsNotNull();
        await Assert.That(resumed!.Value.Topic).IsEqualTo(pausedPartition.Topic);
        await Assert.That(resumed.Value.Partition).IsEqualTo(pausedPartition.Partition);
        await Assert.That(resumed.Value.Offset).IsEqualTo(10);
    }

    [Test]
    public async Task ConsumeOneBuffered_PausedHeadContinuesToActiveFetchWithAsyncDeserializer()
    {
        var pausedPartition = new TopicPartition(PrefetchedTopic, 0);
        var activePartition = new TopicPartition(PrefetchedTopic, 1);
        KafkaConsumer<string, string>? consumer = null;
        var deserializer = new AsyncCallbackOnceDeserializer(() => consumer!.Pause(pausedPartition));
        KafkaConsumer<string, string> createdConsumer = CreatePrefetchedConsumer(
            deserializer,
            CreatePendingFetch(pausedPartition, 10, 1),
            CreatePendingFetch(activePartition, 20, 1));
        consumer = createdConsumer;
        await using KafkaConsumer<string, string> ownedConsumer = createdConsumer;

        ConsumeResult<string, string>? result = await ConsumeOneFromPendingFetchesAsync(createdConsumer);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Partition).IsEqualTo(activePartition.Partition);
        await Assert.That(result.Value.Offset).IsEqualTo(20L);
    }

    [Test]
    public async Task ConsumeAsync_ResumeBeforePrefetchWaitRegistration_WakesRetainedRecord(
        CancellationToken cancellationToken)
    {
        var partition = new TopicPartition(PrefetchedTopic, 0);
        var waitEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseWait = new ManualResetEventSlim();
        var prefetchBuffer = new MpscFetchBuffer(
            4,
            afterProducerWaiterCountIncrementedForTesting: null,
            beforeConsumerWaitSpinForTesting: () =>
            {
                waitEntered.TrySetResult();
                releaseWait.Wait(cancellationToken);
            });
        PendingFetchData retained = CreatePendingFetch(partition, 10, 1);
        var consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                QueuedMinMessages = 2
            },
            Serializers.String,
            Serializers.String);
        consumer.Assign(partition);
        GetField("_initialized").SetValue(consumer, true);
        var fetchPositions = (ConcurrentDictionary<TopicPartition, long>)GetField("_fetchPositions").GetValue(consumer)!;
        fetchPositions[partition] = 0;
        var pendingFetches = (Queue<PendingFetchData>)GetField("_pendingFetches").GetValue(consumer)!;
        pendingFetches.Enqueue(retained);
        GetField("_pendingFetchDepth").SetValue(consumer, 1);
        consumer.Pause(partition);
        GetField("_prefetchTask").SetValue(consumer, Task.CompletedTask);
        FieldInfo prefetchBufferField = GetField("_prefetchBuffer");
        var originalPrefetchBuffer = (MpscFetchBuffer)prefetchBufferField.GetValue(consumer)!;
        prefetchBufferField.SetValue(consumer, prefetchBuffer);
        originalPrefetchBuffer.Dispose();

        using var consumeCancellation = new CancellationTokenSource();
        await using KafkaConsumer<string, string> ownedConsumer = consumer;
        IAsyncEnumerator<ConsumeResult<string, string>>? records = null;
        Task<bool>? moveNext = null;
        bool testCompleted = false;

        try
        {
            records = consumer.ConsumeAsync(consumeCancellation.Token)
                .GetAsyncEnumerator(CancellationToken.None);
            moveNext = StartDedicatedMoveNext(records);
            await waitEntered.Task.WaitAsync(cancellationToken);
            consumer.Resume(partition);
            releaseWait.Set();

            await Assert.That(await moveNext.WaitAsync(cancellationToken)).IsTrue();
            await Assert.That(records.Current.Topic).IsEqualTo(partition.Topic);
            await Assert.That(records.Current.Partition).IsEqualTo(partition.Partition);
            await Assert.That(records.Current.Offset).IsEqualTo(10);
            testCompleted = true;
        }
        finally
        {
            releaseWait.Set();
            consumeCancellation.Cancel();
            await CompleteAndDisposeMoveNextAsync(records, moveNext, testCompleted);
        }
    }

    [Test]
    public async Task RebalanceDrain_RoutesRetainedPausedFetchToPausedQueue()
    {
        var pausedPartition = new TopicPartition(PrefetchedTopic, 0);
        var revokedPartition = new TopicPartition(PrefetchedTopic, 1);
        await using KafkaConsumer<string, string> consumer = CreatePrefetchedConsumer();
        consumer.Assign(pausedPartition, revokedPartition);
        consumer.Pause(pausedPartition);
        var prefetchBuffer = (MpscFetchBuffer)GetField("_prefetchBuffer").GetValue(consumer)!;
        PendingFetchData retained = CreatePendingFetch(pausedPartition, 10, 1);
        PendingFetchData revoked = CreatePendingFetch(revokedPartition, 20, 1);
        await Assert.That(prefetchBuffer.TryWrite(retained)).IsTrue();
        await Assert.That(prefetchBuffer.TryWrite(revoked)).IsTrue();
        GetField("_prefetchedBytes").SetValue(
            consumer,
            KafkaConsumer<string, string>.EstimatePendingFetchBytes(retained)
            + KafkaConsumer<string, string>.EstimatePendingFetchBytes(revoked));
        MethodInfo drain = typeof(KafkaConsumer<string, string>).GetMethod(
            "DrainPrefetchBufferForPartitions",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("DrainPrefetchBufferForPartitions method not found");

        drain.Invoke(consumer, [new HashSet<TopicPartition> { revokedPartition }]);

        var active = (Queue<PendingFetchData>)GetField("_pendingFetches").GetValue(consumer)!;
        var paused = (Queue<PendingFetchData>)GetField("_pausedPendingFetches").GetValue(consumer)!;
        await Assert.That(active).IsEmpty();
        await Assert.That(paused.Count).IsEqualTo(1);
        await Assert.That(paused.Peek().TopicPartition).IsEqualTo(pausedPartition);
        await Assert.That((int)GetField("_pendingFetchDepth").GetValue(consumer)!).IsEqualTo(1);
    }

    [Test]
    public async Task ConsumeAsync_RevocationDuringPrefetchWait_SuppressesRevokedPartition(
        CancellationToken cancellationToken)
    {
        var revokedPartition = new TopicPartition(PrefetchedTopic, 0);
        var activePartition = new TopicPartition(PrefetchedTopic, 1);
        var waitEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseWait = new ManualResetEventSlim();
        var prefetchBuffer = new MpscFetchBuffer(
            4,
            afterProducerWaiterCountIncrementedForTesting: null,
            beforeConsumerWaitSpinForTesting: () =>
            {
                waitEntered.TrySetResult();
                releaseWait.Wait(cancellationToken);
            });
        var consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                QueuedMinMessages = 2
            },
            Serializers.String,
            Serializers.String);
        consumer.Assign([revokedPartition, activePartition]);
        GetField("_initialized").SetValue(consumer, true);
        GetField("_prefetchTask").SetValue(consumer, Task.CompletedTask);
        var fetchPositions = (ConcurrentDictionary<TopicPartition, long>)GetField("_fetchPositions").GetValue(consumer)!;
        fetchPositions[revokedPartition] = 0;
        fetchPositions[activePartition] = 0;
        FieldInfo prefetchBufferField = GetField("_prefetchBuffer");
        var originalPrefetchBuffer = (MpscFetchBuffer)prefetchBufferField.GetValue(consumer)!;
        prefetchBufferField.SetValue(consumer, prefetchBuffer);
        originalPrefetchBuffer.Dispose();

        using var consumeCancellation = new CancellationTokenSource();
        await using KafkaConsumer<string, string> ownedConsumer = consumer;
        IAsyncEnumerator<ConsumeResult<string, string>>? records = null;
        Task<bool>? moveNext = null;
        bool testCompleted = false;

        try
        {
            records = consumer.ConsumeAsync(consumeCancellation.Token)
                .GetAsyncEnumerator(CancellationToken.None);
            moveNext = StartDedicatedMoveNext(records);
            MethodInfo stagePendingClear = typeof(KafkaConsumer<string, string>).GetMethod(
                "StagePendingFetchClear",
                BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("StagePendingFetchClear method not found");

            await waitEntered.Task.WaitAsync(cancellationToken);
            stagePendingClear.Invoke(consumer, [revokedPartition]);
            await Assert.That(prefetchBuffer.TryWrite(CreatePendingFetch(revokedPartition, 10, 1))).IsTrue();
            await Assert.That(prefetchBuffer.TryWrite(CreatePendingFetch(activePartition, 20, 1))).IsTrue();
            releaseWait.Set();

            await Assert.That(await moveNext.WaitAsync(cancellationToken)).IsTrue();
            await Assert.That(records.Current.Topic).IsEqualTo(activePartition.Topic);
            await Assert.That(records.Current.Partition).IsEqualTo(activePartition.Partition);
            await Assert.That(records.Current.Offset).IsEqualTo(20);
            testCompleted = true;
        }
        finally
        {
            releaseWait.Set();
            consumeCancellation.Cancel();
            await CompleteAndDisposeMoveNextAsync(records, moveNext, testCompleted);
        }
    }

    [Test]
    public async Task ConsumeBatchAsync_PausedPrefetchedPartition_PreservesRecordsAndAllowsOtherPartition()
    {
        var pausedPartition = new TopicPartition(PrefetchedTopic, 0);
        var activePartition = new TopicPartition(PrefetchedTopic, 1);
        await using KafkaConsumer<string, string> consumer = CreatePrefetchedConsumer(
            CreatePendingFetch(pausedPartition, 10, 2),
            CreatePendingFetch(activePartition, 20, 1),
            CreatePendingFetch(pausedPartition, 12, 1));

        consumer.Pause(pausedPartition);
        await using IAsyncEnumerator<ConsumeBatch<string, string>> batches = consumer.ConsumeBatchAsync().GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(batches.Current.TopicPartition).IsEqualTo(activePartition);
        _ = batches.Current.ToArray();

        consumer.Resume(pausedPartition);

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(batches.Current.TopicPartition).IsEqualTo(pausedPartition);
        long[] resumedOffsets = batches.Current.Select(static record => record.Offset).ToArray();
        await Assert.That(resumedOffsets.Length).IsEqualTo(2);
        await Assert.That(resumedOffsets[0]).IsEqualTo(10);
        await Assert.That(resumedOffsets[1]).IsEqualTo(11);
        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(batches.Current.Single().Offset).IsEqualTo(12);
    }

    [Test]
    public async Task ConsumeBatchAsync_PauseDuringDeserialization_ReplaysSuppressedRecordAfterResume()
    {
        var pausedPartition = new TopicPartition(PrefetchedTopic, 0);
        var activePartition = new TopicPartition(PrefetchedTopic, 1);
        KafkaConsumer<string, string>? consumer = null;
        var deserializer = new CallbackOnceDeserializer(() => consumer!.Pause(pausedPartition));
        KafkaConsumer<string, string> createdConsumer = CreatePrefetchedConsumer(
            deserializer,
            CreatePendingFetch(pausedPartition, 10, 1),
            CreatePendingFetch(activePartition, 20, 1));
        consumer = createdConsumer;
        await using KafkaConsumer<string, string> ownedConsumer = createdConsumer;
        await using IAsyncEnumerator<ConsumeBatch<string, string>> batches = createdConsumer.ConsumeBatchAsync().GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        ConsumeBatch<string, string>.Enumerator interrupted = batches.Current.GetEnumerator();
        await Assert.That(interrupted.MoveNext()).IsFalse();
        createdConsumer.Resume(pausedPartition);
        await Assert.That(interrupted.MoveNext()).IsFalse();
        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(batches.Current.Partition).IsEqualTo(pausedPartition.Partition);
        await Assert.That(batches.Current.Single().Offset).IsEqualTo(10);

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(batches.Current.Partition).IsEqualTo(activePartition.Partition);
        _ = batches.Current.ToArray();
    }

    [Test]
    public async Task ConsumeBatchAsync_PauseAfterFinalRecord_SkipsExhaustedBatchAfterResume()
    {
        var pausedPartition = new TopicPartition(PrefetchedTopic, 0);
        var activePartition = new TopicPartition(PrefetchedTopic, 1);
        await using KafkaConsumer<string, string> consumer = CreatePrefetchedConsumer(
            CreatePendingFetch(pausedPartition, 10, 1),
            CreatePendingFetch(activePartition, 20, 1));
        await using IAsyncEnumerator<ConsumeBatch<string, string>> batches = consumer.ConsumeBatchAsync().GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        using (ConsumeBatch<string, string>.Enumerator records = batches.Current.GetEnumerator())
        {
            await Assert.That(records.MoveNext()).IsTrue();
            consumer.Pause(pausedPartition);
            await Assert.That(records.MoveNext()).IsFalse();
        }

        consumer.Resume(pausedPartition);

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(batches.Current.TopicPartition).IsEqualTo(activePartition);
        await Assert.That(batches.Current.Single().Offset).IsEqualTo(20);
    }

    [Test]
    public async Task ConsumeBatchAsync_ControlChangeAfterPausedFinalRecord_RetainsExhaustionProbe()
    {
        var pausedPartition = new TopicPartition(PrefetchedTopic, 0);
        var activePartition = new TopicPartition(PrefetchedTopic, 1);
        await using KafkaConsumer<string, string> consumer = CreatePrefetchedConsumer(
            CreatePendingFetch(pausedPartition, 10, 1),
            CreatePendingFetch(activePartition, 20, 1));
        await using IAsyncEnumerator<ConsumeBatch<string, string>> batches = consumer.ConsumeBatchAsync().GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        using (ConsumeBatch<string, string>.Enumerator records = batches.Current.GetEnumerator())
        {
            await Assert.That(records.MoveNext()).IsTrue();
            consumer.Pause(pausedPartition);
            await Assert.That(records.MoveNext()).IsFalse();
        }

        consumer.Seek(new TopicPartitionOffset(PrefetchedTopic, 2, 100));
        consumer.Resume(pausedPartition);

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(batches.Current.TopicPartition).IsEqualTo(activePartition);
        await Assert.That(batches.Current.Single().Offset).IsEqualTo(20);
    }

    [Test]
    public async Task ConsumeBatchAsync_SeekAfterPausedFinalRecord_DoesNotProbeDisposedFetch()
    {
        var partition = new TopicPartition(PrefetchedTopic, 0);
        await using KafkaConsumer<string, string> consumer = CreatePrefetchedConsumer(CreatePendingFetch(partition, 10, 1));
        IAsyncEnumerator<ConsumeBatch<string, string>> batches = consumer.ConsumeBatchAsync().GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        using (ConsumeBatch<string, string>.Enumerator records = batches.Current.GetEnumerator())
        {
            await Assert.That(records.MoveNext()).IsTrue();
            consumer.Pause(partition);
            await Assert.That(records.MoveNext()).IsFalse();
        }

        consumer.Seek(new TopicPartitionOffset(partition.Topic, partition.Partition, 100));
        await batches.DisposeAsync();
    }

    [Test]
    public async Task ConsumeRawBatchAsync_PausedPrefetchedPartition_PreservesRecordsAndAllowsOtherPartition()
    {
        var pausedPartition = new TopicPartition(PrefetchedTopic, 0);
        var activePartition = new TopicPartition(PrefetchedTopic, 1);
        await using KafkaConsumer<string, string> consumer = CreatePrefetchedConsumer(
            CreatePendingFetch(pausedPartition, 10, 2),
            CreatePendingFetch(activePartition, 20, 1),
            CreatePendingFetch(pausedPartition, 12, 1));

        consumer.Pause(pausedPartition);
        await using IAsyncEnumerator<ConsumeRawBatch> batches = consumer.ConsumeRawBatchAsync().GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(batches.Current.TopicPartition).IsEqualTo(activePartition);
        _ = batches.Current.ToArray();

        consumer.Resume(pausedPartition);

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(batches.Current.TopicPartition).IsEqualTo(pausedPartition);
        long[] resumedOffsets = batches.Current.Select(static record => record.Offset).ToArray();
        await Assert.That(resumedOffsets.Length).IsEqualTo(2);
        await Assert.That(resumedOffsets[0]).IsEqualTo(10);
        await Assert.That(resumedOffsets[1]).IsEqualTo(11);
        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(batches.Current.Single().Offset).IsEqualTo(12);
    }

    [Test]
    public async Task ConsumeRawBatchAsync_PauseAfterFinalRecord_SkipsExhaustedBatchAfterResume()
    {
        var pausedPartition = new TopicPartition(PrefetchedTopic, 0);
        var activePartition = new TopicPartition(PrefetchedTopic, 1);
        await using KafkaConsumer<string, string> consumer = CreatePrefetchedConsumer(
            CreatePendingFetch(pausedPartition, 10, 1),
            CreatePendingFetch(activePartition, 20, 1));
        await using IAsyncEnumerator<ConsumeRawBatch> batches = consumer.ConsumeRawBatchAsync().GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        using (ConsumeRawBatch.Enumerator records = batches.Current.GetEnumerator())
        {
            await Assert.That(records.MoveNext()).IsTrue();
            consumer.Pause(pausedPartition);
            await Assert.That(records.MoveNext()).IsFalse();
        }

        consumer.Resume(pausedPartition);

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(batches.Current.TopicPartition).IsEqualTo(activePartition);
        await Assert.That(batches.Current.Single().Offset).IsEqualTo(20);
    }

    [Test]
    public async Task ConsumeRawBatchAsync_ControlChangeAfterPausedFinalRecord_RetainsExhaustionProbe()
    {
        var pausedPartition = new TopicPartition(PrefetchedTopic, 0);
        var activePartition = new TopicPartition(PrefetchedTopic, 1);
        await using KafkaConsumer<string, string> consumer = CreatePrefetchedConsumer(
            CreatePendingFetch(pausedPartition, 10, 1),
            CreatePendingFetch(activePartition, 20, 1));
        await using IAsyncEnumerator<ConsumeRawBatch> batches = consumer.ConsumeRawBatchAsync().GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        using (ConsumeRawBatch.Enumerator records = batches.Current.GetEnumerator())
        {
            await Assert.That(records.MoveNext()).IsTrue();
            consumer.Pause(pausedPartition);
            await Assert.That(records.MoveNext()).IsFalse();
        }

        consumer.Seek(new TopicPartitionOffset(PrefetchedTopic, 2, 100));
        consumer.Resume(pausedPartition);

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        await Assert.That(batches.Current.TopicPartition).IsEqualTo(activePartition);
        await Assert.That(batches.Current.Single().Offset).IsEqualTo(20);
    }

    [Test]
    public async Task ConsumeRawBatchAsync_SeekAfterPausedFinalRecord_DoesNotProbeDisposedFetch()
    {
        var partition = new TopicPartition(PrefetchedTopic, 0);
        await using KafkaConsumer<string, string> consumer = CreatePrefetchedConsumer(CreatePendingFetch(partition, 10, 1));
        IAsyncEnumerator<ConsumeRawBatch> batches = consumer.ConsumeRawBatchAsync().GetAsyncEnumerator();

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        using (ConsumeRawBatch.Enumerator records = batches.Current.GetEnumerator())
        {
            await Assert.That(records.MoveNext()).IsTrue();
            consumer.Pause(partition);
            await Assert.That(records.MoveNext()).IsFalse();
        }

        consumer.Seek(new TopicPartitionOffset(partition.Topic, partition.Partition, 100));
        await batches.DisposeAsync();
    }

    private static KafkaConsumer<string, string> CreateConsumer(
        IConnectionPool pool,
        MetadataManager metadataManager)
    {
        return new(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                ClientId = "test-consumer",
                EnableFetchSessions = false
            },
            Serializers.String,
            Serializers.String,
            pool,
            metadataManager);
    }

    private static KafkaConsumer<string, string> CreatePrefetchedConsumer(params PendingFetchData[] fetches)
    {
        return CreatePrefetchedConsumer(Serializers.String, fetches);
    }

    private static KafkaConsumer<string, string> CreatePrefetchedConsumer(
        IDeserializer<string> valueDeserializer,
        params PendingFetchData[] fetches)
    {
        return CreatePrefetchedConsumer(valueDeserializer, null, fetches);
    }

    private static KafkaConsumer<string, string> CreatePrefetchedConsumer(
        IAsyncDeserializer<string> asyncValueDeserializer,
        params PendingFetchData[] fetches)
    {
        return CreatePrefetchedConsumer(Serializers.String, asyncValueDeserializer, fetches);
    }

    private static KafkaConsumer<string, string> CreatePrefetchedConsumer(
        IDeserializer<string> valueDeserializer,
        IAsyncDeserializer<string>? asyncValueDeserializer,
        params PendingFetchData[] fetches)
    {
        var consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                QueuedMinMessages = 1
            },
            Serializers.String,
            valueDeserializer,
            asyncValueDeserializer: asyncValueDeserializer);
        TopicPartition[] partitions = fetches
            .Select(static fetch => fetch.TopicPartition)
            .Distinct()
            .ToArray();
        consumer.Assign(partitions);

        GetField("_initialized").SetValue(consumer, true);
        var fetchPositions = (ConcurrentDictionary<TopicPartition, long>)GetField("_fetchPositions").GetValue(consumer)!;
        var pendingFetches = (Queue<PendingFetchData>)GetField("_pendingFetches").GetValue(consumer)!;

        foreach (TopicPartition partition in partitions)
        {
            fetchPositions[partition] = 0;
        }

        foreach (PendingFetchData fetch in fetches)
        {
            pendingFetches.Enqueue(fetch);
        }

        GetField("_pendingFetchDepth").SetValue(consumer, fetches.Length);

        return consumer;
    }

    private static PendingFetchData CreatePendingFetch(
        TopicPartition partition,
        long baseOffset,
        int recordCount)
    {
        var records = new Record[recordCount];
        for (int i = 0; i < records.Length; i++)
        {
            records[i] = new Record
            {
                OffsetDelta = i,
                Key = Encoding.UTF8.GetBytes($"key-{i}"),
                Value = Encoding.UTF8.GetBytes($"value-{i}"),
                IsKeyNull = false,
                IsValueNull = false
            };
        }

        return PendingFetchData.Create(partition.Topic, partition.Partition,
        [
            new RecordBatch
            {
                BaseOffset = baseOffset,
                BaseTimestamp = 1_700_000_000_000,
                Records = records
            }
        ]);
    }

    private static Task<bool> StartDedicatedMoveNext(
        IAsyncEnumerator<ConsumeResult<string, string>> records)
    {
        return Task.Factory.StartNew(
            static state => ((IAsyncEnumerator<ConsumeResult<string, string>>)state!).MoveNextAsync().AsTask(),
            records,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
    }

    private static async Task CompleteAndDisposeMoveNextAsync(
        IAsyncEnumerator<ConsumeResult<string, string>>? records,
        Task<bool>? moveNext,
        bool testCompleted)
    {
        if (moveNext is not null)
        {
            if (testCompleted)
            {
                await moveNext;
            }
            else
            {
                Task pendingMoveNext = moveNext;
                await pendingMoveNext.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        if (records is null)
        {
            return;
        }

        if (testCompleted)
        {
            await records.DisposeAsync();
        }
        else
        {
            await records.DisposeAsync()
                .AsTask()
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static FieldInfo GetField(string name)
    {
        return typeof(KafkaConsumer<string, string>).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException($"{name} field not found");
    }

    private static bool TryConsumeOneFromPendingFetches(
        KafkaConsumer<string, string> consumer,
        out ConsumeResult<string, string> result)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "TryConsumeOneFromPendingFetches",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("TryConsumeOneFromPendingFetches method not found");
        object?[] arguments = [null];
        bool consumed = (bool)method.Invoke(consumer, arguments)!;
        result = arguments[0] is ConsumeResult<string, string> consumeResult
            ? consumeResult
            : default;
        return consumed;
    }

    private static ValueTask<ConsumeResult<string, string>?> ConsumeOneFromPendingFetchesAsync(
        KafkaConsumer<string, string> consumer)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "ConsumeOneFromPendingFetchesAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("ConsumeOneFromPendingFetchesAsync method not found");
        return (ValueTask<ConsumeResult<string, string>?>)method.Invoke(
            consumer,
            [null, CancellationToken.None])!;
    }

    private static MetadataManager CreateMetadataManager(IConnectionPool pool)
    {
        return CreateMetadataManager(
            pool,
            new PartitionMetadataSeed("topic-a", 0, 1),
            new PartitionMetadataSeed("topic-a", 1, 1));
    }

    private static MetadataManager CreateMetadataManager(
        IConnectionPool pool,
        params PartitionMetadataSeed[] partitions)
    {
        var metadataManager = new MetadataManager(pool, ["localhost:9092"]);
        metadataManager.SetApiVersion(ApiKey.Fetch, FetchRequest.LowestSupportedVersion, FetchRequest.HighestSupportedVersion);
        metadataManager.Metadata.Update(new MetadataResponse
        {
            ClusterId = "test-cluster",
            ControllerId = 1,
            Brokers = partitions
                .Select(static partition => partition.LeaderId)
                .Distinct()
                .Order()
                .Select(static brokerId => new BrokerMetadata
                {
                    NodeId = brokerId,
                    Host = $"broker-{brokerId}",
                    Port = 9090 + brokerId
                })
                .ToArray(),
            Topics = partitions
                .GroupBy(static partition => partition.Topic)
                .Select(static topic => new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = topic.Key,
                    Partitions = topic
                        .Select(static partition => new PartitionMetadata
                        {
                            ErrorCode = ErrorCode.None,
                            PartitionIndex = partition.Partition,
                            LeaderId = partition.LeaderId,
                            LeaderEpoch = 5,
                            ReplicaNodes = [partition.LeaderId],
                            IsrNodes = [partition.LeaderId]
                        })
                        .ToArray()
                })
                .ToArray()
        });

        return metadataManager;
    }

    private static void AddPreferredReadReplica(
        KafkaConsumer<string, string> consumer,
        TopicPartition partition,
        int replicaId)
    {
        object replicas = s_preferredReadReplicasField.GetValue(consumer)
            ?? throw new InvalidOperationException("_preferredReadReplicas was null");
        Type stateType = replicas.GetType().GetGenericArguments()[1];
        object? state = Activator.CreateInstance(
            stateType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [replicaId, DateTimeOffset.UtcNow, long.MaxValue],
            culture: null);

        MethodInfo tryAdd = replicas.GetType().GetMethod("TryAdd")
            ?? throw new InvalidOperationException("TryAdd method not found");
        tryAdd.Invoke(replicas, [partition, state]);
    }

    private static async ValueTask<Dictionary<int, List<TopicPartition>>> InvokeGroupPartitionsByBrokerAsync(
        KafkaConsumer<string, string> consumer)
    {
        object? result = s_groupPartitionsByBrokerMethod.Invoke(consumer, [CancellationToken.None]);
        if (result is not ValueTask<Dictionary<int, List<TopicPartition>>> valueTask)
        {
            throw new InvalidOperationException("GroupPartitionsByBrokerAsync returned unexpected type");
        }

        return await valueTask.ConfigureAwait(false);
    }

    private static List<FetchRequestTopic> InvokeBuildFetchRequestTopics(
        KafkaConsumer<string, string> consumer,
        List<TopicPartition> partitions)
    {
        return (List<FetchRequestTopic>)s_buildFetchRequestTopicsMethod.Invoke(
            consumer,
            [partitions, 0, partitions.Count, 1])!;
    }

    private static Dictionary<int, List<TopicPartition>>? GetCachedPartitionsByBroker(
        KafkaConsumer<string, string> consumer)
    {
        object? entry = s_cachedPartitionsByBrokerField.GetValue(consumer);
        if (entry is null)
        {
            return null;
        }

        PropertyInfo property = entry.GetType().GetProperty("PartitionsByBroker")
            ?? throw new InvalidOperationException("PartitionsByBroker property not found");
        return (Dictionary<int, List<TopicPartition>>)property.GetValue(entry)!;
    }

    private static int GetFetchRequestTemplateCacheCount(KafkaConsumer<string, string> consumer)
    {
        var cached = (System.Collections.ICollection)s_fetchRequestTemplateCacheField.GetValue(consumer)!;
        return cached.Count;
    }

    private readonly record struct PartitionMetadataSeed(string Topic, int Partition, int LeaderId);
}
