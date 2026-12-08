using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using Dekaf.Errors;
using Dekaf.Internal;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Retry;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dekaf.Streams;

internal sealed partial class StreamsGroupMember : IStreamsGroupMember, IStreamsGroupOffsetCommitter
{
    private const int CommandCapacity = 64;
    private const int MaxOffsetCommitAttempts = 8;

    private static readonly StreamsGroupAssignment s_emptyAssignment = new()
    {
        ActiveTasks = [],
        StandbyTasks = [],
        WarmupTasks = []
    };

    private readonly StreamsGroupMemberOptions _options;
    private readonly IConnectionPool _connectionPool;
    private readonly MetadataManager _metadataManager;
    private readonly ILogger _logger;
    private readonly Channel<MemberCommand> _commands = Channel.CreateBounded<MemberCommand>(
        new BoundedChannelOptions(CommandCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
    private readonly object _commandWriteGate = new();
    private readonly CancellationTokenSource _commandAdmissionCancellation = new();
    // CloseAsync remains idempotent after disposal, so concurrent close callers can still drain initialization.
    private readonly SemaphoreSlim _initializeLock = new(1, 1);
    private readonly StreamsGroupHeartbeatRequestCache _steadyRequestCache = new();
    private readonly Action _requestWriteStartedCallback;
    private readonly Timer _heartbeatTimer;
    private readonly StreamsGroupAssignmentNotifier? _assignmentNotifier;
    private readonly Task _workerTask;
    private readonly int _retryBackoffMs;
    private readonly int _retryBackoffMaxMs;
    private string _memberId = Guid.NewGuid().ToString();

    private volatile StreamsGroupMemberSnapshot _snapshot = new()
    {
        Assignment = s_emptyAssignment,
        PartitionsByUserEndpoint = [],
        Status = []
    };
    private Exception? _backgroundFailure;
    private volatile bool _initialized;
    private int _closeRequested;
    private int _disposed;
    private int _heartbeatsSuspendedForTesting;
    private int _coordinatorId = -1;
    private int _memberEpoch;
    private int _membershipGeneration;
    private int _heartbeatIntervalMs = 5_000;
    private bool _ambiguousMembership;
    private bool _requestWriteStarted;

    private StreamsGroupHeartbeatTopology? _topology;
    private StreamsTopologyDescriptionData? _topologyDescription;
    private TopologyDescriptionPublication? _topologyDescriptionPublication;
    private IReadOnlyList<StreamsGroupHeartbeatTaskIds>? _activeTasks;
    private IReadOnlyList<StreamsGroupHeartbeatTaskIds>? _standbyTasks;
    private IReadOnlyList<StreamsGroupHeartbeatTaskIds>? _warmupTasks;
    private string? _processId;
    private StreamsGroupHeartbeatEndpoint? _userEndpoint;
    private IReadOnlyList<StreamsGroupHeartbeatKeyValue>? _clientTags;
    private IReadOnlyList<StreamsGroupHeartbeatTaskOffset>? _taskOffsets;
    private IReadOnlyList<StreamsGroupHeartbeatTaskOffset>? _taskEndOffsets;
    private int _endpointInformationEpoch;
    private MemberCommand? _closeCommand;

    internal StreamsGroupMember(
        StreamsGroupMemberOptions options,
        IConnectionPool connectionPool,
        MetadataManager metadataManager,
        int retryBackoffMs = 100,
        int retryBackoffMaxMs = 1_000,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(connectionPool);
        ArgumentNullException.ThrowIfNull(metadataManager);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.GroupId);
        if (options.RebalanceTimeout.TotalMilliseconds < 1
            || options.RebalanceTimeout.TotalMilliseconds > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "RebalanceTimeout must be greater than zero and no greater than Int32.MaxValue milliseconds.");
        }

        _options = options;
        _connectionPool = connectionPool;
        _metadataManager = metadataManager;
        _logger = logger ?? NullLogger<StreamsGroupMember>.Instance;
        ExponentialRetryBackoff.Validate(retryBackoffMs, retryBackoffMaxMs);
        _retryBackoffMs = retryBackoffMs;
        _retryBackoffMaxMs = retryBackoffMaxMs;
        _requestWriteStartedCallback = MarkRequestWriteStarted;
        if (options.AssignmentListener is { } assignmentListener)
        {
            _assignmentNotifier = new StreamsGroupAssignmentNotifier(assignmentListener, _logger);
        }

        _heartbeatTimer = new Timer(
            static state => ((StreamsGroupMember)state!).QueueHeartbeat(),
            this,
            Timeout.Infinite,
            Timeout.Infinite);
        _workerTask = RunAsync();
    }

    public string GroupId => _options.GroupId;
    public string? InstanceId => _options.InstanceId;
    public StreamsGroupMemberSnapshot Snapshot => _snapshot;

    public async ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfClosed();
        if (_initialized)
        {
            return;
        }

        await _initializeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfClosed();
            if (_initialized)
            {
                return;
            }

