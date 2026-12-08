namespace Dekaf.Streams;

/// <summary>
/// Participates in a Kafka Streams group without providing a Streams processing runtime.
/// </summary>
public interface IStreamsGroupMember : IInitializableKafkaClient, IAsyncDisposable
{
    /// <summary>Gets the configured group ID.</summary>
    string GroupId
    {
        get;
    }

    /// <summary>Gets the configured static member ID, or <see langword="null"/> for a dynamic member.</summary>
    string? InstanceId
    {
        get;
    }

    /// <summary>Gets the latest complete membership and assignment snapshot.</summary>
    StreamsGroupMemberSnapshot Snapshot
    {
        get;
    }

    /// <summary>Joins the group and publishes the member's initial state.</summary>
    ValueTask<StreamsGroupHeartbeatResult> JoinAsync(
        StreamsGroupMemberUpdate initialState,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Publishes changed member state. Nullable fields mean that the corresponding state did not change.
    /// </summary>
    ValueTask<StreamsGroupHeartbeatResult> UpdateAsync(
        StreamsGroupMemberUpdate update,
        CancellationToken cancellationToken = default);

    /// <summary>Reports current and end offsets for stateful tasks.</summary>
    ValueTask<StreamsGroupHeartbeatResult> ReportTaskOffsetsAsync(
        StreamsGroupTaskOffsetReport report,
        CancellationToken cancellationToken = default);

    /// <summary>Closes the member using Kafka's default dynamic/static membership behavior.</summary>
    ValueTask CloseAsync(CancellationToken cancellationToken = default);

    /// <summary>Closes the member using the specified group-membership behavior.</summary>
    ValueTask CloseAsync(
        StreamsGroupCloseOptions options,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Commits consumed offsets under a Streams group member's identity. Members created by
/// <c>KafkaClient.CreateStreamsGroupMember</c> implement it; call it through
/// <see cref="StreamsGroupMemberExtensions"/>.
/// </summary>
public interface IStreamsGroupOffsetCommitter
{
    /// <summary>
    /// Commits consumed offsets for the group under the member's ID and current member epoch, provided the
    /// member still holds the membership identified by <paramref name="membershipGeneration"/>.
    /// </summary>
    /// <remarks>
    /// Use this for offsets of partitions that belong to the member's assigned tasks when processing is
    /// not transactional. Transactional processing commits through
    /// <c>ITransaction.SendOffsetsToTransactionAsync</c> with a <c>ConsumerGroupMetadata</c> built from
    /// <see cref="IStreamsGroupMember.Snapshot"/> instead.
    /// <para>
    /// A fenced member rejoins by itself with a new, valid epoch, under which the coordinator would accept
    /// offsets for tasks the member no longer owns. Every attempt, including retries after a coordinator
    /// move or a transport failure, therefore checks that <see cref="StreamsGroupMemberSnapshot.MembershipGeneration"/>
    /// still equals <paramref name="membershipGeneration"/> and fails with a
    /// <see cref="Dekaf.Errors.GroupException"/> otherwise, as it does when the member is not joined or
    /// the coordinator rejects its epoch.
    /// </para>
    /// </remarks>
    /// <param name="offsets">The offsets to commit.</param>
    /// <param name="membershipGeneration">
    /// The <see cref="StreamsGroupMemberSnapshot.MembershipGeneration"/> under which the caller took
    /// ownership of the partitions.
    /// </param>
    /// <param name="cancellationToken">Cancels the commit.</param>
    ValueTask CommitOffsetsAsync(
        IEnumerable<TopicPartitionOffset> offsets,
        int membershipGeneration,
        CancellationToken cancellationToken = default);
}

/// <summary>Operations on <see cref="IStreamsGroupMember"/> that were added after the interface shipped.</summary>
public static class StreamsGroupMemberExtensions
{
    /// <summary>
    /// Commits consumed offsets under the membership the member holds when the call starts.
    /// Prefer the overload that takes the generation under which the partitions were taken: this one
    /// cannot tell whether the membership was lost before the call.
    /// </summary>
    /// <exception cref="NotSupportedException">The member implementation cannot commit offsets.</exception>
    public static ValueTask CommitOffsetsAsync(
        this IStreamsGroupMember member,
        IEnumerable<TopicPartitionOffset> offsets,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(member);
        return member.CommitOffsetsAsync(offsets, member.Snapshot.MembershipGeneration, cancellationToken);
    }

    /// <summary>
    /// Commits consumed offsets, provided the member still holds the membership identified by
    /// <paramref name="membershipGeneration"/>. See <see cref="IStreamsGroupOffsetCommitter.CommitOffsetsAsync"/>.
    /// </summary>
    /// <exception cref="NotSupportedException">The member implementation cannot commit offsets.</exception>
    public static ValueTask CommitOffsetsAsync(
        this IStreamsGroupMember member,
        IEnumerable<TopicPartitionOffset> offsets,
        int membershipGeneration,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(member);
        return member is IStreamsGroupOffsetCommitter committer
            ? committer.CommitOffsetsAsync(offsets, membershipGeneration, cancellationToken)
            : throw new NotSupportedException(
                $"{member.GetType().Name} does not implement {nameof(IStreamsGroupOffsetCommitter)}.");
    }
}

/// <summary>Configuration shared by all heartbeats from one Streams group member.</summary>
public sealed class StreamsGroupMemberOptions
{
    /// <summary>Gets the Streams group ID.</summary>
    public required string GroupId
    {
        get; init;
    }

    /// <summary>Gets the stable instance ID. A non-null value enables static membership.</summary>
    public string? InstanceId
    {
        get; init;
    }

    /// <summary>Gets the rack ID used by the group assignor.</summary>
    public string? RackId
    {
        get; init;
    }

    /// <summary>
    /// Gets the maximum time allowed for a rebalance. A join, update or offset report also retries a group
    /// coordinator that moved or is still loading for this long before it throws the coordinator's error.
    /// </summary>
    public TimeSpan RebalanceTimeout
    {
        get; init;
    } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets the listener told when the coordinator assigns, revokes or takes away tasks, or
    /// <see langword="null"/> to poll <see cref="IStreamsGroupMember.Snapshot"/> instead.
    /// </summary>
    public IStreamsGroupAssignmentListener? AssignmentListener
    {
        get; init;
    }
}

/// <summary>
/// Receives the task-assignment changes of a Streams group member, including those that background
/// heartbeats make.
/// </summary>
/// <remarks>
/// Callbacks run one at a time, in the order the changes happened, on a loop separate from the member's
/// heartbeats: a slow callback delays later callbacks but not heartbeats, and a callback may call the
/// member, for example <see cref="IStreamsGroupMember.UpdateAsync"/>. When one change both revokes and
/// assigns tasks, the revoke callback runs first. Each callback receives only the tasks that changed.
/// <para>
/// The member reports the tasks it owns to the coordinator only through
/// <see cref="StreamsGroupMemberUpdate.ActiveTasks"/> and the other task lists, never on its own, so a
/// revocation stays unacknowledged until the caller reports the reduced set. Do that from
/// <see cref="OnTasksRevokedAsync"/> once the revoked tasks are drained, or after it.
/// </para>
/// <para>
/// An exception thrown by a callback is logged and delivery continues. Closing the member drops changes not
/// yet delivered and cancels the token of the running callback.
/// </para>
/// </remarks>
public interface IStreamsGroupAssignmentListener
{
    /// <summary>Called when the coordinator assigns tasks to the member.</summary>
    /// <param name="tasks">The newly assigned active, standby and warmup tasks.</param>
    /// <param name="cancellationToken">Cancelled when the member closes.</param>
    ValueTask OnTasksAssignedAsync(StreamsGroupAssignment tasks, CancellationToken cancellationToken);

    /// <summary>
    /// Called when the coordinator revokes tasks from the member. The coordinator keeps them with this member
    /// until it reports the reduced task set through <see cref="IStreamsGroupMember.UpdateAsync"/>.
    /// </summary>
    /// <param name="tasks">The revoked active, standby and warmup tasks.</param>
    /// <param name="cancellationToken">Cancelled when the member closes.</param>
    ValueTask OnTasksRevokedAsync(StreamsGroupAssignment tasks, CancellationToken cancellationToken);

    /// <summary>
    /// Called when the member loses its membership (it was fenced, its session expired, or a rejoin failed)
    /// and with it every task. The tasks already belong to other members: discard their uncommitted work
    /// instead of committing it. Tasks assigned after the member rejoins arrive through
    /// <see cref="OnTasksAssignedAsync"/>.
    /// </summary>
    /// <param name="tasks">
    /// Every active, standby and warmup task the member held, including revoked tasks not yet reported as released.
    /// </param>
    /// <param name="cancellationToken">Cancelled when the member closes.</param>
    ValueTask OnTasksLostAsync(StreamsGroupAssignment tasks, CancellationToken cancellationToken);
}

/// <summary>A nullable state delta sent by a join or subsequent heartbeat.</summary>
public sealed class StreamsGroupMemberUpdate
{
    /// <summary>Gets the endpoint-information epoch.</summary>
    public int EndpointInformationEpoch
    {
        get; init;
    }

    /// <summary>Gets a changed topology, or <see langword="null"/> when unchanged.</summary>
    public StreamsGroupTopology? Topology
    {
        get; init;
    }

    /// <summary>Gets changed active tasks, or <see langword="null"/> when unchanged.</summary>
    public IReadOnlyList<StreamsGroupTaskSet>? ActiveTasks
    {
        get; init;
    }

    /// <summary>Gets changed standby tasks, or <see langword="null"/> when unchanged.</summary>
    public IReadOnlyList<StreamsGroupTaskSet>? StandbyTasks
    {
        get; init;
    }

    /// <summary>Gets changed warmup tasks, or <see langword="null"/> when unchanged.</summary>
    public IReadOnlyList<StreamsGroupTaskSet>? WarmupTasks
    {
        get; init;
    }

    /// <summary>Gets the process ID, or <see langword="null"/> when unchanged.</summary>
    public string? ProcessId
    {
        get; init;
    }

    /// <summary>Gets the interactive-query endpoint, or <see langword="null"/> when unchanged.</summary>
    public StreamsGroupEndpoint? UserEndpoint
    {
        get; init;
    }

    /// <summary>Gets changed client tags, or <see langword="null"/> when unchanged.</summary>
    public IReadOnlyList<StreamsGroupKeyValue>? ClientTags
    {
        get; init;
    }

    /// <summary>Gets changed task offsets, or <see langword="null"/> when unchanged.</summary>
    public IReadOnlyList<StreamsGroupTaskOffset>? TaskOffsets
    {
        get; init;
    }

    /// <summary>Gets changed task end offsets, or <see langword="null"/> when unchanged.</summary>
    public IReadOnlyList<StreamsGroupTaskOffset>? TaskEndOffsets
    {
        get; init;
    }

    /// <summary>Gets whether this heartbeat requests application-wide shutdown.</summary>
    public bool ShutdownApplication
    {
        get; init;
    }
}

/// <summary>Task offsets reported independently of other member-state changes.</summary>
public sealed class StreamsGroupTaskOffsetReport
{
    /// <summary>Gets the member's current task offsets.</summary>
    public required IReadOnlyList<StreamsGroupTaskOffset> TaskOffsets
    {
        get; init;
    }

    /// <summary>Gets the task end offsets used to calculate recovery lag.</summary>
    public required IReadOnlyList<StreamsGroupTaskOffset> TaskEndOffsets
    {
        get; init;
    }
}

/// <summary>The successful broker response to a Streams group heartbeat.</summary>
/// <remarks>Broker error responses surface as Kafka exceptions instead of successful results.</remarks>
public sealed class StreamsGroupHeartbeatResult
{
    /// <summary>Gets the broker throttle time.</summary>
    public TimeSpan ThrottleTime
    {
        get; init;
    }

    /// <summary>Gets the broker-assigned member ID.</summary>
    public required string MemberId
    {
        get; init;
    }

    /// <summary>Gets the current member epoch.</summary>
    public int MemberEpoch
    {
        get; init;
    }

    /// <summary>Gets the broker-directed heartbeat interval.</summary>
    public TimeSpan HeartbeatInterval
    {
        get; init;
    }

    /// <summary>Gets the maximum acceptable recovery lag, saturated to <see cref="int.MaxValue"/>.</summary>
    [Obsolete($"Kafka 4.4 reports a 64-bit lag. Use {nameof(AcceptableRecoveryLagOffsets)} instead.")]
    public int AcceptableRecoveryLag
    {
        get
        {
            return (int)Math.Min(AcceptableRecoveryLagOffsets, int.MaxValue);
        }
        init
        {
            AcceptableRecoveryLagOffsets = value;
        }
    }

    /// <summary>
    /// Gets the maximum number of offsets a client may lag and still count as caught up for an active task.
    /// </summary>
    /// <remarks>
    /// <c>-1</c> means the broker does not support this configuration. StreamsGroupHeartbeat v0 brokers
    /// report a 32-bit value; v1 (Kafka 4.4+) reports the full 64-bit value.
    /// </remarks>
    public long AcceptableRecoveryLagOffsets
    {
        get; init;
    }

    /// <summary>Gets the broker-directed task-offset reporting interval.</summary>
    public TimeSpan TaskOffsetInterval
    {
        get; init;
    }

    /// <summary>Gets status changes, or <see langword="null"/> when unchanged.</summary>
    public IReadOnlyList<StreamsGroupStatus>? Status
    {
        get; init;
    }

    /// <summary>Gets changed active tasks, or <see langword="null"/> when unchanged.</summary>
    public IReadOnlyList<StreamsGroupTaskSet>? ActiveTasks
    {
        get; init;
    }

    /// <summary>Gets changed standby tasks, or <see langword="null"/> when unchanged.</summary>
    public IReadOnlyList<StreamsGroupTaskSet>? StandbyTasks
    {
        get; init;
    }

    /// <summary>Gets changed warmup tasks, or <see langword="null"/> when unchanged.</summary>
    public IReadOnlyList<StreamsGroupTaskSet>? WarmupTasks
    {
        get; init;
    }

    /// <summary>Gets the endpoint-information epoch.</summary>
    public int EndpointInformationEpoch
    {
        get; init;
    }

    /// <summary>Gets endpoint partition changes, or <see langword="null"/> when unchanged.</summary>
    public IReadOnlyList<StreamsGroupEndpointAssignment>? PartitionsByUserEndpoint
    {
        get; init;
    }

    /// <summary>
    /// Gets whether the coordinator lacks an up-to-date topology description for the group (KIP-1331).
    /// </summary>
    /// <remarks>
    /// The member publishes <see cref="StreamsGroupTopology.Description"/> when one was supplied.
    /// StreamsGroupHeartbeat v0 brokers always report <see langword="false"/>.
    /// </remarks>
    public bool TopologyDescriptionRequired
    {
        get; init;
    }
}

/// <summary>A complete point-in-time membership snapshot.</summary>
public sealed class StreamsGroupMemberSnapshot
{
    /// <summary>Gets whether the member has joined its group.</summary>
    public bool IsJoined
    {
        get; init;
    }

    /// <summary>Gets whether the member has been closed.</summary>
    public bool IsClosed
    {
        get; init;
    }

    /// <summary>Gets the member ID, or <see langword="null"/> before the first successful join.</summary>
    public string? MemberId
    {
        get; init;
    }

    /// <summary>Gets the current member epoch.</summary>
    public int MemberEpoch
    {
        get; init;
    }

    /// <summary>
    /// Gets a counter that increases each time the member loses its membership: it was fenced, its
    /// session expired, or a rejoin failed.
    /// </summary>
    /// <remarks>
    /// The member rejoins on its own after fencing, with an empty assignment and a valid new epoch, so
    /// neither tells a caller that tasks were lost rather than revoked. Tasks held under an earlier
    /// generation belong to other members now: discard their uncommitted work instead of committing it.
    /// </remarks>
    public int MembershipGeneration
    {
        get; init;
    }

    /// <summary>Gets the current assignment.</summary>
    public required StreamsGroupAssignment Assignment
    {
        get; init;
    }

    /// <summary>Gets the current endpoint-information epoch.</summary>
    public int EndpointInformationEpoch
    {
        get; init;
    }

    /// <summary>Gets the latest endpoint partition snapshot.</summary>
    public required IReadOnlyList<StreamsGroupEndpointAssignment> PartitionsByUserEndpoint
    {
        get; init;
    }

    /// <summary>Gets the latest member statuses.</summary>
    public required IReadOnlyList<StreamsGroupStatus> Status
    {
        get; init;
    }

    /// <summary>Gets the broker-directed heartbeat interval.</summary>
    public TimeSpan HeartbeatInterval
    {
        get; init;
    }

    /// <summary>Gets the maximum acceptable recovery lag, saturated to <see cref="int.MaxValue"/>.</summary>
    [Obsolete($"Kafka 4.4 reports a 64-bit lag. Use {nameof(AcceptableRecoveryLagOffsets)} instead.")]
    public int AcceptableRecoveryLag
    {
        get
        {
            return (int)Math.Min(AcceptableRecoveryLagOffsets, int.MaxValue);
        }
        init
        {
            AcceptableRecoveryLagOffsets = value;
        }
    }

    /// <summary>
    /// Gets the maximum number of offsets a client may lag and still count as caught up for an active task.
    /// </summary>
    /// <remarks>
    /// <c>-1</c> means the broker does not support this configuration. StreamsGroupHeartbeat v0 brokers
    /// report a 32-bit value; v1 (Kafka 4.4+) reports the full 64-bit value.
    /// </remarks>
    public long AcceptableRecoveryLagOffsets
    {
        get; init;
    }

    /// <summary>Gets the broker-directed task-offset reporting interval.</summary>
    public TimeSpan TaskOffsetInterval
    {
        get; init;
    }
}

/// <summary>A complete active, standby, and warmup task assignment.</summary>
public sealed class StreamsGroupAssignment
{
    /// <summary>Gets active task partitions.</summary>
    public required IReadOnlyList<StreamsGroupTaskSet> ActiveTasks
    {
        get; init;
    }

    /// <summary>Gets standby task partitions.</summary>
    public required IReadOnlyList<StreamsGroupTaskSet> StandbyTasks
    {
        get; init;
    }

    /// <summary>Gets warmup task partitions.</summary>
    public required IReadOnlyList<StreamsGroupTaskSet> WarmupTasks
    {
        get; init;
    }
}

/// <summary>A Streams topology supplied to the group coordinator.</summary>
public sealed class StreamsGroupTopology
{
    /// <summary>Gets the topology epoch.</summary>
    public int Epoch
    {
        get; init;
    }

    /// <summary>Gets subtopologies in protocol index order.</summary>
    public required IReadOnlyList<StreamsGroupSubtopology> Subtopologies
    {
        get; init;
    }

    /// <summary>
    /// Gets the processing-graph description of this topology epoch, or <see langword="null"/> to never publish one.
    /// </summary>
    /// <remarks>
    /// Supplying a description opts in to KIP-1331 publication: when a heartbeat reports
    /// <see cref="StreamsGroupHeartbeatResult.TopologyDescriptionRequired"/>, the member sends it to the
    /// coordinator with StreamsGroupTopologyDescriptionUpdate (Kafka 4.4+) in the background, without
    /// delaying heartbeats. Retriable failures are retried; other failures end the attempt until the
    /// coordinator requests the description again. A new topology, leaving the group, or closing the
    /// member cancels an in-flight publication.
    /// </remarks>
    public Admin.StreamsGroupTopologyDescription? Description
    {
        get; init;
    }
}

/// <summary>A subtopology and its external/internal topic metadata.</summary>
public sealed class StreamsGroupSubtopology
{
    /// <summary>Gets the subtopology ID.</summary>
    public required string SubtopologyId
    {
        get; init;
    }

    /// <summary>Gets source topic names.</summary>
    public required IReadOnlyList<string> SourceTopics
    {
        get; init;
    }

    /// <summary>Gets source topic regular expressions.</summary>
    public required IReadOnlyList<string> SourceTopicRegex
    {
        get; init;
    }

    /// <summary>Gets state changelog topic definitions.</summary>
    public required IReadOnlyList<StreamsGroupTopicInfo> StateChangelogTopics
    {
        get; init;
    }

    /// <summary>Gets repartition sink topic names.</summary>
    public required IReadOnlyList<string> RepartitionSinkTopics
    {
        get; init;
    }

    /// <summary>Gets repartition source topic definitions.</summary>
    public required IReadOnlyList<StreamsGroupTopicInfo> RepartitionSourceTopics
    {
        get; init;
    }

    /// <summary>Gets copartition constraints whose indexes refer to the preceding topic lists.</summary>
    public required IReadOnlyList<StreamsGroupCopartitionGroup> CopartitionGroups
    {
        get; init;
    }
}

/// <summary>Topic metadata used by a Streams topology.</summary>
public sealed class StreamsGroupTopicInfo
{
    /// <summary>Gets the topic name.</summary>
    public required string Name
    {
        get; init;
    }

    /// <summary>Gets the requested partition count.</summary>
    public int Partitions
    {
        get; init;
    }

    /// <summary>Gets the requested replication factor.</summary>
    public short ReplicationFactor
    {
        get; init;
    }

    /// <summary>Gets topic configuration entries.</summary>
    public required IReadOnlyList<StreamsGroupKeyValue> TopicConfigs
    {
        get; init;
    }
}

/// <summary>Indexes of topics that must have the same partition count.</summary>
public sealed class StreamsGroupCopartitionGroup
{
    /// <summary>Gets indexes into <see cref="StreamsGroupSubtopology.SourceTopics"/>.</summary>
    public required IReadOnlyList<short> SourceTopics
    {
        get; init;
    }

    /// <summary>Gets indexes into <see cref="StreamsGroupSubtopology.SourceTopicRegex"/>.</summary>
    public required IReadOnlyList<short> SourceTopicRegex
    {
        get; init;
    }

    /// <summary>Gets indexes into <see cref="StreamsGroupSubtopology.RepartitionSourceTopics"/>.</summary>
    public required IReadOnlyList<short> RepartitionSourceTopics
    {
        get; init;
    }
}

/// <summary>A client tag or topic configuration entry.</summary>
public sealed class StreamsGroupKeyValue
{
    /// <summary>Gets the entry key.</summary>
    public required string Key
    {
        get; init;
    }

    /// <summary>Gets the entry value.</summary>
    public required string Value
    {
        get; init;
    }
}

/// <summary>An interactive-query endpoint.</summary>
public sealed class StreamsGroupEndpoint
{
    /// <summary>Gets the endpoint host.</summary>
    public required string Host
    {
        get; init;
    }

    /// <summary>Gets the endpoint port.</summary>
    public ushort Port
    {
        get; init;
    }
}

/// <summary>A task offset identified by subtopology and partition.</summary>
public sealed class StreamsGroupTaskOffset
{
    /// <summary>Gets the subtopology ID.</summary>
    public required string SubtopologyId
    {
        get; init;
    }

    /// <summary>Gets the task partition.</summary>
    public int Partition
    {
        get; init;
    }

    /// <summary>Gets the cumulative changelog offset.</summary>
    public long Offset
    {
        get; init;
    }
}

/// <summary>Task partitions grouped by subtopology.</summary>
public sealed class StreamsGroupTaskSet
{
    /// <summary>Gets the subtopology ID.</summary>
    public required string SubtopologyId
    {
        get; init;
    }

    /// <summary>Gets task partitions within the subtopology.</summary>
    public required IReadOnlyList<int> Partitions
    {
        get; init;
    }
}

/// <summary>A member status returned by the group coordinator.</summary>
public sealed class StreamsGroupStatus
{
    /// <summary>Gets the protocol-defined status code.</summary>
    /// <remarks>Codes newer than this client remain available as raw values.</remarks>
    public sbyte StatusCode
    {
        get; init;
    }

    /// <summary>Gets <see cref="StatusCode"/> as a named value.</summary>
    public StreamsGroupStatusCode Code => (StreamsGroupStatusCode)StatusCode;

    /// <summary>Gets the status detail.</summary>
    public required string StatusDetail
    {
        get; init;
    }
}

/// <summary>Status codes the group coordinator reports in <see cref="StreamsGroupStatus"/>.</summary>
public enum StreamsGroupStatusCode : sbyte
{
    /// <summary>The supplied topology epoch is lower than the group's topology epoch.</summary>
    StaleTopology = 0,

    /// <summary>
    /// One or more source topics are missing, or a source topic regex matches no topic.
    /// <see cref="StreamsGroupStatus.StatusDetail"/> names the topics.
    /// </summary>
    MissingSourceTopics = 1,

    /// <summary>
    /// Copartitioned or changelog topics have inconsistent partition counts.
    /// <see cref="StreamsGroupStatus.StatusDetail"/> names the topics.
    /// </summary>
    IncorrectlyPartitionedTopics = 2,

    /// <summary>
    /// One or more internal topics are missing. The coordinator tries to create them and reports
    /// creation errors in <see cref="StreamsGroupStatus.StatusDetail"/>.
    /// </summary>
    MissingInternalTopics = 3,

    /// <summary>A client requested shutdown of the whole application.</summary>
    ShutdownApplication = 4,

    /// <summary>No assignment was provided because the assignment computation was delayed.</summary>
    AssignmentDelayed = 5,

    /// <summary>
    /// Client tags required for rack-aware standby task assignment are missing. Send them through
    /// <see cref="StreamsGroupMemberUpdate.ClientTags"/>. Brokers report this code only to
    /// StreamsGroupHeartbeat v1 clients (Kafka 4.4+).
    /// </summary>
    MissingClientTags = 6
}

/// <summary>Topic partitions routed to one interactive-query endpoint.</summary>
public sealed class StreamsGroupEndpointAssignment
{
    /// <summary>Gets the interactive-query endpoint.</summary>
    public required StreamsGroupEndpoint UserEndpoint
    {
        get; init;
    }

    /// <summary>Gets active topic partitions routed to the endpoint.</summary>
    public required IReadOnlyList<StreamsGroupTopicPartitions> ActivePartitions
    {
        get; init;
    }

    /// <summary>Gets standby topic partitions routed to the endpoint.</summary>
    public required IReadOnlyList<StreamsGroupTopicPartitions> StandbyPartitions
    {
        get; init;
    }
}

/// <summary>Partitions grouped by topic name.</summary>
public sealed class StreamsGroupTopicPartitions
{
    /// <summary>Gets the topic name.</summary>
    public required string Topic
    {
        get; init;
    }

    /// <summary>Gets partitions for the topic.</summary>
    public required IReadOnlyList<int> Partitions
    {
        get; init;
    }
}

/// <summary>Specifies how close affects Streams-group membership.</summary>
public enum StreamsGroupMembershipOperation
{
    /// <summary>Dynamic members leave; static members retain membership.</summary>
    Default,

    /// <summary>Permanently leaves the group, including static membership.</summary>
    LeaveGroup,

    /// <summary>Stops without a terminal heartbeat; membership remains until session expiry.</summary>
    RemainInGroup
}

/// <summary>Options controlling Streams group member shutdown.</summary>
public sealed class StreamsGroupCloseOptions
{
    /// <summary>Gets how close affects group membership.</summary>
    public StreamsGroupMembershipOperation GroupMembershipOperation
    {
        get; init;
    } =
        StreamsGroupMembershipOperation.Default;

    /// <summary>Gets whether the terminal heartbeat requests application-wide shutdown.</summary>
    public bool ShutdownApplication
    {
        get; init;
    }
}
