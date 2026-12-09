using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Streams;

namespace Dekaf.Testing;

public sealed partial class InMemoryKafkaCluster
{
    private Dictionary<string, InMemoryStreamsGroup>? _streamsGroups;

    /// <summary>
    /// Returns the lock and membership of a group ID. The group exists for the admin client only once a member
    /// joined it or its offsets were altered.
    /// </summary>
    internal InMemoryStreamsGroup GetOrCreateStreamsGroup(string groupId)
    {
        lock (_gate)
        {
            _streamsGroups ??= new Dictionary<string, InMemoryStreamsGroup>(StringComparer.Ordinal);
            if (!_streamsGroups.TryGetValue(groupId, out InMemoryStreamsGroup? group))
            {
                group = new InMemoryStreamsGroup();
                _streamsGroups.Add(groupId, group);
            }

            return group;
        }
    }

    /// <summary>
    /// Publishes a membership or topology change to the admin operations. Called under the group lock, which
    /// is always taken before the cluster lock.
    /// </summary>
    internal void UpdateStreamsGroup(string groupId, InMemoryStreamsGroup group, StreamsGroupTopology? topology)
    {
        lock (_gate)
        {
            group.MemberCount = group.Members.Count;
            group.Topology = topology ?? group.Topology;
            (_streamsGroupIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(groupId);
        }
    }

    internal Admin.StreamsGroupDescription DescribeStreamsGroup(
        string groupId,
        Admin.StreamsGroupTopologyDescriptionStatus topologyDescriptionStatus)
    {
        InMemoryStreamsGroup group = GetOrCreateStreamsGroup(groupId);
        lock (group)
        {
            lock (_gate)
            {
                if (_streamsGroupIds?.Contains(groupId) != true)
                {
                    throw new GroupException(
                        ErrorCode.GroupIdNotFound,
                        $"DescribeStreamsGroups failed for group '{groupId}': {ErrorCode.GroupIdNotFound}")
                    {
                        GroupId = groupId
                    };
                }

                return new Admin.StreamsGroupDescription
                {
                    GroupId = groupId,
                    GroupState = HasConsumerOrStreamsGroupMembersUnderLock(groupId) ? "Stable" : "Empty",
                    GroupEpoch = group.Epoch,
                    AssignmentEpoch = group.Epoch,
                    Topology = InMemoryStreamsGroupMember.DescribeTopology(group.Topology),
                    Members = group.Members.Select(static member => member.Describe()).ToArray(),
                    TopologyDescriptionStatus = topologyDescriptionStatus
                };
            }
        }
    }

    private bool HasConsumerOrStreamsGroupMembersUnderLock(string groupId)
    {
        return HasConsumerGroupMembersUnderLock(groupId) ||
            (_streamsGroups?.TryGetValue(groupId, out InMemoryStreamsGroup? group) == true && group.MemberCount != 0);
    }

    // As on a broker, a group without members is subscribed to nothing. Source topic regexes are not matched.
    private bool IsStreamsGroupSubscribedUnderLock(string groupId, string topicName)
    {
        if (_streamsGroups?.TryGetValue(groupId, out InMemoryStreamsGroup? group) != true ||
            group!.MemberCount == 0 || group.Topology is not { } topology)
        {
            return false;
        }

        return topology.Subtopologies.Any(subtopology =>
            subtopology.SourceTopics.Contains(topicName, StringComparer.Ordinal) ||
            subtopology.RepartitionSourceTopics.Any(topic => topic.Name == topicName));
    }

    private void ResetStreamsGroupUnderLock(string groupId)
    {
        if (_streamsGroups?.TryGetValue(groupId, out InMemoryStreamsGroup? group) == true)
        {
            group.Topology = null;
            group.Epoch = 0;
        }
    }
}

/// <summary>
/// Membership and topology of one in-memory Streams group. The instance is also the lock shared by every
/// member of the group, so a rebalance can update all of their assignments atomically.
/// </summary>
internal sealed class InMemoryStreamsGroup
{
    /// <summary>Members that hold a place in the group, in join order.</summary>
    public List<InMemoryStreamsGroupMember> Members
    {
        get;
    } = [];

    /// <summary>Count of <see cref="Members"/> for admin operations, guarded by the cluster lock.</summary>
    public int MemberCount
    {
        get; set;
    }

    /// <summary>
    /// The most recent topology a member supplied. Written under the cluster lock, and cleared only while the
    /// group has no members, so a member can read it under the group lock.
    /// </summary>
    public StreamsGroupTopology? Topology
    {
        get; set;
    }

    /// <summary>
    /// At least the epoch of every member. Raised when a member leaves. Written under the group lock while the
    /// group has members, and reset under the cluster lock only while it has none.
    /// </summary>
    public int Epoch
    {
        get; set;
    }

    public int NextMemberNumber
    {
        get; set;
    }
}
