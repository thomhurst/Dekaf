using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dekaf.Streams.Internal.Runtime;

/// <summary>
/// One member of the streams group: it owns the tasks the coordinator assigns to it and runs them on a
/// single loop. Everything here except the group heartbeat runs on that loop, so tasks and stores need no locks.
/// </summary>
internal sealed partial class StreamThread
{
    private static readonly TimeSpan s_maxRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan s_repartitionPurgeInterval = TimeSpan.FromSeconds(30);
    private static readonly ListOffsetsOptions s_readCommitted = new() { IsolationLevel = IsolationLevel.ReadCommitted };

    // Kafka's default for delete.retention.ms.
    internal const long DefaultDeleteRetentionMs = 24 * 60 * 60 * 1000;

    private readonly Topology _topology;
    private readonly StreamsConfig _config;
    private readonly KafkaClient _client;
    private readonly int _index;
    private readonly ILogger _logger;
    private readonly bool _exactlyOnce;
    private readonly double _commitIntervalMs;
    private readonly StateDirectory? _stateDirectory;
    private readonly Dictionary<TaskId, ActiveTask> _tasks = [];
    private readonly Dictionary<TopicPartition, ActiveTask> _tasksByPartition = [];
    private readonly List<TopicPartitionOffset> _commitOffsets = [];

    private IStreamsGroupMember _member = null!;
    private IKafkaConsumer<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>> _consumer = null!;
    private SourceReader _reader = null!;
    private IKafkaConsumer<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>?> _restoreConsumer = null!;
    private IKafkaProducer<ReadOnlyMemory<byte>?, ReadOnlyMemory<byte>?> _producer = null!;
    private IAdminClient _admin = null!;
    private ProducerCollector _collector = null!;

    private ITransaction<ReadOnlyMemory<byte>?, ReadOnlyMemory<byte>?>? _transaction;
    private StreamsGroupMemberSnapshot? _seenSnapshot;
    private string _reportedTasks = "";
    private int _generation;
    private long _lastPurge;
    private bool _dirty;
    private long _lastCommit;
    private long _uncommittedSinceMs;
    private long _uncommittedRecords;
    private int _consecutiveFailures;
    private string _lastStatus = "";

    public StreamThread(Topology topology, StreamsConfig config, KafkaClient client, int index)
    {
        _topology = topology;
        _config = config;
        _client = client;
        _index = index;
        _exactlyOnce = config.Guarantee == ProcessingGuarantee.ExactlyOnce;
        _commitIntervalMs = config.CommitInterval.TotalMilliseconds;
        _logger = (ILogger?)config.LoggerFactory?.CreateLogger<StreamThread>() ?? NullLogger.Instance;
        _stateDirectory = config.StateDirectory is null
            ? null
            : new StateDirectory(config.StateDirectory, topology.ApplicationId);
    }

    private string ThreadName => $"{_topology.ApplicationId}-{_index}";

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        Exception? failure = null;
        try
        {
            await StartAsync(cancellationToken).ConfigureAwait(false);
            await LoopAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            failure = exception;
            LogThreadFailed(exception, ThreadName);
        }

        try
        {
            await StopAsync(clean: failure is null && !IsInterrupted()).ConfigureAwait(false);
        }
        catch (Exception cleanupFailure) when (failure is not null)
        {
            throw new AggregateException(failure, cleanupFailure);
        }