            await _metadataManager.InitializeAsync(cancellationToken).ConfigureAwait(false);
            ThrowIfClosed();
            _initialized = true;
        }
        finally
        {
            _initializeLock.Release();
        }
    }

    internal void MarkInitializedForTesting()
    {
        _initialized = true;
    }

    internal ValueTask<StreamsGroupHeartbeatResult> SuspendHeartbeatsForTestingAsync(
        CancellationToken cancellationToken = default)
    {
        Volatile.Write(ref _heartbeatsSuspendedForTesting, 1);
        _heartbeatTimer.Change(Timeout.Infinite, Timeout.Infinite);
        return QueueOperationAsync(MemberCommand.ForUpdate(new StreamsGroupMemberUpdate()), cancellationToken);
    }

    internal bool QueueHeartbeatForTesting()
    {
        return QueueHeartbeat();
    }

    public ValueTask<StreamsGroupHeartbeatResult> JoinAsync(
        StreamsGroupMemberUpdate initialState,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(initialState);
        if (initialState.Topology is null)
        {
            throw new ArgumentException("The initial Streams group state must include a topology.", nameof(initialState));
        }

        return QueueOperationAsync(MemberCommand.Join(initialState), cancellationToken);
    }

    public ValueTask<StreamsGroupHeartbeatResult> UpdateAsync(
        StreamsGroupMemberUpdate update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        return QueueOperationAsync(MemberCommand.ForUpdate(update), cancellationToken);
    }

    public ValueTask<StreamsGroupHeartbeatResult> ReportTaskOffsetsAsync(
        StreamsGroupTaskOffsetReport report,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        return QueueOperationAsync(MemberCommand.ReportOffsets(report), cancellationToken);
    }

    // Runs on the caller, not the worker: it reads the published snapshot and leases its own connection,
    // so a commit never waits behind a heartbeat and a heartbeat never waits behind a commit.
    public async ValueTask CommitOffsetsAsync(
        IEnumerable<TopicPartitionOffset> offsets,
        int membershipGeneration,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(offsets);
        ThrowIfClosed();
        ThrowIfNotInitialized();

        var partitionsByTopic = new Dictionary<string, List<OffsetCommitRequestPartition>>(StringComparer.Ordinal);
        foreach (TopicPartitionOffset offset in offsets)
        {
            if (!partitionsByTopic.TryGetValue(offset.Topic, out List<OffsetCommitRequestPartition>? partitions))
            {
                partitionsByTopic.Add(offset.Topic, partitions = []);
            }

            partitions.Add(new OffsetCommitRequestPartition
            {
                PartitionIndex = offset.Partition,
                CommittedOffset = offset.Offset,
                CommittedLeaderEpoch = offset.LeaderEpoch,
                CommittedMetadata = offset.Metadata
            });
        }

        if (partitionsByTopic.Count == 0)
        {
            return;
        }

        var topics = new List<OffsetCommitRequestTopic>(partitionsByTopic.Count);
        foreach (KeyValuePair<string, List<OffsetCommitRequestPartition>> entry in partitionsByTopic)
        {
            topics.Add(new OffsetCommitRequestTopic { Name = entry.Key, Partitions = entry.Value });
        }

        int coordinatorId = Volatile.Read(ref _coordinatorId);
        for (int attempt = 1; ; attempt++)
        {
            // Read once per attempt: the generation check and the epoch that is sent come from the same
            // snapshot, so a member fenced after this point sends an epoch the coordinator rejects.
            StreamsGroupMemberSnapshot snapshot = _snapshot;
            if (!snapshot.IsJoined || snapshot.MemberId is null)
            {
                throw new GroupException(
                    ErrorCode.UnknownMemberId,
                    "Offsets cannot be committed because the Streams group member is not joined.")
                {
                    GroupId = GroupId
                };
            }

            if (snapshot.MembershipGeneration != membershipGeneration)
            {
                throw new GroupException(
                    ErrorCode.FencedMemberEpoch,
                    "Offsets cannot be committed because the Streams group member lost the membership they were consumed under.")
                {
                    GroupId = GroupId
                };
            }

            ErrorCode error;
            try
            {
                if (coordinatorId < 0)
                {
                    coordinatorId = await FindCoordinatorAsync(cancellationToken).ConfigureAwait(false);
                }

                OffsetCommitResponse response;
                using (KafkaConnectionLease lease = await _connectionPool.LeaseConnectionAsync(coordinatorId, cancellationToken)
                           .ConfigureAwait(false))
                {
                    // Versions below TopicIdVersion address topics by name, which needs no topic-id lookup.
                    short version = _metadataManager.GetNegotiatedApiVersion(
                        lease.Connection,
                        ApiKey.OffsetCommit,
                        OffsetCommitRequest.LowestSupportedVersion,
                        (short)(OffsetCommitRequest.TopicIdVersion - 1));
                    response = await lease.Connection
                        .SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                            new OffsetCommitRequest
                            {
                                GroupId = GroupId,
                                GenerationIdOrMemberEpoch = snapshot.MemberEpoch,
                                MemberId = snapshot.MemberId,
                                GroupInstanceId = _options.InstanceId,
                                Topics = topics
                            },
                            version,
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                error = ErrorCode.None;
                foreach (OffsetCommitResponseTopic topic in response.Topics)
                {
                    foreach (OffsetCommitResponsePartition partition in topic.Partitions)
                    {
                        if (partition.ErrorCode != ErrorCode.None)
                        {
                            error = partition.ErrorCode;
                        }
                    }
                }

                if (error == ErrorCode.None)
                {
                    return;
                }
            }
            catch (Exception exception) when (attempt < MaxOffsetCommitAttempts && IsRetriableConnectionFailure(exception))
            {
                error = ErrorCode.CoordinatorNotAvailable;
            }

            if (error is ErrorCode.NotCoordinator or ErrorCode.CoordinatorNotAvailable)
            {
                coordinatorId = -1;
            }

            // A stale or fenced epoch means the assignment changed: the caller must not retry these offsets.
            bool retriable = error.IsRetriable()
                && error is not (ErrorCode.StaleMemberEpoch or ErrorCode.FencedMemberEpoch or ErrorCode.UnknownMemberId);
            if (!retriable || attempt >= MaxOffsetCommitAttempts)
            {
                throw new GroupException(error, $"Committing offsets for Streams group '{GroupId}' failed: {error}.")
                {
                    GroupId = GroupId
                };
            }

            await DelayForRetryAsync(attempt, cancellationToken).ConfigureAwait(false);
        }
    }

    public ValueTask CloseAsync(CancellationToken cancellationToken = default)
    {
        return CloseAsync(new StreamsGroupCloseOptions(), cancellationToken);
    }

    public async ValueTask CloseAsync(
        StreamsGroupCloseOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Enum.IsDefined(options.GroupMembershipOperation))
        {
            throw new ArgumentOutOfRangeException(nameof(options));
        }

        cancellationToken.ThrowIfCancellationRequested();
        MemberCommand command;
        bool enqueueClose = false;
        lock (_commandWriteGate)
        {
            if (Volatile.Read(ref _closeRequested) == 0)
            {
                Volatile.Write(ref _closeRequested, 1);
                command = MemberCommand.Close(options);
                Volatile.Write(ref _closeCommand, command);
                enqueueClose = true;
            }
            else
            {
                command = Volatile.Read(ref _closeCommand)!;
            }
        }

        if (enqueueClose)
        {
            _commandAdmissionCancellation.Cancel();
            if (!_commands.Writer.TryWrite(command))
            {
                try
                {
                    await _workerTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    TaskFaultObserver.ObserveFault(command.Completion.Task);
                    throw;
                }
                finally
                {
                    CompleteRejectedClose();
                }
            }
        }

        ExceptionDispatchInfo? closeFailure = null;
        try
        {
            await WaitForInitializationDrainAsync(cancellationToken).ConfigureAwait(false);
            await command.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TaskFaultObserver.ObserveFault(command.Completion.Task);
            throw;
        }
        catch (Exception exception)
        {
            // A failed terminal heartbeat still stops the worker; wait for it and the running callback first.
            closeFailure = ExceptionDispatchInfo.Capture(exception);
        }

        try
        {
            await _workerTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (_assignmentNotifier is not null)
            {
                await _assignmentNotifier.StopAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception) when (closeFailure is not null && !cancellationToken.IsCancellationRequested)
        {
            // The close command's failure is the one callers observe.
        }

        closeFailure?.Throw();
    }

    private async ValueTask WaitForInitializationDrainAsync(CancellationToken cancellationToken)
    {
        await _initializeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        _initializeLock.Release();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await CloseAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Explicit CloseAsync callers receive terminal-heartbeat failures. Disposal is
            // best-effort cleanup and must still release the timer after observing the fault.
        }
        finally
        {
            _heartbeatTimer.Dispose();
            _commandAdmissionCancellation.Dispose();
        }
    }

    private void CompleteRejectedClose()
    {
        Volatile.Read(ref _closeCommand)?.Completion.TrySetException(
            Volatile.Read(ref _backgroundFailure) ??
            new ObjectDisposedException(nameof(StreamsGroupMember)));
    }

    private async ValueTask<StreamsGroupHeartbeatResult> QueueOperationAsync(
        MemberCommand command,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfNotInitialized();

        Exception? backgroundFailure = Volatile.Read(ref _backgroundFailure);
        if (backgroundFailure is not null && command.Kind != MemberCommandKind.Join)
        {
            throw CreateBackgroundFailureException(backgroundFailure);
        }

        command.CancellationToken = cancellationToken;
        await EnqueueCommandAsync(command, cancellationToken).ConfigureAwait(false);

        try
        {
            return (await command.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false))!;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TaskFaultObserver.ObserveFault(command.Completion.Task);
            throw;
        }
    }

    private ValueTask EnqueueCommandAsync(MemberCommand command, CancellationToken cancellationToken)
    {
        lock (_commandWriteGate)
        {
            ThrowIfClosed();
            if (_commands.Writer.TryWrite(command))
            {
                return ValueTask.CompletedTask;
            }
        }

        return EnqueueCommandSlowAsync(command, cancellationToken);
    }

    private async ValueTask EnqueueCommandSlowAsync(
        MemberCommand command,
        CancellationToken cancellationToken)
    {
        using var admissionCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _commandAdmissionCancellation.Token);
        try
        {
            await _commands.Writer.WriteAsync(command, admissionCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_commandAdmissionCancellation.IsCancellationRequested &&
            !cancellationToken.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(StreamsGroupMember));
        }
        catch (ChannelClosedException)
        {
            Exception? backgroundFailure = Volatile.Read(ref _backgroundFailure);
            throw backgroundFailure is null
                ? new ObjectDisposedException(nameof(StreamsGroupMember))
                : CreateBackgroundFailureException(backgroundFailure);
        }
    }

    private async Task RunAsync()
    {
        try
        {
            while (await _commands.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (true)
                {
                    if (Volatile.Read(ref _closeCommand) is { } closeCommand)
                    {
                        await CompleteCloseAsync(closeCommand).ConfigureAwait(false);
                        return;
                    }

                    if (!_commands.Reader.TryRead(out MemberCommand? command))
                    {
                        break;
                    }

                    if (Volatile.Read(ref _closeCommand) is { } racedCloseCommand)
                    {
                        if (!ReferenceEquals(command, racedCloseCommand) &&
                            command.Kind != MemberCommandKind.Heartbeat)
                        {
                            CompleteAbandonedCommand(
                                command,
                                new ObjectDisposedException(nameof(StreamsGroupMember)));
                        }

                        await CompleteCloseAsync(racedCloseCommand).ConfigureAwait(false);
                        return;
                    }

                    if (command.Kind == MemberCommandKind.Heartbeat)
                    {
                        await ProcessBackgroundHeartbeatAsync().ConfigureAwait(false);
                        continue;
                    }

                    if (command.Kind == MemberCommandKind.Close)
                    {
                        await CompleteCloseAsync(command).ConfigureAwait(false);
                        return;
                    }

                    if (command.CancellationToken.IsCancellationRequested)
                    {
                        command.Completion.TrySetCanceled(command.CancellationToken);
                        continue;
                    }

                    Exception? backgroundFailure = Volatile.Read(ref _backgroundFailure);
                    if (backgroundFailure is not null && command.Kind != MemberCommandKind.Join)
                    {
                        command.Completion.TrySetException(
                            CreateBackgroundFailureException(backgroundFailure));
                        continue;
                    }

                    try
                    {
                        using var operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                            command.CancellationToken,
                            _commandAdmissionCancellation.Token);
                        StreamsGroupHeartbeatResult result = await ProcessOperationAsync(command, operationCancellation.Token)
                            .ConfigureAwait(false);
                        command.Completion.TrySetResult(result);
                    }
                    catch (Exception exception)
                    {
                        command.Completion.TrySetException(exception);
                    }
                }
            }
        }
        catch (Exception exception)
        {
            MarkUnjoined();
            await StopTopologyDescriptionPublicationAsync().ConfigureAwait(false);
            Volatile.Write(ref _backgroundFailure, exception);
            _commands.Writer.TryComplete(exception);
            Volatile.Read(ref _closeCommand)?.Completion.TrySetException(exception);
            while (_commands.Reader.TryRead(out MemberCommand? command))
            {
                command.Completion.TrySetException(exception);
            }
        }
        finally
        {
            _heartbeatTimer.Change(Timeout.Infinite, Timeout.Infinite);
            // The worker publishes every change, so none can follow. CloseAsync waits for the running callback.
            // A worker that stopped on a failure, not a close, still delivers what it queued, such as lost tasks.
            if (Volatile.Read(ref _closeCommand) is null)
            {
                _assignmentNotifier?.Complete();
            }
            else
            {
                _ = _assignmentNotifier?.StopAsync();
            }
        }
    }

    private async ValueTask CompleteCloseAsync(MemberCommand command)
    {
        await ProcessCloseAsync(command.CloseOptions!).AsTask().ContinueWith(
            static (task, state) => CompleteCloseCommand(task, (MemberCommand)state!),
            command,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default).ConfigureAwait(false);

        _commands.Writer.TryComplete();
        var disposed = new ObjectDisposedException(nameof(StreamsGroupMember));
        while (_commands.Reader.TryRead(out MemberCommand? pending))
        {
            if (ReferenceEquals(pending, command) || pending.Kind == MemberCommandKind.Heartbeat)
            {
                continue;
            }

            CompleteAbandonedCommand(pending, disposed);
        }
    }

    private static void CompleteCloseCommand(Task task, MemberCommand command)
    {
        if (task.Status == TaskStatus.RanToCompletion)
        {
            command.Completion.TrySetResult(null);
            return;
        }

        if (task.IsCanceled)
        {
            command.Completion.TrySetCanceled();
            return;
        }

        AggregateException aggregate = task.Exception!;
        command.Completion.TrySetException(
            aggregate.InnerExceptions.Count == 1 ? aggregate.InnerException! : aggregate);
    }

    private static void CompleteAbandonedCommand(
        MemberCommand command,
        ObjectDisposedException disposed)
    {
        if (command.CancellationToken.IsCancellationRequested)
        {
            command.Completion.TrySetCanceled(command.CancellationToken);
        }
        else
        {
            command.Completion.TrySetException(disposed);
        }
    }

    private async ValueTask<StreamsGroupHeartbeatResult> ProcessOperationAsync(
        MemberCommand command,
        CancellationToken cancellationToken)
    {
        if (command.Kind != MemberCommandKind.Join && _memberEpoch <= 0)
        {
            throw new InvalidOperationException("JoinAsync must complete before updating a Streams group member.");
        }

        if (command.Kind == MemberCommandKind.Join && _memberEpoch > 0)
        {
            throw new InvalidOperationException("The Streams group member has already joined.");
        }

        OperationState previousState = CaptureOperationState();
        StreamsGroupHeartbeatResponse response;
        try
        {
            StreamsGroupHeartbeatRequest request;
            // Static and dynamic members both (re)join with epoch 0; the broker matches a static
            // member by its instance id. Epoch -2 is a temporary static leave, so only close sends it.
            bool recoveryRejoins = command.Kind == MemberCommandKind.Join;
            switch (command.Kind)
            {
                case MemberCommandKind.Join:
                    StreamsGroupMemberUpdate initialState = command.Update!;
                    ApplyUpdate(initialState);
                    request = CreateJoinRequest(initialState.ShutdownApplication);
                    break;
                case MemberCommandKind.Update:
                    StreamsGroupMemberUpdate update = command.Update!;
                    ApplyUpdate(update);
                    recoveryRejoins = update.Topology is not null;
                    request = recoveryRejoins
                        ? CreateJoinRequest(update.ShutdownApplication)
                        : CreateDeltaRequest(update);
                    break;
                case MemberCommandKind.ReportOffsets:
                    _taskOffsets = MapTaskOffsets(command.OffsetReport!.TaskOffsets);
                    _taskEndOffsets = MapTaskOffsets(command.OffsetReport.TaskEndOffsets);
                    request = CreateOffsetRequest();
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported command {command.Kind}.");
            }

            response = await SendWithRecoveryAsync(
                    request,
                    cancellationToken,
                    recoveryRejoins: recoveryRejoins,
                    trackAmbiguousRequestFailure: true,
                    retryCoordinatorUntilTimeout: true)
                .ConfigureAwait(false);
        }
        catch (AmbiguousHeartbeatException exception)
        {
            MarkUnjoined();
            _ambiguousMembership = true;
            ExceptionDispatchInfo.Capture(exception.InnerException!).Throw();
            throw;
        }
        catch
        {
            RestoreOperationState(previousState);
            throw;
        }

        bool clearOmittedAssignment = command is
        {
            Kind: MemberCommandKind.Update,
            Update.Topology: not null
        };
        StreamsGroupHeartbeatResult result = ApplyResponse(response, createResult: true, clearOmittedAssignment)!;
        if (command.Kind == MemberCommandKind.Join)
        {
            Volatile.Write(ref _backgroundFailure, null);
        }

        ScheduleHeartbeat();
        return result;
    }

    private async ValueTask ProcessBackgroundHeartbeatAsync()
    {
        if (_memberEpoch <= 0 ||
            Volatile.Read(ref _closeRequested) != 0 ||
            Volatile.Read(ref _heartbeatsSuspendedForTesting) != 0)
        {
            return;
        }

        try
        {
            StreamsGroupHeartbeatRequest request = GetOrCreateSteadyRequest();
            StreamsGroupHeartbeatResponse response = await SendWithRecoveryAsync(request, CancellationToken.None)
                .ConfigureAwait(false);
            ApplyResponse(response, createResult: false, clearOmittedAssignment: false);
            Volatile.Write(ref _backgroundFailure, null);
        }
        catch (KafkaException exception)
        {
            HandleBackgroundHeartbeatFailure(exception);
        }
        catch (Exception exception) when (IsRetriableConnectionFailure(exception))
        {
            HandleBackgroundHeartbeatFailure(exception);
        }

        if (Volatile.Read(ref _closeRequested) == 0 && Volatile.Read(ref _backgroundFailure) is null)
        {
            ScheduleHeartbeat();
        }
    }

    private void HandleBackgroundHeartbeatFailure(Exception exception)
    {
        // A failed fencing recovery leaves the member unjoined, and heartbeats stop until the
        // next JoinAsync, so the failure must surface instead of being retried silently.
        bool fatal = IsFatalHeartbeatFailure(exception) || _memberEpoch <= 0;
        if (fatal)
        {
            MarkUnjoined();
        }

        Volatile.Write(
            ref _backgroundFailure,
            fatal ? exception : null);
    }

    // Runs on the worker. The coordinator asks again after its back-off window while it has no
    // description for the epoch, so one publication in flight is enough.
    private void StartTopologyDescriptionPublication()
    {
        if (_topology is null || _topologyDescription is null)
        {
            return;
        }

        TopologyDescriptionPublication? current = _topologyDescriptionPublication;
        if (current is not null && !current.Cancellation.IsCancellationRequested)
        {
            if (!current.Task.IsCompleted)
            {
                return;
            }

            current.Cancellation.Dispose();
            current = null;
        }

        var request = new StreamsGroupTopologyDescriptionUpdateRequest
        {
            GroupId = GroupId,
            MemberId = _memberId,
            TopologyEpoch = _topology.Epoch,
            TopologyDescription = _topologyDescription
        };
        var cancellation = new CancellationTokenSource();
        _topologyDescriptionPublication = new TopologyDescriptionPublication(
            PublishTopologyDescriptionAsync(current, request, cancellation.Token),
            cancellation);
    }

    private void CancelTopologyDescriptionPublication()
    {
        _topologyDescriptionPublication?.Cancellation.Cancel();
    }

    private async ValueTask StopTopologyDescriptionPublicationAsync()
    {
        TopologyDescriptionPublication? publication = _topologyDescriptionPublication;
        if (publication is null)
        {
            return;
        }

        _topologyDescriptionPublication = null;
        publication.Cancellation.Cancel();
        await publication.Task.ConfigureAwait(false);
        publication.Cancellation.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Coordinator rejected the topology description for group {GroupId} at topology epoch {TopologyEpoch} with {ErrorCode}: {ErrorMessage}. Publication stops until the coordinator requests it again")]
    private partial void LogTopologyDescriptionRejected(string groupId, int topologyEpoch, ErrorCode errorCode, string? errorMessage);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Publishing the topology description for group {GroupId} at topology epoch {TopologyEpoch} failed. Publication stops until the coordinator requests it again")]
    private partial void LogTopologyDescriptionPublicationFailed(Exception exception, string groupId, int topologyEpoch);

    // Never faults: a failed publication ends, and the coordinator requests the description again on a
    // later heartbeat. A publication that replaces a cancelled one waits for it and disposes it.
    private async Task PublishTopologyDescriptionAsync(
        TopologyDescriptionPublication? previous,
        StreamsGroupTopologyDescriptionUpdateRequest request,
        CancellationToken cancellationToken)
    {
        if (previous is not null)
        {
            await previous.Task.ConfigureAwait(false);
            previous.Cancellation.Dispose();
        }

        int coordinatorId = Volatile.Read(ref _coordinatorId);
        int failureCount = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (coordinatorId < 0)
                {
                    coordinatorId = await FindCoordinatorAsync(cancellationToken).ConfigureAwait(false);
                }

                StreamsGroupTopologyDescriptionUpdateResponse response;
                using (KafkaConnectionLease lease = await _connectionPool.LeaseConnectionAsync(coordinatorId, cancellationToken)
                           .ConfigureAwait(false))
                {
                    IKafkaConnection connection = lease.Connection;
                    // A coordinator without the API has no plugin to store the description.
                    if (!_metadataManager.HasApiKey(connection, ApiKey.StreamsGroupTopologyDescriptionUpdate))
                    {
                        return;
                    }

                    short version = _metadataManager.GetNegotiatedApiVersion(
                        connection,
                        ApiKey.StreamsGroupTopologyDescriptionUpdate,
                        StreamsGroupTopologyDescriptionUpdateRequest.LowestSupportedVersion,
                        StreamsGroupTopologyDescriptionUpdateRequest.HighestSupportedVersion);
                    response = await connection
                        .SendAsync<StreamsGroupTopologyDescriptionUpdateRequest,
                            StreamsGroupTopologyDescriptionUpdateResponse>(request, version, cancellationToken)
                        .ConfigureAwait(false);
                }

                switch (response.ErrorCode)
                {
                    case ErrorCode.None:
                        return;
                    case ErrorCode.UnknownMemberId or ErrorCode.FencedMemberEpoch:
                        // The heartbeat path owns fencing recovery; heartbeat now so the member rejoins.
                        QueueHeartbeat();
                        return;
                    case ErrorCode.NotCoordinator or ErrorCode.CoordinatorNotAvailable:
                        coordinatorId = -1;
                        break;
                    case var errorCode when !errorCode.IsRetriable():
                        LogTopologyDescriptionRejected(
                            _options.GroupId,
                            request.TopologyEpoch,
                            errorCode,
                            response.ErrorMessage);
                        return;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (IsRetriableConnectionFailure(exception)
                || exception is GroupException { ErrorCode: { } errorCode } && errorCode.IsRetriable())
            {
                coordinatorId = -1;
            }
            catch (Exception exception)
            {
                LogTopologyDescriptionPublicationFailed(exception, _options.GroupId, request.TopologyEpoch);
                return;
            }

            try
            {
                await DelayForRetryAsync(++failureCount, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async ValueTask ProcessCloseAsync(StreamsGroupCloseOptions options)
    {
        _heartbeatTimer.Change(Timeout.Infinite, Timeout.Infinite);
        await StopTopologyDescriptionPublicationAsync().ConfigureAwait(false);
        int? terminalEpoch = options.GroupMembershipOperation switch
        {
            StreamsGroupMembershipOperation.RemainInGroup => null,
            StreamsGroupMembershipOperation.LeaveGroup => -1,
            StreamsGroupMembershipOperation.Default => InstanceId is null ? -1 : -2,
            _ => throw new ArgumentOutOfRangeException(nameof(options))
        };
        bool retainMembership = terminalEpoch is null or -2;
        int? heartbeatEpoch = terminalEpoch ?? (options.ShutdownApplication ? _memberEpoch : null);
        bool membershipWasAmbiguous = _ambiguousMembership;
        try
        {
            if (_ambiguousMembership && terminalEpoch is null && options.ShutdownApplication)
            {
                throw new InvalidOperationException(
                    "Cannot request application shutdown while retaining an ambiguous Streams group membership because its member epoch is unknown.");
            }

            if (heartbeatEpoch is not null
                && (_memberEpoch > 0 || (_ambiguousMembership && terminalEpoch is not null)))
            {
                var request = new StreamsGroupHeartbeatRequest
                {
                    GroupId = GroupId,
                    MemberId = _memberId,
                    MemberEpoch = heartbeatEpoch.Value,
                    EndpointInformationEpoch = _endpointInformationEpoch,
                    InstanceId = InstanceId,
                    ShutdownApplication = options.ShutdownApplication
                };
                await SendWithRecoveryAsync(
                        request,
                        CancellationToken.None,
                        recoverFencing: false,
                        trackAmbiguousRequestFailure: !retainMembership)
                    .ConfigureAwait(false);
            }
        }
        catch (AmbiguousHeartbeatException exception) when (!retainMembership
                && exception.InnerException is GroupException
                {
                    ErrorCode: ErrorCode.FencedMemberEpoch or ErrorCode.UnknownMemberId
                })
        {
            // A prior leave attempt may have succeeded before its response was lost.
        }
        catch (AmbiguousHeartbeatException exception)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException!).Throw();
            throw;
        }
        catch (GroupException exception) when (!retainMembership
                && membershipWasAmbiguous
                && exception.ErrorCode is ErrorCode.FencedMemberEpoch or ErrorCode.UnknownMemberId)
        {
            // Membership loss proves an ambiguously completed join or update is no longer active.
        }
        catch (GroupException exception) when (exception.ErrorCode is ErrorCode.FencedMemberEpoch or ErrorCode.UnknownMemberId)
        {
            retainMembership = false;
            throw;
        }
        finally
        {
            _memberEpoch = 0;
            _ambiguousMembership = false;
            StreamsGroupMemberSnapshot current = _snapshot;
            _snapshot = new StreamsGroupMemberSnapshot
            {
                MembershipGeneration = _membershipGeneration,
                IsJoined = retainMembership && current.IsJoined,
                IsClosed = true,
                MemberId = retainMembership ? current.MemberId : null,
                MemberEpoch = retainMembership ? current.MemberEpoch : 0,
                Assignment = current.Assignment,
                EndpointInformationEpoch = current.EndpointInformationEpoch,
                PartitionsByUserEndpoint = current.PartitionsByUserEndpoint,
                Status = current.Status,
                HeartbeatInterval = current.HeartbeatInterval,
                AcceptableRecoveryLagOffsets = current.AcceptableRecoveryLagOffsets,
                TaskOffsetInterval = current.TaskOffsetInterval
            };
        }
    }

    // A freshly started or moved coordinator can answer with a coordinator error for longer than the attempt
    // limit while it loads its offsets partition. With retryCoordinatorUntilTimeout, those answers are retried
    // until the rebalance timeout and do not use an attempt. A background heartbeat is sent again on the next
    // interval and a close must not wait that long, so both keep the attempt limit.
    private async ValueTask<StreamsGroupHeartbeatResponse> SendWithRecoveryAsync(
        StreamsGroupHeartbeatRequest request,
        CancellationToken cancellationToken,
        bool recoveryRejoins = false,
        bool recoverFencing = true,
        bool trackAmbiguousRequestFailure = false,
        bool retryCoordinatorUntilTimeout = false)
    {
        int coordinatorFailureCount = 0;
        long coordinatorFailingSince = -1;
        bool fencedRecoveryAttempted = false;
        bool shutdownApplication = request.ShutdownApplication;
        int unreleasedFailureCount = 0;
        long unreleasedStartedAt = -1;
        int attemptLimit = 5;
        bool fencingObserved = false;
        bool ambiguousCompletionObserved = false;
        try
        {
            for (int attempt = 0; attempt < attemptLimit; attempt++)
            {
                if (_coordinatorId < 0)
                {
                    try
                    {
                        _coordinatorId = await FindCoordinatorAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (GroupException exception) when (retryCoordinatorUntilTimeout
                        // An inner exception is a transport failure, which discovery already retried.
                        && exception.InnerException is null
                        && IsCoordinatorUnavailable(exception.ErrorCode)
                        && IsWithinRebalanceTimeout(ref coordinatorFailingSince))
                    {
                        await DelayWithinRebalanceTimeoutAsync(
                            coordinatorFailingSince,
                            ++coordinatorFailureCount,
                            cancellationToken).ConfigureAwait(false);
                        attempt--;
                        continue;
                    }
                }

                StreamsGroupHeartbeatResponse response;
                _requestWriteStarted = false;
                try
                {
                    using KafkaConnectionLease lease = await _connectionPool.LeaseConnectionAsync(_coordinatorId, cancellationToken)
                        .ConfigureAwait(false);
                    IKafkaConnection connection = lease.Connection;
                    if (!_metadataManager.HasApiKey(connection, ApiKey.StreamsGroupHeartbeat))
                    {
                        throw new BrokerVersionException(
                            "The target Kafka broker does not support StreamsGroupHeartbeat " +
                            "(KIP-1071). Streams group membership requires Kafka 4.2 or later.");
                    }

                    short version = _metadataManager.GetNegotiatedApiVersion(
                        connection,
                        ApiKey.StreamsGroupHeartbeat,
                        StreamsGroupHeartbeatRequest.LowestSupportedVersion,
                        StreamsGroupHeartbeatRequest.HighestSupportedVersion);
                    if (connection is IKafkaRequestWriteObserverConnection writeObserverConnection)
                    {
                        response = await writeObserverConnection
                            .SendWithWriteObservationAsync<StreamsGroupHeartbeatRequest, StreamsGroupHeartbeatResponse>(
                                request,
                                version,
                                _requestWriteStartedCallback,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        _requestWriteStarted = true;
                        response = await connection
                            .SendAsync<StreamsGroupHeartbeatRequest, StreamsGroupHeartbeatResponse>(
                                request,
                                version,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                catch (Exception exception) when (trackAmbiguousRequestFailure
                    && _requestWriteStarted
                    && exception is OperationCanceledException
                    && cancellationToken.IsCancellationRequested)
                {
                    ambiguousCompletionObserved = true;
                    throw;
                }
                catch (Exception exception) when (IsRetriableConnectionFailure(exception)
                    && (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
                {
                    _coordinatorId = -1;
                    if (trackAmbiguousRequestFailure && _requestWriteStarted)
                    {
                        // Later retry responses cannot prove whether an earlier request
                        // reached the broker when its completion was lost.
                        ambiguousCompletionObserved = true;
                    }

                    if (attempt == attemptLimit - 1)
                    {
                        throw;
                    }

                    if (recoverFencing)
                    {
                        request = CreateRecoveryRequest(recoveryRejoins, shutdownApplication);
                    }

                    await DelayForRetryAsync(attempt + 1, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (response.ErrorCode == ErrorCode.None)
                {
                    // A successful join always assigns a positive epoch. Anything else means the
                    // broker did not keep the member in the group, so the join must not succeed.
                    if (request.MemberEpoch == 0 && response.MemberEpoch <= 0)
                    {
                        throw new GroupException(
                            $"StreamsGroupHeartbeat join returned member epoch {response.MemberEpoch} " +
                            "without an error; the member is not part of the group.")
                        {
                            GroupId = GroupId
                        };
                    }

                    return response;
                }

                if (response.ErrorCode == ErrorCode.UnsupportedVersion)
                {
                    throw new BrokerVersionException(
                        "The broker rejected StreamsGroupHeartbeat although it advertised API 88. " +
                        "Enable the Streams rebalance protocol (streams.version >= 1 and " +
                        "group.coordinator.rebalance.protocols containing 'streams').");
                }

                if (response.ErrorCode == ErrorCode.UnreleasedInstanceId
                    && InstanceId is not null
                    && request.MemberEpoch == 0)
                {
                    if (!IsWithinRebalanceTimeout(ref unreleasedStartedAt))
                    {
                        throw CreateGroupException(response);
                    }

                    await DelayWithinRebalanceTimeoutAsync(
                        unreleasedStartedAt,
                        ++unreleasedFailureCount,
                        cancellationToken).ConfigureAwait(false);
                    attempt--;
                    continue;
                }

                if (IsCoordinatorUnavailable(response.ErrorCode))
                {
                    if (retryCoordinatorUntilTimeout
                        ? !IsWithinRebalanceTimeout(ref coordinatorFailingSince)
                        : attempt == attemptLimit - 1)
                    {
                        throw CreateGroupException(response);
                    }

                    if (response.ErrorCode != ErrorCode.CoordinatorLoadInProgress)
                    {
                        _coordinatorId = -1;
                    }

                    if (recoverFencing)
                    {
                        request = CreateRecoveryRequest(recoveryRejoins, shutdownApplication);
                    }

                    if (retryCoordinatorUntilTimeout)
                    {
                        await DelayWithinRebalanceTimeoutAsync(
                            coordinatorFailingSince,
                            ++coordinatorFailureCount,
                            cancellationToken).ConfigureAwait(false);
                        attempt--;
                        continue;
                    }

                    await DelayForRetryAsync(attempt + 1, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (recoverFencing
                    && !fencedRecoveryAttempted
                    && response.ErrorCode is ErrorCode.FencedMemberEpoch or ErrorCode.UnknownMemberId)
                {
                    fencingObserved = true;
                    fencedRecoveryAttempted = true;
                    attemptLimit++;
                    recoveryRejoins = true;
                    ResetTaskAssignment(markUnjoined: false);
                    request = CreateJoinRequest(shutdownApplication);
                    continue;
                }

                throw CreateGroupException(response);
            }

            throw new GroupException(
                ErrorCode.CoordinatorNotAvailable,
                $"StreamsGroupHeartbeat failed after {attemptLimit} coordinator attempts.")
            {
                GroupId = GroupId
            };
        }
        catch (Exception exception) when (trackAmbiguousRequestFailure && ambiguousCompletionObserved)
        {
            throw new AmbiguousHeartbeatException(exception);
        }
        catch
        {
            if (fencingObserved)
            {
                MarkUnjoined();
            }

            throw;
        }
    }

    private void MarkUnjoined()
    {
        _memberEpoch = 0;
        _ambiguousMembership = false;
        CancelTopologyDescriptionPublication();
        ResetTaskAssignment(markUnjoined: true);
    }

    private void MarkRequestWriteStarted()
    {
        _requestWriteStarted = true;
    }

    private void ResetTaskAssignment(bool markUnjoined)
    {
        // Every path here ends the membership the tasks were held under: fencing, expiry or a failed rejoin.
        if (_assignmentNotifier is not null)
        {
            _assignmentNotifier.PublishLost(new StreamsGroupAssignment
            {
                ActiveTasks = MapTaskSets(_activeTasks ?? []),
                StandbyTasks = MapTaskSets(_standbyTasks ?? []),
                WarmupTasks = MapTaskSets(_warmupTasks ?? [])
            });
        }

        _membershipGeneration++;
        _activeTasks = [];
        _standbyTasks = [];
        _warmupTasks = [];
        _steadyRequestCache.Invalidate();
        StreamsGroupMemberSnapshot current = _snapshot;
        _snapshot = new StreamsGroupMemberSnapshot
        {
            MembershipGeneration = _membershipGeneration,
            IsJoined = !markUnjoined && current.IsJoined,
            MemberId = current.MemberId,
            MemberEpoch = markUnjoined ? 0 : current.MemberEpoch,
            Assignment = s_emptyAssignment,
            EndpointInformationEpoch = current.EndpointInformationEpoch,
            PartitionsByUserEndpoint = markUnjoined ? [] : current.PartitionsByUserEndpoint,
            Status = current.Status,
            HeartbeatInterval = current.HeartbeatInterval,
            AcceptableRecoveryLagOffsets = current.AcceptableRecoveryLagOffsets,
            TaskOffsetInterval = current.TaskOffsetInterval
        };
    }

    private async ValueTask<int> FindCoordinatorAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<BrokerNode> brokers = _metadataManager.Metadata.GetBrokers();
        if (brokers.Count == 0)
        {
            throw new GroupException(
                ErrorCode.CoordinatorNotAvailable,
                "No brokers available for Streams group coordinator discovery.")
            {
                GroupId = GroupId
            };
        }

        var request = new FindCoordinatorRequest { Key = GroupId, KeyType = CoordinatorType.Group };
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                BrokerNode broker = brokers[attempt % brokers.Count];
                using KafkaConnectionLease lease = await _connectionPool.LeaseConnectionAsync(broker.NodeId, cancellationToken)
                    .ConfigureAwait(false);
                IKafkaConnection connection = lease.Connection;
                short version = _metadataManager.GetNegotiatedApiVersion(
                    connection,
                    ApiKey.FindCoordinator,
                    FindCoordinatorRequest.LowestSupportedVersion,
                    FindCoordinatorRequest.HighestSupportedVersion);
                FindCoordinatorResponse response = await connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                    request,
                    version,
                    cancellationToken).ConfigureAwait(false);
                if (response.Coordinators.Count == 0)
                {
                    throw new GroupException(
                        ErrorCode.CoordinatorNotAvailable,
                        "FindCoordinator returned no Streams group coordinator.")
                    {
                        GroupId = GroupId
                    };
                }

                Coordinator coordinator = response.Coordinators[0];
                if (coordinator.ErrorCode is ErrorCode.CoordinatorNotAvailable
                    or ErrorCode.CoordinatorLoadInProgress)
                {
                    if (attempt == 4)
                    {
                        break;
                    }

                    await DelayForRetryAsync(attempt + 1, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (coordinator.ErrorCode != ErrorCode.None)
                {
                    throw new GroupException(
                        coordinator.ErrorCode,
                        $"FindCoordinator failed for Streams group '{GroupId}': {coordinator.ErrorCode}.")
                    {
                        GroupId = GroupId
                    };
                }

                _connectionPool.RegisterBroker(coordinator.NodeId, coordinator.Host, coordinator.Port);
                return coordinator.NodeId;
            }
            catch (Exception exception) when (IsRetriableConnectionFailure(exception)
                && !cancellationToken.IsCancellationRequested)
            {
                if (attempt == 4)
                {
                    throw new GroupException(
                        ErrorCode.CoordinatorNotAvailable,
                        $"FindCoordinator failed after 5 attempts: {exception.Message}",
                        exception)
                    {
                        GroupId = GroupId
                    };
                }

                await DelayForRetryAsync(attempt + 1, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new GroupException(
            ErrorCode.CoordinatorNotAvailable,
            "FindCoordinator failed after 5 attempts.")
        {
            GroupId = GroupId
        };
    }

    // A connection retired by pool churn is retriable only while this member is alive.
    private bool IsRetriableConnectionFailure(Exception exception)
    {
        return TransportFailureClassifier.IsRetriable(
            exception,
            TransportRetryPolicy.Request,
            ownerDisposed: Volatile.Read(ref _disposed) != 0);
    }

    private Task DelayForRetryAsync(int failureCount, CancellationToken cancellationToken)
    {
        return Task.Delay(
            ExponentialRetryBackoff.CalculateDelayMilliseconds(
                _retryBackoffMs,
                _retryBackoffMaxMs,
                failureCount),
            cancellationToken);
    }

    // Starts the clock on the first failure.
    private bool IsWithinRebalanceTimeout(ref long failingSince)
    {
        if (failingSince < 0)
        {
            failingSince = Stopwatch.GetTimestamp();
        }

        return Stopwatch.GetElapsedTime(failingSince) < _options.RebalanceTimeout;
    }

    private Task DelayWithinRebalanceTimeoutAsync(
        long failingSince,
        int failureCount,
        CancellationToken cancellationToken)
    {
        TimeSpan remaining = _options.RebalanceTimeout - Stopwatch.GetElapsedTime(failingSince);
        int remainingMs = Math.Max(1, (int)Math.Ceiling(remaining.TotalMilliseconds));
        int delayMs = Math.Max(1, ExponentialRetryBackoff.CalculateDelayMilliseconds(
            _retryBackoffMs,
            _retryBackoffMaxMs,
            failureCount));
        return Task.Delay(Math.Min(remainingMs, delayMs), cancellationToken);
    }

    private static bool IsCoordinatorUnavailable(ErrorCode? errorCode)
    {
        return errorCode is ErrorCode.NotCoordinator
            or ErrorCode.CoordinatorNotAvailable
            or ErrorCode.CoordinatorLoadInProgress;
    }

    private static bool IsFatalHeartbeatFailure(Exception? exception)
    {
        return exception switch
        {
            BrokerVersionException => true,
            AuthenticationException { IsRetriable: false } or AuthorizationException => true,
            GroupException { ErrorCode: ErrorCode.UnknownServerError } => false,
            GroupException { ErrorCode: { } errorCode } => !errorCode.IsRetriable(),
            _ => false
        };
    }

    private Exception CreateBackgroundFailureException(Exception exception)
    {
        return exception switch
        {
            BrokerVersionException => new BrokerVersionException(
                "The Streams group heartbeat loop stopped because the broker does not support the protocol.",
                exception),
            GroupException { ErrorCode: { } errorCode } => new GroupException(
                errorCode,
                "The Streams group heartbeat loop failed.",
                exception)
            {
                GroupId = GroupId
            },
            _ => new GroupException("The Streams group heartbeat loop failed.", exception)
            {
                GroupId = GroupId
            }
        };
    }

    private GroupException CreateGroupException(StreamsGroupHeartbeatResponse response)
    {
        return new(
        response.ErrorCode,
        $"StreamsGroupHeartbeat failed: {response.ErrorCode} - {response.ErrorMessage}")
        {
            GroupId = GroupId
        };
    }

    private StreamsGroupHeartbeatResult? ApplyResponse(
        StreamsGroupHeartbeatResponse response,
        bool createResult,
        bool clearOmittedAssignment)
    {
        _ambiguousMembership = false;
        bool heartbeatRequestChanged = response.MemberEpoch != _memberEpoch
            || response.EndpointInformationEpoch != _endpointInformationEpoch
            || (!string.IsNullOrEmpty(response.MemberId) && response.MemberId != _memberId);
        if (!string.IsNullOrEmpty(response.MemberId))
        {
            _memberId = response.MemberId;
        }

        _memberEpoch = response.MemberEpoch;
        if (response.HeartbeatIntervalMs > 0)
        {
            _heartbeatIntervalMs = response.HeartbeatIntervalMs;
        }

        StreamsGroupMemberSnapshot current = _snapshot;
        StreamsGroupAssignment fallbackAssignment = clearOmittedAssignment ? s_emptyAssignment : current.Assignment;
        IReadOnlyList<StreamsGroupTaskSet> active = response.ActiveTasks is null
            ? fallbackAssignment.ActiveTasks
            : MapTaskSets(response.ActiveTasks);
        IReadOnlyList<StreamsGroupTaskSet> standby = response.StandbyTasks is null
            ? fallbackAssignment.StandbyTasks
            : MapTaskSets(response.StandbyTasks);
        IReadOnlyList<StreamsGroupTaskSet> warmup = response.WarmupTasks is null
            ? fallbackAssignment.WarmupTasks
            : MapTaskSets(response.WarmupTasks);
        IReadOnlyList<StreamsGroupStatus> status = response.Status is null ? current.Status : MapStatus(response.Status);
        IReadOnlyList<StreamsGroupEndpointAssignment> endpoints = response.PartitionsByUserEndpoint is null
            ? current.PartitionsByUserEndpoint
            : MapEndpointAssignments(response.PartitionsByUserEndpoint);
        TimeSpan heartbeatInterval = response.HeartbeatIntervalMs > 0
            ? TimeSpan.FromMilliseconds(response.HeartbeatIntervalMs)
            : current.HeartbeatInterval;
        TimeSpan taskOffsetInterval = response.TaskOffsetIntervalMs > 0
            ? TimeSpan.FromMilliseconds(response.TaskOffsetIntervalMs)
            : current.TaskOffsetInterval;

        _endpointInformationEpoch = response.EndpointInformationEpoch;
        if (heartbeatRequestChanged)
        {
            _steadyRequestCache.Invalidate();
        }

        bool assignmentReturned = response.ActiveTasks is not null
            || response.StandbyTasks is not null
            || response.WarmupTasks is not null;
        bool assignmentChanged = clearOmittedAssignment || assignmentReturned;
        StreamsGroupAssignment assignment = current.Assignment;
        if (clearOmittedAssignment && !assignmentReturned)
        {
            assignment = s_emptyAssignment;
        }
        else if (assignmentReturned)
        {
            assignment = new StreamsGroupAssignment
            {
                ActiveTasks = active,
                StandbyTasks = standby,
                WarmupTasks = warmup
            };
        }

        bool snapshotChanged = current.IsJoined != (response.MemberEpoch > 0)
            || current.MemberId != _memberId
            || current.MemberEpoch != response.MemberEpoch
            || assignmentChanged
            || response.Status is not null
            || response.PartitionsByUserEndpoint is not null
            || current.EndpointInformationEpoch != response.EndpointInformationEpoch
            || current.HeartbeatInterval != heartbeatInterval
            || current.AcceptableRecoveryLagOffsets != response.AcceptableRecoveryLag
            || current.TaskOffsetInterval != taskOffsetInterval;
        if (snapshotChanged)
        {
            _snapshot = new StreamsGroupMemberSnapshot
            {
                MembershipGeneration = _membershipGeneration,
                IsJoined = response.MemberEpoch > 0,
                MemberId = _memberId,
                MemberEpoch = response.MemberEpoch,
                Assignment = assignment,
                EndpointInformationEpoch = response.EndpointInformationEpoch,
                PartitionsByUserEndpoint = endpoints,
                Status = status,
                HeartbeatInterval = heartbeatInterval,
                AcceptableRecoveryLagOffsets = response.AcceptableRecoveryLag,
                TaskOffsetInterval = taskOffsetInterval
            };
        }

        // A steady-state heartbeat keeps the same assignment instance, which the notifier skips without work.
        _assignmentNotifier?.PublishAssignment(assignment);

        if (response.TopologyDescriptionRequired)
        {
            StartTopologyDescriptionPublication();
        }

        if (!createResult)
        {
            return null;
        }

        return new StreamsGroupHeartbeatResult
        {
            ThrottleTime = TimeSpan.FromMilliseconds(response.ThrottleTimeMs),
            TopologyDescriptionRequired = response.TopologyDescriptionRequired,
            MemberId = _memberId,
            MemberEpoch = response.MemberEpoch,
            HeartbeatInterval = heartbeatInterval,
            AcceptableRecoveryLagOffsets = response.AcceptableRecoveryLag,
            TaskOffsetInterval = taskOffsetInterval,
            Status = response.Status is null ? null : status,
            ActiveTasks = response.ActiveTasks is null ? null : active,
            StandbyTasks = response.StandbyTasks is null ? null : standby,
            WarmupTasks = response.WarmupTasks is null ? null : warmup,
            EndpointInformationEpoch = response.EndpointInformationEpoch,
            PartitionsByUserEndpoint = response.PartitionsByUserEndpoint is null ? null : endpoints
        };
    }

    private void ApplyUpdate(StreamsGroupMemberUpdate update)
    {
        _endpointInformationEpoch = update.EndpointInformationEpoch;
        if (update.Topology is not null)
        {
            CancelTopologyDescriptionPublication();
            _topology = MapTopology(update.Topology);
            _topologyDescription = update.Topology.Description is null
                ? null
                : MapTopologyDescription(update.Topology.Description);
            _activeTasks = [];
            _standbyTasks = [];
            _warmupTasks = [];
        }
        else
        {
            if (update.ActiveTasks is not null)
            {
                _activeTasks = MapTaskSets(update.ActiveTasks);
            }

            if (update.StandbyTasks is not null)
            {
                _standbyTasks = MapTaskSets(update.StandbyTasks);
            }

            if (update.WarmupTasks is not null)
            {
                _warmupTasks = MapTaskSets(update.WarmupTasks);
            }
        }

        if (update.ProcessId is not null)
        {
            _processId = update.ProcessId;
        }

        if (update.UserEndpoint is not null)
        {
            _userEndpoint = MapEndpoint(update.UserEndpoint);
        }

        if (update.ClientTags is not null)
        {
            _clientTags = MapKeyValues(update.ClientTags);
        }

        if (update.TaskOffsets is not null)
        {
            _taskOffsets = MapTaskOffsets(update.TaskOffsets);
        }

        if (update.TaskEndOffsets is not null)
        {
            _taskEndOffsets = MapTaskOffsets(update.TaskEndOffsets);
        }

        _steadyRequestCache.Invalidate();
    }

    private OperationState CaptureOperationState()
    {
        return new(
        _topology,
        _topologyDescription,
        _activeTasks,
        _standbyTasks,
        _warmupTasks,
        _processId,
        _userEndpoint,
        _clientTags,
        _taskOffsets,
        _taskEndOffsets,
        _endpointInformationEpoch);
    }

    private void RestoreOperationState(in OperationState state)
    {
        _topology = state.Topology;
        _topologyDescription = state.TopologyDescription;
        _activeTasks = state.ActiveTasks;
        _standbyTasks = state.StandbyTasks;
        _warmupTasks = state.WarmupTasks;
        _processId = state.ProcessId;
        _userEndpoint = state.UserEndpoint;
        _clientTags = state.ClientTags;
        _taskOffsets = state.TaskOffsets;
        _taskEndOffsets = state.TaskEndOffsets;
        _endpointInformationEpoch = state.EndpointInformationEpoch;
        _steadyRequestCache.Invalidate();
    }

    private StreamsGroupHeartbeatRequest CreateJoinRequest(bool shutdownApplication)
    {
        return new()
        {
            GroupId = GroupId,
            MemberId = _memberId,
            MemberEpoch = 0,
            EndpointInformationEpoch = _endpointInformationEpoch,
            InstanceId = InstanceId,
            RackId = _options.RackId,
            RebalanceTimeoutMs = checked((int)_options.RebalanceTimeout.TotalMilliseconds),
            Topology = _topology,
            ActiveTasks = [],
            StandbyTasks = [],
            WarmupTasks = [],
            ProcessId = _processId,
            UserEndpoint = _userEndpoint,
            ClientTags = _clientTags,
            TaskOffsets = _taskOffsets,
            TaskEndOffsets = _taskEndOffsets,
            ShutdownApplication = shutdownApplication
        };
    }

    private StreamsGroupHeartbeatRequest CreateRecoveryRequest(
        bool rejoin,
        bool shutdownApplication)
    {
        return rejoin || _memberEpoch <= 0
            ? CreateJoinRequest(shutdownApplication)
            : CreateFullRequest(shutdownApplication);
    }

    private StreamsGroupHeartbeatRequest CreateDeltaRequest(StreamsGroupMemberUpdate update)
    {
        return new()
        {
            GroupId = GroupId,
            MemberId = _memberId,
            MemberEpoch = _memberEpoch,
            EndpointInformationEpoch = update.EndpointInformationEpoch,
            InstanceId = InstanceId,
            ActiveTasks = update.ActiveTasks is null ? null : _activeTasks,
            StandbyTasks = update.StandbyTasks is null ? null : _standbyTasks,
            WarmupTasks = update.WarmupTasks is null ? null : _warmupTasks,
            ProcessId = update.ProcessId,
            UserEndpoint = update.UserEndpoint is null ? null : _userEndpoint,
            ClientTags = update.ClientTags is null ? null : _clientTags,
            TaskOffsets = update.TaskOffsets is null ? null : _taskOffsets,
            TaskEndOffsets = update.TaskEndOffsets is null ? null : _taskEndOffsets,
            ShutdownApplication = update.ShutdownApplication
        };
    }

    private StreamsGroupHeartbeatRequest CreateOffsetRequest()
    {
        return new()
        {
            GroupId = GroupId,
            MemberId = _memberId,
            MemberEpoch = _memberEpoch,
            EndpointInformationEpoch = _endpointInformationEpoch,
            InstanceId = InstanceId,
            TaskOffsets = _taskOffsets,
            TaskEndOffsets = _taskEndOffsets
        };
    }

    private StreamsGroupHeartbeatRequest CreateFullRequest(bool shutdownApplication)
    {
        return new()
        {
            GroupId = GroupId,
            MemberId = _memberId,
            MemberEpoch = _memberEpoch,
            EndpointInformationEpoch = _endpointInformationEpoch,
            InstanceId = InstanceId,
            RackId = _options.RackId,
            RebalanceTimeoutMs = checked((int)_options.RebalanceTimeout.TotalMilliseconds),
            ActiveTasks = _activeTasks,
            StandbyTasks = _standbyTasks,
            WarmupTasks = _warmupTasks,
            ProcessId = _processId,
            UserEndpoint = _userEndpoint,
            ClientTags = _clientTags,
            TaskOffsets = _taskOffsets,
            TaskEndOffsets = _taskEndOffsets,
            ShutdownApplication = shutdownApplication
        };
    }

    internal StreamsGroupHeartbeatRequest GetOrCreateSteadyRequest()
    {
        return _steadyRequestCache.Get(
            GroupId,
            _memberId,
            _memberEpoch,
            _endpointInformationEpoch,
            InstanceId);
    }

    private bool QueueHeartbeat()
    {
        if (Volatile.Read(ref _closeRequested) != 0 ||
            Volatile.Read(ref _heartbeatsSuspendedForTesting) != 0)
        {
            return false;
        }

        if (_commands.Writer.TryWrite(MemberCommand.Heartbeat))
        {
            return true;
        }

        try
        {
            if (Volatile.Read(ref _closeRequested) == 0)
            {
                ScheduleHeartbeat();
            }
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
            // DisposeAsync can release the timer after the callback's close check.
        }

        return false;
    }

    private void ScheduleHeartbeat()
    {
        if (Volatile.Read(ref _heartbeatsSuspendedForTesting) == 0)
        {
            _heartbeatTimer.Change(Math.Max(_heartbeatIntervalMs, 1), Timeout.Infinite);
        }
    }

    private void ThrowIfClosed()
    {
        if (Volatile.Read(ref _closeRequested) != 0)
        {
            throw new ObjectDisposedException(nameof(StreamsGroupMember));
        }
    }

    private void ThrowIfNotInitialized()
    {
        if (!_initialized)
        {
            throw new InvalidOperationException(
                "The Streams group member is not initialized. Call InitializeAsync() before joining.");
        }
    }

    private static StreamsGroupHeartbeatTopology MapTopology(StreamsGroupTopology source)
    {
        var subtopologies = new StreamsGroupHeartbeatSubtopology[source.Subtopologies.Count];
        for (int i = 0; i < subtopologies.Length; i++)
        {
            StreamsGroupSubtopology item = source.Subtopologies[i];
            subtopologies[i] = new StreamsGroupHeartbeatSubtopology
            {
                SubtopologyId = item.SubtopologyId,
                SourceTopics = Copy(item.SourceTopics),
                SourceTopicRegex = Copy(item.SourceTopicRegex),
                StateChangelogTopics = MapTopicInfo(item.StateChangelogTopics),
                RepartitionSinkTopics = Copy(item.RepartitionSinkTopics),
                RepartitionSourceTopics = MapTopicInfo(item.RepartitionSourceTopics),
                CopartitionGroups = MapCopartitionGroups(item.CopartitionGroups)
            };
        }

        return new StreamsGroupHeartbeatTopology { Epoch = source.Epoch, Subtopologies = subtopologies };
    }

    private static StreamsTopologyDescriptionData MapTopologyDescription(
        Admin.StreamsGroupTopologyDescription source)
    {
        var subtopologies = new StreamsTopologyDescriptionSubtopologyData[source.Subtopologies.Count];
        for (int i = 0; i < subtopologies.Length; i++)
        {
            Admin.StreamsGroupTopologyDescriptionSubtopology item = source.Subtopologies[i];
            var nodes = new StreamsTopologyDescriptionNodeData[item.Nodes.Count];
            for (int j = 0; j < nodes.Length; j++)
            {
                nodes[j] = MapTopologyNode(item.Nodes[j]);
            }

            subtopologies[i] = new StreamsTopologyDescriptionSubtopologyData
            {
                SubtopologyId = item.SubtopologyId,
                Nodes = nodes
            };
        }

        var globalStores = new StreamsTopologyDescriptionGlobalStoreData[source.GlobalStores.Count];
        for (int i = 0; i < globalStores.Length; i++)
        {
            Admin.StreamsGroupGlobalStore item = source.GlobalStores[i];
            globalStores[i] = new StreamsTopologyDescriptionGlobalStoreData
            {
                Source = MapTopologyNode(item.Source),
                Processor = MapTopologyNode(item.Processor)
            };
        }

        return new StreamsTopologyDescriptionData { Subtopologies = subtopologies, GlobalStores = globalStores };
    }

    private static StreamsTopologyDescriptionNodeData MapTopologyNode(Admin.StreamsGroupTopologyNode source)
    {
        return new()
        {
            Name = source.Name,
            NodeType = (sbyte)source.NodeType,
            SourceTopics = Copy(source.SourceTopics),
            SinkTopic = source.SinkTopic,
            Stores = Copy(source.Stores),
            Successors = Copy(source.Successors)
        };
    }

    private static StreamsGroupHeartbeatTopicInfo[] MapTopicInfo(IReadOnlyList<StreamsGroupTopicInfo> source)
    {
        var result = new StreamsGroupHeartbeatTopicInfo[source.Count];
        for (int i = 0; i < result.Length; i++)
        {
            StreamsGroupTopicInfo item = source[i];
            result[i] = new StreamsGroupHeartbeatTopicInfo
            {
                Name = item.Name,
                Partitions = item.Partitions,
                ReplicationFactor = item.ReplicationFactor,
                TopicConfigs = MapKeyValues(item.TopicConfigs)
            };
        }

        return result;
    }

    private static StreamsGroupHeartbeatCopartitionGroup[] MapCopartitionGroups(
        IReadOnlyList<StreamsGroupCopartitionGroup> source)
    {
        var result = new StreamsGroupHeartbeatCopartitionGroup[source.Count];
        for (int i = 0; i < result.Length; i++)
        {
            StreamsGroupCopartitionGroup item = source[i];
            result[i] = new StreamsGroupHeartbeatCopartitionGroup
            {
                SourceTopics = Copy(item.SourceTopics),
                SourceTopicRegex = Copy(item.SourceTopicRegex),
                RepartitionSourceTopics = Copy(item.RepartitionSourceTopics)
            };
        }

        return result;
    }

    private static StreamsGroupHeartbeatTaskIds[] MapTaskSets(IReadOnlyList<StreamsGroupTaskSet> source)
    {
        var result = new StreamsGroupHeartbeatTaskIds[source.Count];
        for (int i = 0; i < result.Length; i++)
        {
            StreamsGroupTaskSet item = source[i];
            result[i] = new StreamsGroupHeartbeatTaskIds
            {
                SubtopologyId = item.SubtopologyId,
                Partitions = Copy(item.Partitions)
            };
        }

        return result;
    }

    private static StreamsGroupTaskSet[] MapTaskSets(IReadOnlyList<StreamsGroupHeartbeatTaskIds> source)
    {
        var result = new StreamsGroupTaskSet[source.Count];
        for (int i = 0; i < result.Length; i++)
        {
            StreamsGroupHeartbeatTaskIds item = source[i];
            result[i] = new StreamsGroupTaskSet
            {
                SubtopologyId = item.SubtopologyId,
                Partitions = Copy(item.Partitions)
            };
        }

        return result;
    }

    private static StreamsGroupHeartbeatTaskOffset[] MapTaskOffsets(
        IReadOnlyList<StreamsGroupTaskOffset> source)
    {
        var result = new StreamsGroupHeartbeatTaskOffset[source.Count];
        for (int i = 0; i < result.Length; i++)
        {
            StreamsGroupTaskOffset item = source[i];
            result[i] = new StreamsGroupHeartbeatTaskOffset
            {
                SubtopologyId = item.SubtopologyId,
                Partition = item.Partition,
                Offset = item.Offset
            };
        }

        return result;
    }

    private static StreamsGroupHeartbeatKeyValue[] MapKeyValues(IReadOnlyList<StreamsGroupKeyValue> source)
    {
        var result = new StreamsGroupHeartbeatKeyValue[source.Count];
        for (int i = 0; i < result.Length; i++)
        {
            StreamsGroupKeyValue item = source[i];
            result[i] = new StreamsGroupHeartbeatKeyValue { Key = item.Key, Value = item.Value };
        }

        return result;
    }

    private static StreamsGroupHeartbeatEndpoint MapEndpoint(StreamsGroupEndpoint source)
    {
        return new()
        {
            Host = source.Host,
            Port = source.Port
        };
    }

    private static StreamsGroupStatus[] MapStatus(IReadOnlyList<StreamsGroupHeartbeatStatus> source)
    {
        var result = new StreamsGroupStatus[source.Count];
        for (int i = 0; i < result.Length; i++)
        {
            StreamsGroupHeartbeatStatus item = source[i];
            result[i] = new StreamsGroupStatus
            {
                StatusCode = item.StatusCode,
                StatusDetail = item.StatusDetail
            };
        }

        return result;
    }

    private static StreamsGroupEndpointAssignment[] MapEndpointAssignments(
        IReadOnlyList<StreamsGroupHeartbeatEndpointPartitions> source)
    {
        var result = new StreamsGroupEndpointAssignment[source.Count];
        for (int i = 0; i < result.Length; i++)
        {
            StreamsGroupHeartbeatEndpointPartitions item = source[i];
            result[i] = new StreamsGroupEndpointAssignment
            {
                UserEndpoint = new StreamsGroupEndpoint
                {
                    Host = item.UserEndpoint.Host,
                    Port = item.UserEndpoint.Port
                },
                ActivePartitions = MapTopicPartitions(item.ActivePartitions),
                StandbyPartitions = MapTopicPartitions(item.StandbyPartitions)
            };
        }

        return result;
    }

    private static StreamsGroupTopicPartitions[] MapTopicPartitions(
        IReadOnlyList<StreamsGroupHeartbeatTopicPartitions> source)
    {
        var result = new StreamsGroupTopicPartitions[source.Count];
        for (int i = 0; i < result.Length; i++)
        {
            StreamsGroupHeartbeatTopicPartitions item = source[i];
            result[i] = new StreamsGroupTopicPartitions
            {
                Topic = item.Topic,
                Partitions = Copy(item.Partitions)
            };
        }

        return result;
    }

    private static T[] Copy<T>(IReadOnlyList<T> source)
    {
        if (source.Count == 0)
        {
            return [];
        }

        var result = new T[source.Count];
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = source[i];
        }

        return result;
    }

    private readonly record struct OperationState(
        StreamsGroupHeartbeatTopology? Topology,
        StreamsTopologyDescriptionData? TopologyDescription,
        IReadOnlyList<StreamsGroupHeartbeatTaskIds>? ActiveTasks,
        IReadOnlyList<StreamsGroupHeartbeatTaskIds>? StandbyTasks,
        IReadOnlyList<StreamsGroupHeartbeatTaskIds>? WarmupTasks,
        string? ProcessId,
        StreamsGroupHeartbeatEndpoint? UserEndpoint,
        IReadOnlyList<StreamsGroupHeartbeatKeyValue>? ClientTags,
        IReadOnlyList<StreamsGroupHeartbeatTaskOffset>? TaskOffsets,
        IReadOnlyList<StreamsGroupHeartbeatTaskOffset>? TaskEndOffsets,
        int EndpointInformationEpoch);

    private sealed record TopologyDescriptionPublication(Task Task, CancellationTokenSource Cancellation);

    private sealed class AmbiguousHeartbeatException(Exception innerException) : Exception(
        "StreamsGroupHeartbeat completion is ambiguous.",
        innerException);

    private enum MemberCommandKind : byte
    {
        Heartbeat,
        Join,
        Update,
        ReportOffsets,
        Close
    }

    private sealed class MemberCommand
    {
        internal static readonly MemberCommand Heartbeat = new(MemberCommandKind.Heartbeat);

        private MemberCommand(MemberCommandKind kind)
        {
            Kind = kind;
        }

        internal MemberCommandKind Kind
        {
            get;
        }
        internal StreamsGroupMemberUpdate? Update
        {
            get; init;
        }
        internal StreamsGroupTaskOffsetReport? OffsetReport
        {
            get; init;
        }
        internal StreamsGroupCloseOptions? CloseOptions
        {
            get; init;
        }
        internal CancellationToken CancellationToken
        {
            get; set;
        }
        internal TaskCompletionSource<StreamsGroupHeartbeatResult?> Completion
        {
            get;
        } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        internal static MemberCommand Join(StreamsGroupMemberUpdate update)
        {
            return new(MemberCommandKind.Join)
            {
                Update = update
            };
        }

        internal static MemberCommand ForUpdate(StreamsGroupMemberUpdate update)
        {
            return new(MemberCommandKind.Update)
            {
                Update = update
            };
        }

        internal static MemberCommand ReportOffsets(StreamsGroupTaskOffsetReport report)
        {
            return new(MemberCommandKind.ReportOffsets)
            {
                OffsetReport = report
            };
        }

        internal static MemberCommand Close(StreamsGroupCloseOptions options)
        {
            return new(MemberCommandKind.Close)
            {
                CloseOptions = options
            };
        }
    }
}
