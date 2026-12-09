using Dekaf.Streams;

namespace Dekaf.Testing;

public sealed partial class InMemoryStreamsGroupMember
{
    // Latest values this member reported. An update leaves a value unchanged when it is null.
    private string _processId = string.Empty;
    private StreamsGroupEndpoint? _userEndpoint;
    private IReadOnlyList<StreamsGroupKeyValue> _clientTags = [];
    private IReadOnlyList<StreamsGroupTaskOffset> _taskOffsets = [];
    private IReadOnlyList<StreamsGroupTaskOffset> _taskEndOffsets = [];
    private int _topologyEpoch;

    private void RecordDescribedState(StreamsGroupMemberUpdate update)
    {
        _processId = update.ProcessId ?? _processId;
        _userEndpoint = update.UserEndpoint ?? _userEndpoint;
        _clientTags = update.ClientTags ?? _clientTags;
        _taskOffsets = update.TaskOffsets ?? _taskOffsets;
        _taskEndOffsets = update.TaskEndOffsets ?? _taskEndOffsets;
        _topologyEpoch = update.Topology?.Epoch ?? _topologyEpoch;
    }

    /// <summary>Describes this member for the admin client. Called under the group lock.</summary>
    internal Admin.StreamsGroupMemberDescription Describe()
    {
        // The in-memory assignor moves tasks at once, so the target is always the current assignment.
        Admin.StreamsGroupMemberAssignment assignment = DescribeAssignment(_snapshot.Assignment);
        return new Admin.StreamsGroupMemberDescription
        {
            MemberId = _snapshot.MemberId!,
            MemberEpoch = _snapshot.MemberEpoch,
            InstanceId = _options.InstanceId,
            RackId = _options.RackId,
            ClientId = string.Empty,
            ClientHost = string.Empty,
            TopologyEpoch = _topologyEpoch,
            ProcessId = _processId,
            UserEndpoint = _userEndpoint is null
                ? null
                : new Admin.StreamsGroupEndpoint { Host = _userEndpoint.Host, Port = _userEndpoint.Port },
            ClientTags = DescribeKeyValues(_clientTags),
            TaskOffsets = DescribeTaskOffsets(_taskOffsets),
            TaskEndOffsets = DescribeTaskOffsets(_taskEndOffsets),
            Assignment = assignment,
            TargetAssignment = assignment
        };
    }

    internal static Admin.StreamsGroupTopology? DescribeTopology(StreamsGroupTopology? topology)
    {
        return topology is null
            ? null
            : new Admin.StreamsGroupTopology
            {
                Epoch = topology.Epoch,
                Subtopologies = topology.Subtopologies.Select(static subtopology => new Admin.StreamsGroupSubtopology
                {
                    SubtopologyId = subtopology.SubtopologyId,
                    SourceTopics = subtopology.SourceTopics.ToArray(),
                    RepartitionSinkTopics = subtopology.RepartitionSinkTopics.ToArray(),
                    StateChangelogTopics = DescribeTopics(subtopology.StateChangelogTopics),
                    RepartitionSourceTopics = DescribeTopics(subtopology.RepartitionSourceTopics)
                }).ToArray()
            };
    }

    private static Admin.StreamsGroupTopicInfo[] DescribeTopics(IReadOnlyList<StreamsGroupTopicInfo> topics)
    {
        return topics.Select(static topic => new Admin.StreamsGroupTopicInfo
        {
            Name = topic.Name,
            Partitions = topic.Partitions,
            ReplicationFactor = topic.ReplicationFactor,
            TopicConfigs = DescribeKeyValues(topic.TopicConfigs)
        }).ToArray();
    }

    private static Admin.StreamsGroupKeyValue[] DescribeKeyValues(IReadOnlyList<StreamsGroupKeyValue> entries)
    {
        return entries.Select(static entry => new Admin.StreamsGroupKeyValue
        {
            Key = entry.Key,
            Value = entry.Value
        }).ToArray();
    }

    private static Admin.StreamsGroupTaskOffset[] DescribeTaskOffsets(IReadOnlyList<StreamsGroupTaskOffset> offsets)
    {
        return offsets.Select(static offset => new Admin.StreamsGroupTaskOffset
        {
            SubtopologyId = offset.SubtopologyId,
            Partition = offset.Partition,
            Offset = offset.Offset
        }).ToArray();
    }

    private static Admin.StreamsGroupMemberAssignment DescribeAssignment(StreamsGroupAssignment assignment)
    {
        return new Admin.StreamsGroupMemberAssignment
        {
            ActiveTasks = DescribeTasks(assignment.ActiveTasks),
            StandbyTasks = DescribeTasks(assignment.StandbyTasks),
            WarmupTasks = DescribeTasks(assignment.WarmupTasks)
        };
    }

    private static Admin.StreamsGroupTaskIds[] DescribeTasks(IReadOnlyList<StreamsGroupTaskSet> tasks)
    {
        return tasks.Select(static task => new Admin.StreamsGroupTaskIds
        {
            SubtopologyId = task.SubtopologyId,
            Partitions = task.Partitions.ToArray()
        }).ToArray();
    }
}