        if (failure is not null)
        {
            ExceptionDispatchInfo.Throw(failure);
        }
    }

    /// <summary>
    /// Whether the stop ended the processing of a record half way. Its output so far is in the open
    /// transaction, and a commit would keep it although the record is processed again after a restart.
    /// </summary>
    private bool IsInterrupted()
    {
        foreach (ActiveTask task in _tasks.Values)
        {
            if (task.Task.IsInterrupted)
            {
                return true;
            }
        }

        return false;
    }

    private async ValueTask StartAsync(CancellationToken cancellationToken)
    {
        IsolationLevel isolation = _exactlyOnce ? IsolationLevel.ReadCommitted : IsolationLevel.ReadUncommitted;
        _consumer = await _client.CreateConsumer<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>>()
            .WithClientId($"{ThreadName}-consumer")
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithIsolationLevel(isolation)
            // Retention can delete the next record before it is read. The records after it are still input.
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithKeyDeserializer(Serializers.RawBytes)
            .WithValueDeserializer(Serializers.RawBytes)
            .BuildAsync(cancellationToken)
            .ConfigureAwait(false);

        _reader = new SourceReader(_consumer);

        // Changelogs are read back only up to what was committed, whichever guarantee wrote them.
        _restoreConsumer = await _client.CreateConsumer<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>?>()
            .WithClientId($"{ThreadName}-restore-consumer")
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithKeyDeserializer(Serializers.RawBytes)
            .WithValueDeserializer(NullableBytesSerde.Instance)
            .BuildAsync(cancellationToken)
            .ConfigureAwait(false);

        ProducerBuilder<ReadOnlyMemory<byte>?, ReadOnlyMemory<byte>?> producer = _client.CreateProducer<ReadOnlyMemory<byte>?, ReadOnlyMemory<byte>?>()
            .WithClientId($"{ThreadName}-producer")
            .WithKeySerializer(NullableBytesSerde.Instance)
            .WithValueSerializer(NullableBytesSerde.Instance);
        producer.HashEmptyKeysForTopic = _topology.IsRepartitionTopic;
        if (_exactlyOnce)
        {
            // The id only has to be unique: a zombie is fenced by its member epoch when it commits offsets,
            // not by the transactional id.
            producer = producer
                .WithTransactionalId($"{_topology.ApplicationId}-{_config.ProcessId}-{_index}")
                .WithTransactionTimeout(_config.TransactionTimeout)
                .WithInlineTransactionCompletions(false);
        }

        _producer = await producer.BuildAsync(cancellationToken).ConfigureAwait(false);
        if (_exactlyOnce)
        {
            await _producer.InitTransactionsAsync(cancellationToken).ConfigureAwait(false);
        }

        _collector = new ProducerCollector(_producer);
        _admin = _client.CreateAdminClient().Build();

        _member = _client.CreateStreamsGroupMember(new StreamsGroupMemberOptions
        {
            GroupId = _topology.ApplicationId,
            InstanceId = _config.InstanceId is null ? null : $"{_config.InstanceId}-{_index}",
            RebalanceTimeout = _config.RebalanceTimeout
        });
        await _member.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await JoinAsync(cancellationToken).ConfigureAwait(false);
        _lastCommit = Stopwatch.GetTimestamp();
        _lastPurge = _lastCommit;
    }

    private async ValueTask JoinAsync(CancellationToken cancellationToken)
    {
        try
        {
            await JoinAsync(_topology.ToStreamsGroupTopology(), cancellationToken).ConfigureAwait(false);
        }
        catch (GroupException exception) when (exception.ErrorCode == ErrorCode.InvalidRequest)
        {
            // What a coordinator answers when the group already runs a different topology.
            if (!await TryJoinEarlierGroupAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new StreamsException(
                    $"The coordinator rejected the topology of application '{_topology.ApplicationId}': {exception.Message} " +
                    "Kafka does not support changing the topology of an existing streams group. Use a new application id, " +
                    "or stop every instance and delete the group and its internal topics first.",
                    exception);
            }
        }

        _reportedTasks = "";
        _generation = _member.Snapshot.MembershipGeneration;
        LogJoined(ThreadName, _member.Snapshot.MemberId, _member.Snapshot.MemberEpoch);
    }

    private async ValueTask JoinAsync(StreamsGroupTopology topology, CancellationToken cancellationToken)
    {
        var initialState = new StreamsGroupMemberUpdate
        {
            Topology = topology,
            ActiveTasks = [],
            StandbyTasks = [],
            WarmupTasks = [],
            ProcessId = _config.ProcessId,
            ClientTags = []
        };

        while (true)
        {
            try
            {
                await _member.JoinAsync(initialState, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (GroupException exception) when (exception.ErrorCode == ErrorCode.UnreleasedInstanceId)
            {
                // After a crash the coordinator keeps the id until the session times out, which by default takes
                // longer than one join retries. The member backs off between attempts, so this does not spin.
                LogInstanceIdInUse(ThreadName, _member.InstanceId, _topology.ApplicationId);
            }
        }
    }

    /// <summary>
    /// Joins a group that an earlier version created with a retention on its window changelogs. The topic
    /// settings are part of the topology the group compares, so it accepts only the ones it was created with.
    /// </summary>
    private async ValueTask<bool> TryJoinEarlierGroupAsync(CancellationToken cancellationToken)
    {
        if (!_topology.HasWindowStores)
        {
            return false;
        }

        try
        {
            await JoinAsync(_topology.ToStreamsGroupTopology(earlierWindowChangelogs: true), cancellationToken).ConfigureAwait(false);
        }
        catch (GroupException exception) when (exception.ErrorCode == ErrorCode.InvalidRequest)
        {
            return false;
        }

        LogEarlierWindowChangelogs(ThreadName, _topology.ApplicationId);
        return true;
    }

    private async ValueTask LoopAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await TryReconcileAsync(cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            if (_tasks.Count == 0)
            {
                await Task.Delay(_config.PollInterval, cancellationToken).ConfigureAwait(false);
                continue;
            }

            Task<bool> read = _reader.ReadAsync(cancellationToken);
            if (!read.IsCompleted)
            {
                await Task.WhenAny(read, Task.Delay(_config.PollInterval, cancellationToken))
                    .ConfigureAwait(false);
            }

            if (read.IsCompleted)
            {
                // First, so that a failed read is reported once and not again while the thread stops.
                _reader.Take();
                bool hasBatch = await read.ConfigureAwait(false);
                if (!hasBatch)
                {
                    return;
                }

                await ProcessBatchAsync(_reader.Current, cancellationToken).ConfigureAwait(false);
            }

            if (_dirty && Stopwatch.GetElapsedTime(_lastCommit) >= _config.CommitInterval)
            {
                await CommitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async ValueTask ProcessBatchAsync(ConsumeRawBatch batch, CancellationToken cancellationToken)
    {
        // A batch fetched before its partition was revoked is left unread.
        if (!_tasksByPartition.TryGetValue(batch.TopicPartition, out ActiveTask? task))
        {
            return;
        }

        string topic = batch.Topic;
        int source = task.SourceIndex(topic);
        foreach (ConsumeRawRecord record in batch)
        {
            // The rest of the batch is not committed, so it is read again after a restart.
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            // After a reset the consumer can still hold records from before the position it was moved to.
            if (record.Offset < task.NextOffsets[source])
            {
                continue;
            }

            // Opened by the first record, so a batch with nothing to process leaves no transaction behind.
            if (_exactlyOnce && _transaction is null)
            {
                _transaction = _producer.BeginTransaction();
            }

            if (!_dirty)
            {
                _uncommittedSinceMs = Environment.TickCount64;
            }

            var raw = new RawRecord(
                record.Key,
                record.IsKeyNull,
                record.Value,
                record.IsValueNull,
                record.TimestampMs,
                record.Offset,
                RawRecord.CopyHeaders(record.Headers),
                record.Headers);
            task.Task.Process(topic, in raw);
            task.NextOffsets[source] = record.Offset + 1;
            task.Dirty = true;
            _dirty = true;
            _uncommittedRecords++;

            if (_collector.HasPending)
            {
                await _collector.DrainAsync().ConfigureAwait(false);
            }

            // Any record can be slow, and a transaction must not stay open past its timeout, so the time is
            // checked after each one. The tick count is coarse but cheap to read. It is measured from the first
            // uncommitted record, not the last commit: otherwise the first record after an idle period would
            // commit alone. A failed commit dropped the task this batch belongs to.
            if (Environment.TickCount64 - _uncommittedSinceMs >= _commitIntervalMs
                && !await CommitAsync(cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            // The new owner of a task waits until it is given up here, so a changed assignment is not left until
            // the end of the batch. If this batch's task was closed, even if it was then created again, the rest
            // is read again from the committed offset by whichever member owns the task.
            if (!ReferenceEquals(_member.Snapshot, _seenSnapshot)
                && (!await TryReconcileAsync(cancellationToken).ConfigureAwait(false)
                    || !_tasks.TryGetValue(task.Id, out ActiveTask? current)
                    || !ReferenceEquals(current, task)))
            {
                return;
            }
        }
    }

    /// <summary>
    /// Reconciles, and returns false when that failed in a way that can be retried; every task was then dropped.
    /// </summary>
    private async ValueTask<bool> TryReconcileAsync(CancellationToken cancellationToken)
    {
        try
        {
            await ReconcileAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (KafkaException exception) when (IsRecoverable(exception))
        {
            // A coordinator move, a broker restart or a lost membership: drop what we hold and converge again.
            LogReconcileFailed(exception, ThreadName);
            await AbortAndResetAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }
    }

    /// <summary>
    /// Moves the owned tasks to the assignment the coordinator last sent, then reports what is owned.
    /// A revoked task is committed and closed before it is given up; a new task is restored before it runs.
    /// </summary>
    private async ValueTask ReconcileAsync(CancellationToken cancellationToken)
    {
        StreamsGroupMemberSnapshot snapshot = _member.Snapshot;
        if (ReferenceEquals(snapshot, _seenSnapshot))
        {
            return;
        }

        if (!snapshot.IsJoined)
        {
            // Fenced or expired: the tasks belong to someone else now, so nothing may be committed for them.
            LogMembershipLost(ThreadName);
            await AbortAndResetAsync(cancellationToken).ConfigureAwait(false);
            await JoinAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (snapshot.MembershipGeneration != _generation)
        {
            // The member was fenced and rejoined on its own. Its old tasks may already run elsewhere, so
            // their uncommitted work is discarded; whatever is assigned now is built from committed state.
            if (_tasks.Count > 0 || _transaction is not null)
            {
                LogMembershipLost(ThreadName);
                await AbortAndResetAsync(cancellationToken).ConfigureAwait(false);
            }

            _generation = snapshot.MembershipGeneration;
            _reportedTasks = "";
        }

        ObserveStatus(snapshot.Status);

        var target = new HashSet<TaskId>();
        foreach (StreamsGroupTaskSet taskSet in snapshot.Assignment.ActiveTasks)
        {
            int subtopology = int.Parse(taskSet.SubtopologyId, System.Globalization.CultureInfo.InvariantCulture);
            foreach (int partition in taskSet.Partitions)
            {
                target.Add(new TaskId(subtopology, partition));
            }
        }

        List<TaskId>? revoked = null;
        foreach (TaskId owned in _tasks.Keys)
        {
            if (!target.Contains(owned))
            {
                (revoked ??= []).Add(owned);
            }
        }

        List<TaskId>? added = null;
        foreach (TaskId assigned in target)
        {
            if (!_tasks.ContainsKey(assigned))
            {
                (added ??= []).Add(assigned);
            }
        }

        if (revoked is not null || added is not null)
        {
            // Commit first: restoring new tasks can take longer than a transaction may stay open.
            if (!await CommitAsync(cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            if (revoked is not null)
            {
                await CloseTasksAsync(revoked, clean: true, cancellationToken).ConfigureAwait(false);
            }

            if (added is not null)
            {
                await AddTasksAsync(added, cancellationToken).ConfigureAwait(false);
            }
        }

        // Standby and warmup assignments are part of what is acknowledged, so a change in them is reported too.
        string owning = $"{DescribeOwnedTasks()} standby=[{Describe(snapshot.Assignment.StandbyTasks)}] warmup=[{Describe(snapshot.Assignment.WarmupTasks)}]";
        if (owning != _reportedTasks)
        {
            await _member.UpdateAsync(
                new StreamsGroupMemberUpdate
                {
                    ActiveTasks = OwnedTaskSets(),
                    // Standby and warmup tasks are acknowledged but not materialized: a task that moves
                    // here restores from its changelog.
                    StandbyTasks = snapshot.Assignment.StandbyTasks,
                    WarmupTasks = snapshot.Assignment.WarmupTasks
                },
                cancellationToken).ConfigureAwait(false);
            _reportedTasks = owning;
            LogAssignmentChanged(ThreadName, owning);
        }

        _seenSnapshot = snapshot;
    }

    internal void ObserveStatus(IReadOnlyList<StreamsGroupStatus> statuses)
    {
        string description = "";
        bool endsByItself = true;
        foreach (StreamsGroupStatus status in statuses)
        {
            switch (status.Code)
            {
                case StreamsGroupStatusCode.StaleTopology:
                    throw new StreamsException(
                        $"The topology of application '{_topology.ApplicationId}' differs from the one the group runs: " +
                        $"{status.StatusDetail.TrimEnd('.')}. Kafka does not support changing the topology of a running streams group; " +
                        "use a new application id, or stop every instance and delete the group first.");
                case StreamsGroupStatusCode.ShutdownApplication:
                    throw new StreamsException(
                        $"Another member requested shutdown of application '{_topology.ApplicationId}'.");
                default:
                    // Some details from the coordinator end with a period and some do not.
                    string separator = description.Length == 0 ? "" : " ";
                    description += $"{separator}{status.Code}: {status.StatusDetail.TrimEnd('.')}.";
                    endsByItself &= status.Code is StreamsGroupStatusCode.MissingInternalTopics or StreamsGroupStatusCode.AssignmentDelayed;
                    break;
            }
        }

        // The coordinator assigns nothing until these are resolved, so say why the instance is idle. Two are
        // normal at a start and end by themselves: the coordinator is creating the internal topics, or it waits
        // for more members before it assigns.
        if (description != _lastStatus)
        {
            _lastStatus = description;
            if (description.Length > 0)
            {
                if (endsByItself)
                {
                    LogGroupNotReady(ThreadName, description);
                }
                else
                {
                    LogGroupBlocked(ThreadName, description);
                }
            }
        }
    }

    private async ValueTask AddTasksAsync(List<TaskId> added, CancellationToken cancellationToken)
    {
        var directories = new List<TaskDirectory>(added.Count);
        var created = new List<ActiveTask>(added.Count);
        int opened = 0;
        try
        {
            var sources = new List<TopicPartition>();
            foreach (TaskId id in added)
            {
                SubtopologyDescription subtopology = _topology.Subtopologies[id.Subtopology];
                AddPartitions(sources, subtopology.SourceTopics, id.Partition);
                AddPartitions(sources, subtopology.RepartitionSourceTopics, id.Partition);
                if (_stateDirectory is not null)
                {
                    directories.Add(await _stateDirectory.OpenAsync(id, cancellationToken).ConfigureAwait(false));
                }
            }

            Dictionary<TopicPartition, (long Offset, bool HasCommitted)> committed = await FetchStartOffsetsAsync(sources, cancellationToken).ConfigureAwait(false);
            if (_stateDirectory is not null)
            {
                // Before the stores open their files.
                await DiscardOutdatedStateAsync(added, directories, committed, cancellationToken).ConfigureAwait(false);
            }

            for (int i = 0; i < added.Count; i++)
            {
                TaskId id = added[i];
                TaskDirectory? directory = _stateDirectory is null ? null : directories[i];
                opened = i + 1;
                var task = new StreamTask(
                    _topology, id.Subtopology, id.Partition, _collector, _config.StoreEngine, directory?.Path, cancellationToken);
                created.Add(new ActiveTask(id, task, directory));
            }

            await RestoreAsync(created, committed, cancellationToken).ConfigureAwait(false);

            var assignment = new List<TopicPartitionOffset>(sources.Count);
            foreach (ActiveTask task in created)
            {
                for (int i = 0; i < task.Sources.Length; i++)
                {
                    task.NextOffsets[i] = committed[task.Sources[i]].Offset;
                    assignment.Add(new TopicPartitionOffset(task.Sources[i].Topic, task.Sources[i].Partition, task.NextOffsets[i]));
                }
            }

            await _reader.AssignAsync(assignment).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // A created task closes its own directory.
            for (int i = created.Count; i < directories.Count; i++)
            {
                if (i < opened)
                {
                    // The task failed while it opened its stores.
                    directories[i].Close(offsets: null);
                    continue;
                }

                try
                {
                    directories[i].CloseUnopened();
                }
                catch (Exception checkpointFailure) when (checkpointFailure is IOException or UnauthorizedAccessException)
                {
                    LogCheckpointSkipped(checkpointFailure, ThreadName);
                }
            }

            CloseTasks(created, ends: null, exception);
            throw;
        }

        foreach (ActiveTask task in created)
        {
            _tasks.Add(task.Id, task);
            foreach (TopicPartition source in task.Sources)
            {
                _tasksByPartition.Add(source, task);
            }
        }

        StreamsMetrics.ActiveTasks.Add(created.Count);
    }

    private static void AddPartitions(List<TopicPartition> partitions, IReadOnlyList<string> topics, int partition)
    {
        foreach (string topic in topics)
        {
            partitions.Add(new TopicPartition(topic, partition));
        }
    }

    /// <summary>
    /// Deletes the local state of each store that cannot be brought up to date from its restore topic, so the
    /// store restores in full. The other stores of the task keep their state: the source topic of a table may
    /// no longer hold all of its rows. State is outdated when:
    /// <list type="bullet">
    /// <item>the restore topic was deleted and created again, as an application reset does with a changelog;</item>
    /// <item>the store is a table and the group has no committed offset, so its topic is processed from the start;</item>
    /// <item>the restore topic lost records after the checkpoint, which can include deletes;</item>
    /// <item>compaction may have removed a delete after the checkpoint.</item>
    /// </list>
    /// </summary>
    private async ValueTask DiscardOutdatedStateAsync(
        List<TaskId> ids,
        List<TaskDirectory> directories,
        Dictionary<TopicPartition, (long Offset, bool HasCommitted)> committed,
        CancellationToken cancellationToken)
    {
        var restored = new List<(int Index, string Store, TopicPartition Partition)>();
        var topics = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < ids.Count; i++)
        {
            foreach (GraphNode node in _topology.NodesBySubtopology[ids[i].Subtopology])
            {
                foreach (StoreInfo store in node.Stores)
                {
                    // A store without a changelog is a table, which restores from the topic its node reads.
                    var partition = new TopicPartition(store.ChangelogTopic ?? node.SourceTopic!, ids[i].Partition);
                    restored.Add((i, store.Name, partition));
                    topics.Add(partition.Topic);
                }
            }
        }

        if (restored.Count == 0)
        {
            return;
        }

        Dictionary<string, Guid> topicIds = await FetchTopicIdsAsync(topics, cancellationToken).ConfigureAwait(false);
        var resumed = new Dictionary<TopicPartition, (int Index, string Store)>();
        var specs = new List<TopicPartitionOffsetSpec>();
        foreach ((int index, string store, TopicPartition partition) in restored)
        {
            TaskDirectory directory = directories[index];
            long checkpoint = directory.CheckpointOf(partition.Topic);
            bool sameTopic = directory.SetTopicId(partition.Topic, topicIds[partition.Topic]);
            if (checkpoint < 0)
            {
                // An earlier start can have failed while it deleted this store's files.
                directory.Discard(store, partition.Topic);
            }
            else if (!sameTopic)
            {
                LogStateOfDeletedTopicDiscarded(ThreadName, store, ids[index], partition.Topic);
                directory.Discard(store, partition.Topic);
            }
            else if (committed.TryGetValue(partition, out (long Offset, bool HasCommitted) start) && !start.HasCommitted)
            {
                // A task that stopped before it read a record also has no committed offset. Its checkpoint is
                // the start of the topic and its table is empty, which is not worth a warning.
                if (checkpoint > start.Offset)
                {
                    LogUncommittedStateDiscarded(ThreadName, store, ids[index], partition.Topic, partition.Partition);
                }

                directory.Discard(store, partition.Topic);
            }
            else if (checkpoint < RestoreEndOf(partition, committed))
            {
                // A table that is already at the group's committed offset misses nothing: later records
                // are processed as input.
                resumed.Add(partition, (index, store));
                specs.Add(new TopicPartitionOffsetSpec { TopicPartition = partition, Spec = OffsetSpec.Earliest });
            }
        }

        if (specs.Count == 0)
        {
            return;
        }

        IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo> earliest = await _admin.ListOffsetsAsync(specs, null, cancellationToken).ConfigureAwait(false);
        foreach (KeyValuePair<TopicPartition, ListOffsetsResultInfo> entry in earliest)
        {
            (int index, string store) = resumed[entry.Key];
            long checkpoint = directories[index].CheckpointOf(entry.Key.Topic);
            if (checkpoint < entry.Value.Offset)
            {
                LogStateDiscarded(ThreadName, store, ids[index], checkpoint, entry.Key.Topic, entry.Key.Partition, entry.Value.Offset);
                directories[index].Discard(store, entry.Key.Topic);
                resumed.Remove(entry.Key);
            }
        }

        await DiscardStateThatMissesDeletesAsync(ids, directories, resumed, committed, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Compaction removes a delete without moving the start of the topic, but not before
    /// <c>delete.retention.ms</c> has passed. A checkpoint at least that old can have missed one.
    /// </summary>
    private async ValueTask DiscardStateThatMissesDeletesAsync(
        List<TaskId> ids,
        List<TaskDirectory> directories,
        Dictionary<TopicPartition, (int Index, string Store)> resumed,
        Dictionary<TopicPartition, (long Offset, bool HasCommitted)> committed,
        CancellationToken cancellationToken)
    {
        if (resumed.Count == 0)
        {
            return;
        }

        Dictionary<string, long> retentions = await FetchDeleteRetentionsAsync(resumed.Keys, cancellationToken).ConfigureAwait(false);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var outdated = new List<TopicPartition>();
        var changelogs = new List<TopicPartitionOffsetSpec>();
        foreach (KeyValuePair<TopicPartition, (int Index, string Store)> entry in resumed)
        {
            if (!retentions.TryGetValue(entry.Key.Topic, out long retention)
                || directories[entry.Value.Index].CheckpointAgeMs(now) < retention)
            {
                continue;
            }

            if (committed.ContainsKey(entry.Key))
            {
                // A table, whose checkpoint is behind the group's committed offset.
                outdated.Add(entry.Key);
            }
            else
            {
                changelogs.Add(new TopicPartitionOffsetSpec { TopicPartition = entry.Key, Spec = OffsetSpec.Latest });
            }
        }

        if (changelogs.Count > 0)
        {
            // Nothing is missed when nothing was written since, for example when the only instance was stopped.
            IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo> ends = await _admin.ListOffsetsAsync(changelogs, null, cancellationToken).ConfigureAwait(false);
            foreach (KeyValuePair<TopicPartition, ListOffsetsResultInfo> end in ends)
            {
                if (end.Value.Offset > directories[resumed[end.Key].Index].CheckpointOf(end.Key.Topic))
                {
                    outdated.Add(end.Key);
                }
            }
        }

        foreach (TopicPartition partition in outdated)
        {
            (int index, string store) = resumed[partition];
            LogOldStateDiscarded(ThreadName, store, ids[index], partition.Topic, partition.Partition, retentions[partition.Topic]);
            directories[index].Discard(store, partition.Topic);
        }
    }

    /// <summary>Returns how long each compacted topic keeps a delete. Other topics have no entry.</summary>
    private async ValueTask<Dictionary<string, long>> FetchDeleteRetentionsAsync(
        IEnumerable<TopicPartition> partitions,
        CancellationToken cancellationToken)
    {
        var topics = new HashSet<string>(StringComparer.Ordinal);
        foreach (TopicPartition partition in partitions)
        {
            topics.Add(partition.Topic);
        }

        var retentions = new Dictionary<string, long>(StringComparer.Ordinal);
        try
        {
            IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigEntry>> configs = await _admin.DescribeConfigsAsync(
                topics.Select(ConfigResource.Topic), cancellationToken: cancellationToken).ConfigureAwait(false);
            foreach (KeyValuePair<ConfigResource, IReadOnlyList<ConfigEntry>> entry in configs)
            {
                if (DeleteRetentionOf(entry.Value) is { } retention)
                {
                    retentions[entry.Key.Name] = retention;
                }
            }
        }
        catch (KafkaException exception) when (exception.ErrorCode is ErrorCode.TopicAuthorizationFailed or ErrorCode.ClusterAuthorizationFailed)
        {
            // Reading the configuration needs a permission that nothing else here needs.
            LogDeleteRetentionUnknown(exception, ThreadName, DefaultDeleteRetentionMs);
            foreach (string topic in topics)
            {
                retentions[topic] = DefaultDeleteRetentionMs;
            }
        }

        return retentions;
    }

    /// <summary>
    /// Returns <c>delete.retention.ms</c>, or null when the topic is not compacted: it then loses records only
    /// at its start.
    /// </summary>
    internal static long? DeleteRetentionOf(IReadOnlyList<ConfigEntry> configs)
    {
        bool compacted = false;
        long retention = DefaultDeleteRetentionMs;
        foreach (ConfigEntry config in configs)
        {
            if (config.Name == "cleanup.policy")
            {
                compacted = config.Value?.Contains("compact", StringComparison.Ordinal) == true;
            }
            else if (config.Name == "delete.retention.ms"
                     && long.TryParse(config.Value, NumberStyles.None, CultureInfo.InvariantCulture, out long value))
            {
                retention = value;
            }
        }

        return compacted ? retention : null;
    }

    /// <summary>Returns the id of each topic, which changes when a topic is deleted and created again.</summary>
    private async ValueTask<Dictionary<string, Guid>> FetchTopicIdsAsync(HashSet<string> topics, CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, TopicDescription> descriptions = await _admin.DescribeTopicsAsync(topics, cancellationToken).ConfigureAwait(false);
        var result = new Dictionary<string, Guid>(topics.Count, StringComparer.Ordinal);
        foreach (string topic in topics)
        {
            ErrorCode error = descriptions.TryGetValue(topic, out TopicDescription? description)
                ? description.ErrorCode
                : ErrorCode.UnknownTopicOrPartition;
            if (error == ErrorCode.None && description!.TopicId == Guid.Empty)
            {
                error = ErrorCode.UnknownTopicId;
            }

            if (error != ErrorCode.None)
            {
                // Without the id the state can neither be trusted nor discarded. A retriable error, such as a
                // new topic this broker does not know yet, is tried again by the next reconcile.
                throw new KafkaException(error, $"Fetching the id of topic '{topic}' failed: {error}.");
            }

            result.Add(topic, description!.TopicId);
        }

        return result;
    }

    /// <summary>
    /// Returns the offset a restore topic is read up to: the group's committed offset for a table's source
    /// topic, or -1 when it has none and nothing is restored. A changelog is read to its end.
    /// </summary>
    private static long RestoreEndOf(
        TopicPartition partition,
        Dictionary<TopicPartition, (long Offset, bool HasCommitted)> committed)
    {
        if (!committed.TryGetValue(partition, out (long Offset, bool HasCommitted) start))
        {
            return long.MaxValue;
        }

        return start.HasCommitted ? start.Offset : -1;
    }

    /// <summary>
    /// Returns where each source partition starts: the group's committed offset, or the start of the
    /// partition when the group has none. <c>HasCommitted</c> tells the two apart.
    /// </summary>
    private async ValueTask<Dictionary<TopicPartition, (long Offset, bool HasCommitted)>> FetchStartOffsetsAsync(
        List<TopicPartition> partitions,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<TopicPartition, (long, bool)>(partitions.Count);
        if (partitions.Count == 0)
        {
            return result;
        }

        var spec = new Dictionary<string, ListStreamsGroupOffsetsSpec>
        {
            [_topology.ApplicationId] = new() { TopicPartitions = partitions }
        };

        // RequireStable waits for offsets that a previous owner's transaction is still committing; reading
        // past them would process their input a second time.
        var options = new ListStreamsGroupOffsetsOptions { RequireStable = true };
        StreamsGroupOffsetsResult offsets;
        while (true)
        {
            offsets = (await _admin.ListStreamsGroupOffsetsAsync(spec, options, cancellationToken).ConfigureAwait(false))
                [_topology.ApplicationId];

            // A failed lookup must never read as "nothing committed": that would start the partition from
            // its beginning and process committed input again. The error can be on the group or on a partition.
            ErrorCode error = offsets.ErrorCode;
            foreach (StreamsGroupOffsetDescription description in offsets.Offsets.Values)
            {
                if (error == ErrorCode.None)
                {
                    error = description.ErrorCode;
                }
            }

            if (error == ErrorCode.None)
            {
                break;
            }

            if (!error.IsRetriable())
            {
                throw new KafkaException(error, $"Fetching the committed offsets of group '{_topology.ApplicationId}' failed: {error}.");
            }

            await Task.Delay(_config.PollInterval, cancellationToken).ConfigureAwait(false);
        }

        List<TopicPartitionOffsetSpec>? uncommitted = null;
        foreach (TopicPartition partition in partitions)
        {
            if (offsets.Offsets.TryGetValue(partition, out StreamsGroupOffsetDescription? description) && description.Offset >= 0)
            {
                result[partition] = (description.Offset, true);
            }
            else
            {
                (uncommitted ??= []).Add(new TopicPartitionOffsetSpec { TopicPartition = partition, Spec = OffsetSpec.Earliest });
            }
        }

        if (uncommitted is not null)
        {
            IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo> earliest = await _admin.ListOffsetsAsync(uncommitted, null, cancellationToken).ConfigureAwait(false);
            foreach (KeyValuePair<TopicPartition, ListOffsetsResultInfo> entry in earliest)
            {
                result[entry.Key] = (entry.Value.Offset, false);
            }
        }

        return result;
    }

    /// <summary>
    /// Rebuilds the stores of new tasks before they process anything. A changelog is read to its last
    /// committed record. A table's source topic is read up to the group's committed offset only: later
    /// records are still to be processed, which updates the store and forwards them.
    /// </summary>
    private async ValueTask RestoreAsync(
        List<ActiveTask> tasks,
        Dictionary<TopicPartition, (long Offset, bool HasCommitted)> committed,
        CancellationToken cancellationToken)
    {
        var plans = new Dictionary<TopicPartition, (ActiveTask Task, long End)>();
        var seeks = new List<TopicPartitionOffset>();
        var fromBeginning = new List<TopicPartition>();
        foreach (ActiveTask task in tasks)
        {
            foreach (string topic in task.Task.RestoreTopics)
            {
                var partition = new TopicPartition(topic, task.Id.Partition);
                long end = RestoreEndOf(partition, committed);
                long checkpoint = task.Directory?.CheckpointOf(topic) ?? -1;
                if (checkpoint >= end)
                {
                    continue;
                }

                plans.Add(partition, (task, end));
                if (checkpoint >= 0)
                {
                    seeks.Add(new TopicPartitionOffset(topic, task.Id.Partition, checkpoint));
                }
                else
                {
                    fromBeginning.Add(partition);
                }
            }
        }

        if (plans.Count == 0)
        {
            return;
        }

        long started = Stopwatch.GetTimestamp();
        await WaitForStableChangelogsAsync(plans, cancellationToken).ConfigureAwait(false);
        long restored = 0;
        _restoreConsumer.Partitions.Assign([.. plans.Keys]);
        try
        {
            foreach (TopicPartitionOffset seek in seeks)
            {
                _restoreConsumer.Positions.Seek(seek);
            }

            if (fromBeginning.Count > 0)
            {
                _restoreConsumer.Positions.SeekToBeginning([.. fromBeginning]);
            }

            await foreach (ConsumeResult<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>?> record in _restoreConsumer.ConsumeSnapshotAsync(cancellationToken).ConfigureAwait(false))
            {
                (ActiveTask Task, long End) plan = plans[new TopicPartition(record.Topic, record.Partition)];
                if (record.Offset >= plan.End || record.IsKeyNull)
                {
                    continue;
                }

                ReadOnlyMemory<byte>? value = record.Value;
                IReadOnlyList<Header> headers = record.Headers;
                var raw = new RawRecord(
                    record.Key,
                    keyIsNull: false,
                    value.GetValueOrDefault(),
                    value is null,
                    record.TimestampMs,
                    record.Offset,
                    headers.Count == 0 ? null : new Headers(headers));
                if (plan.Task.Task.Restore(record.Topic, in raw))
                {
                    restored++;
                }
            }
        }
        finally
        {
            _restoreConsumer.Partitions.Unassign();
        }

        StreamsMetrics.RecordsRestored.Add(restored);
        double elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        LogRestored(ThreadName, restored, plans.Count, elapsedMs);
    }

    /// <summary>
    /// Waits until no transaction is open or completing on the changelogs about to be restored. A restore
    /// reads to the last stable offset, and a commit returns before Kafka writes its markers, which is
    /// when its records become stable. Right after the previous owner's last commit, a restore would stop
    /// before those records, and before every record of a transaction that the owner kept open longer,
    /// and the task would then count on from state that lacks them.
    /// </summary>
    private async ValueTask WaitForStableChangelogsAsync(
        Dictionary<TopicPartition, (ActiveTask Task, long End)> plans,
        CancellationToken cancellationToken)
    {
        List<TopicPartitionOffsetSpec>? specs = null;
        foreach (KeyValuePair<TopicPartition, (ActiveTask Task, long End)> plan in plans)
        {
            // A table's source topic is read only to the group's committed offset, which is stable already.
            if (plan.Value.End == long.MaxValue)
            {
                (specs ??= []).Add(new TopicPartitionOffsetSpec { TopicPartition = plan.Key, Spec = OffsetSpec.Latest });
            }
        }

        bool waited = false;
        while (specs is { Count: > 0 })
        {
            // The end first: a record written between the two requests then cannot read as unstable.
            IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo> ends = await _admin.ListOffsetsAsync(specs, null, cancellationToken).ConfigureAwait(false);
            IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo> stable = await _admin.ListOffsetsAsync(specs, s_readCommitted, cancellationToken).ConfigureAwait(false);
            specs.RemoveAll(spec => stable[spec.TopicPartition].Offset >= ends[spec.TopicPartition].Offset);
            if (specs.Count == 0)
            {
                break;
            }

            if (!waited && _logger.IsEnabled(LogLevel.Debug))
            {
                string partitions = string.Join(", ", specs.Select(static spec => $"{spec.TopicPartition.Topic}-{spec.TopicPartition.Partition}"));
                LogWaitingForChangelogTransactions(ThreadName, partitions);
            }

            waited = true;
            await Task.Delay(_config.PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Commits everything processed since the last commit. Returns false when the commit was aborted; the
    /// tasks were then dropped and are restored and reprocessed from the last committed state.
    /// </summary>
    private async ValueTask<bool> CommitAsync(CancellationToken cancellationToken)
    {
        if (!_dirty)
        {
            return true;
        }

        long started = Stopwatch.GetTimestamp();
        try
        {
            if (_collector.HasPending)
            {
                await _collector.DrainAsync().ConfigureAwait(false);
            }

            ThrowIfProduceFailed();

            _commitOffsets.Clear();
            foreach (ActiveTask task in _tasks.Values)
            {
                if (!task.Dirty)
                {
                    continue;
                }

                for (int i = 0; i < task.Sources.Length; i++)
                {
                    _commitOffsets.Add(new TopicPartitionOffset(task.Sources[i].Topic, task.Sources[i].Partition, task.NextOffsets[i]));
                }
            }

            // The commit is not cancelled half way: its outcome would be unknown.
            StreamsGroupMemberSnapshot snapshot = _member.Snapshot;
            if (snapshot.MembershipGeneration != _generation || !snapshot.IsJoined)
            {
                // Fenced since the tasks were built. The new epoch is valid, so the coordinator would
                // accept these offsets although the tasks belong to another member now.
                throw new GroupException(ErrorCode.FencedMemberEpoch, "The member was fenced before it could commit.");
            }

            if (_exactlyOnce)
            {
                await _transaction!.SendOffsetsToTransactionAsync(
                    _commitOffsets,
                    new ConsumerGroupMetadata
                    {
                        GroupId = _topology.ApplicationId,
                        GenerationId = snapshot.MemberEpoch,
                        MemberId = snapshot.MemberId ?? "",
                        GroupInstanceId = _member.InstanceId
                    },
                    CancellationToken.None).ConfigureAwait(false);
                await _transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                await _transaction.DisposeAsync().ConfigureAwait(false);
                _transaction = null;
            }
            else
            {
                await _producer.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                ThrowIfProduceFailed();
                // Bound to the generation the tasks were built under: a member that is fenced and rejoins while
                // the flush or a retry is in flight has a valid new epoch, and must still not commit these.
                await _member.CommitOffsetsAsync(_commitOffsets, _generation, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (IsRecoverable(exception))
        {
            LogCommitAborted(exception, ThreadName);
            StreamsMetrics.AbortedCommits.Add(1);
            await AbortAndResetAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }

        long dropped = 0;
        foreach (ActiveTask task in _tasks.Values)
        {
            task.Dirty = false;
            dropped += task.TakeDroppedRecords();
        }

        _collector.Reset();
        _dirty = false;
        _consecutiveFailures = 0;
        _lastCommit = Stopwatch.GetTimestamp();
        StreamsMetrics.RecordsProcessed.Add(_uncommittedRecords);
        _uncommittedRecords = 0;
        StreamsMetrics.RecordsDropped.Add(dropped);
        StreamsMetrics.Commits.Add(1);
        StreamsMetrics.CommitDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds);

        if (Stopwatch.GetElapsedTime(_lastPurge) >= s_repartitionPurgeInterval)
        {
            _lastPurge = Stopwatch.GetTimestamp();
            await PurgeRepartitionTopicsAsync(cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Deletes repartition records that are committed as consumed. Repartition topics have no time-based
    /// retention, because a record must stay until it is processed however long that takes; this is what
    /// keeps them from growing without bound.
    /// </summary>
    private async ValueTask PurgeRepartitionTopicsAsync(CancellationToken cancellationToken)
    {
        Dictionary<TopicPartition, long>? consumed = null;
        foreach (ActiveTask task in _tasks.Values)
        {
            for (int i = 0; i < task.Sources.Length; i++)
            {
                if (_topology.IsRepartitionTopic(task.Sources[i].Topic) && task.NextOffsets[i] > task.PurgedOffsets[i])
                {
                    (consumed ??= []).Add(task.Sources[i], task.NextOffsets[i]);
                    task.PurgedOffsets[i] = task.NextOffsets[i];
                }
            }
        }

        if (consumed is null)
        {
            return;
        }

        try
        {
            await _admin.DeleteRecordsAsync(consumed, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (KafkaException exception)
        {
            // Purging only reclaims space; the next round covers these offsets again.
            LogPurgeFailed(exception, ThreadName);
            foreach (ActiveTask task in _tasks.Values)
            {
                Array.Clear(task.PurgedOffsets);
            }
        }
    }

    private void ThrowIfProduceFailed()
    {
        if (_collector.Failure is { } failure)
        {
            ExceptionDispatchInfo.Throw(failure);
        }
    }

    /// <summary>
    /// Failures that an abort and a fresh start from the committed state can get past. Anything else,
    /// such as a fenced producer or a record the broker rejects for good, stops the thread.
    /// </summary>
    private static bool IsRecoverable(Exception exception)
    {
        return exception switch
        {
            FatalTransactionException => false,
            AbortableTransactionException => true,
            KafkaException kafka => kafka.IsRetriable
                || kafka.ErrorCode is ErrorCode.StaleMemberEpoch or ErrorCode.FencedMemberEpoch or ErrorCode.UnknownMemberId,
            _ => false
        };
    }

    /// <summary>
    /// Gives up everything since the last commit: aborts the open transaction and drops every task with
    /// its state. The next reconcile recreates the assigned tasks from their changelogs at the committed offsets.
    /// </summary>
    private async ValueTask AbortAndResetAsync(CancellationToken cancellationToken)
    {
        if (_collector.HasPending)
        {
            await _collector.DrainAsync().ConfigureAwait(false);
        }

        if (_transaction is not null)
        {
            // An abort that fails leaves the producer unusable, so it is not caught here.
            await _transaction.AbortAsync(CancellationToken.None).ConfigureAwait(false);
            await _transaction.DisposeAsync().ConfigureAwait(false);
            _transaction = null;
        }

        _collector.Reset();
        _dirty = false;
        _uncommittedRecords = 0;
        await CloseTasksAsync([.. _tasks.Keys], clean: false, cancellationToken).ConfigureAwait(false);
        _seenSnapshot = null;

        // Back off so a failure that repeats does not spin.
        var delay = TimeSpan.FromMilliseconds(Math.Min(
            _config.PollInterval.TotalMilliseconds * (1 << Math.Min(_consecutiveFailures++, 10)),
            s_maxRetryDelay.TotalMilliseconds));
        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Closes tasks and stops fetching their partitions. A clean close follows a commit, so the state on
    /// disk matches the changelog and is checkpointed; otherwise it is discarded.
    /// </summary>
    private async ValueTask CloseTasksAsync(List<TaskId> ids, bool clean, CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
        {
            return;
        }

        var partitions = new List<TopicPartition>();
        var closing = new List<ActiveTask>(ids.Count);
        foreach (TaskId id in ids)
        {
            if (_tasks.Remove(id, out ActiveTask? task))
            {
                closing.Add(task);
                foreach (TopicPartition source in task.Sources)
                {
                    _tasksByPartition.Remove(source);
                    partitions.Add(source);
                }
            }
        }

        StreamsMetrics.ActiveTasks.Add(-closing.Count);
        Dictionary<TopicPartition, long>? ends = null;
        try
        {
            await _reader.UnassignAsync(partitions).ConfigureAwait(false);
            if (clean && _stateDirectory is not null)
            {
                ends = await FetchChangelogEndsAsync(closing, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            CloseTasks(closing, ends: null, exception);
            throw;
        }

        CloseTasks(closing, ends);
    }

    internal static void CloseTasks(List<ActiveTask> tasks, Dictionary<TopicPartition, long>? ends, Exception? priorFailure = null)
    {
        List<Exception>? failures = null;
        foreach (ActiveTask task in tasks)
        {
            try
            {
                task.Close(ends);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        CleanupFailures.ThrowIfAny(failures, priorFailure);
    }

    /// <summary>
    /// After a commit a task is the only writer of its changelog partitions and everything it wrote is
    /// committed, so the end of each partition is the offset the store is consistent with.
    /// </summary>
    private async ValueTask<Dictionary<TopicPartition, long>?> FetchChangelogEndsAsync(
        List<ActiveTask> tasks,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<TopicPartition, long>();
        var specs = new List<TopicPartitionOffsetSpec>();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (ActiveTask task in tasks)
        {
            task.Directory?.CheckpointTimeMs = now;
            for (int i = 0; i < task.Sources.Length; i++)
            {
                // A table's source topic is consistent up to what the task consumed, not up to its end.
                result[task.Sources[i]] = task.NextOffsets[i];
            }

            foreach (string topic in task.Task.RestoreTopics)
            {
                var partition = new TopicPartition(topic, task.Id.Partition);
                if (!result.ContainsKey(partition))
                {
                    specs.Add(new TopicPartitionOffsetSpec { TopicPartition = partition, Spec = OffsetSpec.Latest });
                }
            }
        }

        if (specs.Count > 0)
        {
            IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo> ends;
            try
            {
                ends = await _admin.ListOffsetsAsync(
                    specs,
                    s_readCommitted,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is KafkaException or OperationCanceledException)
            {
                // Without the offsets there is no checkpoint, and the next owner restores in full.
                LogCheckpointSkipped(exception, ThreadName);
                return null;
            }

            foreach (KeyValuePair<TopicPartition, ListOffsetsResultInfo> end in ends)
            {
                result[end.Key] = end.Value.Offset;
            }
        }

        return result;
    }

    private async ValueTask StopAsync(bool clean)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            // Nothing was processed if start-up failed before the member existed.
            if (_member is not null)
            {
                if (clean)
                {
                    clean = await CommitAsync(timeout.Token).ConfigureAwait(false);
                }
                else if (_transaction is not null)
                {
                    await _transaction.AbortAsync(CancellationToken.None).ConfigureAwait(false);
                }

                await CloseTasksAsync([.. _tasks.Keys], clean, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            LogStopFailed(exception, ThreadName);
            // CloseTasksAsync detaches every task before closing any of them.
            if (_tasks.Count == 0)
            {
                throw;
            }

            // Commit or abort failed before the tasks were detached. Preserve the best-effort stop
            // if discarding their state succeeds, or report both failures if it does not.
            List<ActiveTask> remaining = [.. _tasks.Values];
            _tasks.Clear();
            _tasksByPartition.Clear();
            StreamsMetrics.ActiveTasks.Add(-remaining.Count);
            CloseTasks(remaining, ends: null, exception);
        }
        finally
        {
            await DisposeQuietlyAsync(_member is null ? default : _member.CloseAsync(timeout.Token)).ConfigureAwait(false);
            await DisposeQuietlyAsync(_member?.DisposeAsync() ?? default).ConfigureAwait(false);
            await DisposeQuietlyAsync(_reader?.DisposeAsync() ?? default).ConfigureAwait(false);
            await DisposeQuietlyAsync(_consumer?.DisposeAsync() ?? default).ConfigureAwait(false);
            await DisposeQuietlyAsync(_restoreConsumer?.DisposeAsync() ?? default).ConfigureAwait(false);
            await DisposeQuietlyAsync(_producer?.DisposeAsync() ?? default).ConfigureAwait(false);
            await DisposeQuietlyAsync(_admin?.DisposeAsync() ?? default).ConfigureAwait(false);
            _collector?.Dispose();
            LogStopped(ThreadName);
        }
    }

    private async ValueTask DisposeQuietlyAsync(ValueTask operation)
    {
        try
        {
            await operation.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogStopFailed(exception, ThreadName);
        }
    }

    private List<StreamsGroupTaskSet> OwnedTaskSets()
    {
        var bySubtopology = new SortedDictionary<int, List<int>>();
        foreach (TaskId id in _tasks.Keys)
        {
            if (!bySubtopology.TryGetValue(id.Subtopology, out List<int>? partitions))
            {
                bySubtopology.Add(id.Subtopology, partitions = []);
            }

            partitions.Add(id.Partition);
        }

        var sets = new List<StreamsGroupTaskSet>(bySubtopology.Count);
        foreach (KeyValuePair<int, List<int>> entry in bySubtopology)
        {
            entry.Value.Sort();
            sets.Add(new StreamsGroupTaskSet
            {
                SubtopologyId = entry.Key.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Partitions = entry.Value
            });
        }

        return sets;
    }

    private static string Describe(IReadOnlyList<StreamsGroupTaskSet> taskSets)
    {
        var ids = new List<string>();
        foreach (StreamsGroupTaskSet taskSet in taskSets)
        {
            foreach (int partition in taskSet.Partitions)
            {
                ids.Add($"{taskSet.SubtopologyId}_{partition}");
            }
        }

        ids.Sort(StringComparer.Ordinal);
        return string.Join(",", ids);
    }

    private string DescribeOwnedTasks()
    {
        var ids = new List<TaskId>(_tasks.Keys);
        ids.Sort(static (a, b) => a.Subtopology != b.Subtopology
            ? a.Subtopology.CompareTo(b.Subtopology)
            : a.Partition.CompareTo(b.Partition));
        return string.Join(",", ids);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Stream thread {Thread} joined the group as member {MemberId} at epoch {MemberEpoch}")]
    private partial void LogJoined(string thread, string? memberId, int memberEpoch);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stream thread {Thread} waits to join: another member of group {Group} holds instance id {InstanceId}. After a crash the id is released when the session times out. If this continues, two running instances use the same id")]
    private partial void LogInstanceIdInUse(string thread, string? instanceId, string group);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stream thread {Thread} joined group {Group}, which an earlier version created. Unless their settings were changed since, Kafka deletes old records from the changelog topics of its window stores, and open windows can lose their state. Set cleanup.policy=compact on those topics")]
    private partial void LogEarlierWindowChangelogs(string thread, string group);

    [LoggerMessage(Level = LogLevel.Information, Message = "Stream thread {Thread} now owns tasks [{Tasks}]")]
    private partial void LogAssignmentChanged(string thread, string tasks);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Stream thread {Thread} waits for transactions on {Partitions} to complete before it restores them")]
    private partial void LogWaitingForChangelogTransactions(string thread, string partitions);

    [LoggerMessage(Level = LogLevel.Information, Message = "Stream thread {Thread} restored {Records} changelog records from {Partitions} partitions in {ElapsedMs} ms")]
    private partial void LogRestored(string thread, long records, int partitions, double elapsedMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stream thread {Thread} discards the state on disk of store {Store} in task {Task} and restores it in full: its checkpoint is offset {Checkpoint}, but {Topic}-{Partition} now starts at offset {Start}")]
    private partial void LogStateDiscarded(string thread, string store, TaskId task, long checkpoint, string topic, int partition, long start);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stream thread {Thread} discards the state on disk of store {Store} in task {Task} and restores it in full: its checkpoint has no valid time or is older than the {RetentionMs} ms that {Topic}-{Partition} keeps deletes, so a delete may be missing")]
    private partial void LogOldStateDiscarded(string thread, string store, TaskId task, string topic, int partition, long retentionMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stream thread {Thread} may not read the configuration of its restore topics and assumes that they keep deletes for {RetentionMs} ms. Allow DescribeConfigs on them if delete.retention.ms is lower")]
    private partial void LogDeleteRetentionUnknown(Exception exception, string thread, long retentionMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stream thread {Thread} discards the state on disk of store {Store} in task {Task} and restores it in full: topic {Topic} was deleted and created again since the state was written")]
    private partial void LogStateOfDeletedTopicDiscarded(string thread, string store, TaskId task, string topic);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stream thread {Thread} discards the state on disk of store {Store} in task {Task}: the group has no committed offset for {Topic}-{Partition}, so the table is built again from the start of the topic")]
    private partial void LogUncommittedStateDiscarded(string thread, string store, TaskId task, string topic, int partition);

    [LoggerMessage(Level = LogLevel.Information, Message = "Stream thread {Thread} has no assignment yet because the group is not ready: {Status}")]
    private partial void LogGroupNotReady(string thread, string status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stream thread {Thread} is assigned nothing until this is fixed: {Status}")]
    private partial void LogGroupBlocked(string thread, string status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stream thread {Thread} lost its group membership. Its uncommitted work is discarded and it rejoins")]
    private partial void LogMembershipLost(string thread);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stream thread {Thread} aborted a commit. Its tasks restart from the last committed state")]
    private partial void LogCommitAborted(Exception exception, string thread);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stream thread {Thread} could not apply its assignment and retries")]
    private partial void LogReconcileFailed(Exception exception, string thread);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stream thread {Thread} closed tasks without a checkpoint; their next owner restores them in full")]
    private partial void LogCheckpointSkipped(Exception exception, string thread);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stream thread {Thread} could not delete consumed repartition records and retries later")]
    private partial void LogPurgeFailed(Exception exception, string thread);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stream thread {Thread} hit an error while stopping")]
    private partial void LogStopFailed(Exception exception, string thread);

    [LoggerMessage(Level = LogLevel.Error, Message = "Stream thread {Thread} failed and stops")]
    private partial void LogThreadFailed(Exception exception, string thread);

    [LoggerMessage(Level = LogLevel.Information, Message = "Stream thread {Thread} stopped")]
    private partial void LogStopped(string thread);
}

/// <summary>A task this thread owns, with its input partitions and how far it has read each.</summary>
internal sealed class ActiveTask
{
    private long _reportedDroppedRecords;

    public ActiveTask(TaskId id, StreamTask task, TaskDirectory? directory)
    {
        Id = id;
        Task = task;
        Directory = directory;
        var topics = new List<string>(task.SourceTopics);
        topics.Sort(StringComparer.Ordinal);
        Sources = new TopicPartition[topics.Count];
        for (int i = 0; i < Sources.Length; i++)
        {
            Sources[i] = new TopicPartition(topics[i], id.Partition);
        }

        NextOffsets = new long[Sources.Length];
        PurgedOffsets = new long[Sources.Length];
    }

    public TaskId Id
    {
        get;
    }

    public StreamTask Task
    {
        get;
    }

    public TaskDirectory? Directory
    {
        get;
    }

    public TopicPartition[] Sources
    {
        get;
    }

    /// <summary>The next offset to process per source partition; committed as the group's offset.</summary>
    public long[] NextOffsets
    {
        get;
    }

    /// <summary>Per source partition, the offset up to which consumed repartition records were deleted.</summary>
    public long[] PurgedOffsets
    {
        get;
    }

    /// <summary>Whether the task processed records since the last commit.</summary>
    public bool Dirty
    {
        get; set;
    }

    /// <summary>
    /// Returns how many records the operators dropped since the last call. Called once per completed commit:
    /// an aborted commit discards the task, and its uncommitted drops with it.
    /// </summary>
    public long TakeDroppedRecords()
    {
        long total = Task.DroppedRecords;
        long dropped = total - _reportedDroppedRecords;
        _reportedDroppedRecords = total;
        return dropped;
    }

    public int SourceIndex(string topic)
    {
        for (int i = 0; i < Sources.Length; i++)
        {
            if (Sources[i].Topic == topic)
            {
                return i;
            }
        }

        throw new StreamsException($"Task {Id} does not read topic '{topic}'.");
    }

    /// <summary>Picks, from partition end offsets, the offset each restore topic of this task is consistent with.</summary>
    private Dictionary<string, long> CheckpointFrom(Dictionary<TopicPartition, long> ends)
    {
        var checkpoint = new Dictionary<string, long>();
        foreach (string topic in Task.RestoreTopics)
        {
            if (ends.TryGetValue(new TopicPartition(topic, Id.Partition), out long end))
            {
                checkpoint[topic] = end;
            }
        }

        return checkpoint;
    }

    /// <summary>Releases the directory and checkpoints only when the stores closed cleanly and offsets are known.</summary>
    public void Close(Dictionary<TopicPartition, long>? ends)
    {
        Dictionary<string, long>? checkpoint = null;
        try
        {
            Task.Dispose();
            if (Directory is not null && ends is not null)
            {
                checkpoint = CheckpointFrom(ends);
            }
        }
        finally
        {
            Directory?.Close(checkpoint);
        }
    }
}
