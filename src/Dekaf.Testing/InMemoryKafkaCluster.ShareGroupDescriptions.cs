using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;

namespace Dekaf.Testing;

public sealed partial class InMemoryKafkaCluster
{
    internal ShareGroupDescription DescribeShareGroup(string groupId)
    {
        lock (_gate)
        {
            if (!ShareGroupExistsUnderLock(groupId))
            {
                throw new GroupException(
                    ErrorCode.GroupIdNotFound,
                    $"DescribeShareGroups failed for group '{groupId}': {ErrorCode.GroupIdNotFound}")
                {
                    GroupId = groupId
                };
            }

            int epoch = GetShareGroupEpochUnderLock(groupId);
            var members = new List<ShareGroupMemberDescription>();
            if (_shareGroupMembers.TryGetValue(groupId, out List<ShareGroupMemberRegistration>? registrations))
            {
                // Consumers that share a member ID are one member, whose latest subscription applies.
                var latest = new Dictionary<string, ShareGroupMemberRegistration>(StringComparer.Ordinal);
                foreach (ShareGroupMemberRegistration registration in registrations)
                {
                    latest[registration.MemberId] = registration;
                }

                foreach (ShareGroupMemberRegistration registration in latest.Values)
                {
                    members.Add(new ShareGroupMemberDescription
                    {
                        MemberId = registration.MemberId,
                        MemberEpoch = epoch,
                        ClientId = string.Empty,
                        ClientHost = string.Empty,
                        SubscribedTopicNames = registration.SubscribedTopics.ToArray(),
                        Assignment = GetShareAssignmentUnderLock(registration.SubscribedTopics)
                    });
                }
            }

            return new ShareGroupDescription
            {
                GroupId = groupId,
                GroupState = members.Count == 0 ? "Empty" : "Stable",
                GroupEpoch = epoch,
                AssignmentEpoch = epoch,
                Members = members
            };
        }
    }

    private bool ShareGroupExistsUnderLock(string groupId)
    {
        return _shareGroupEpochs.ContainsKey(groupId) || _shareGroupOffsets.ContainsKey(groupId) ||
            _shareRecords.ContainsKey(groupId);
    }

    // As on a broker, a group that only an offset change created is at epoch 1.
    private int GetShareGroupEpochUnderLock(string groupId)
    {
        return _shareGroupEpochs.GetValueOrDefault(groupId, 1);
    }

    // Every member reads all partitions of its topics, as InMemoryShareConsumer.Assignment reports.
    private List<TopicPartition> GetShareAssignmentUnderLock(string[] topics)
    {
        var assignment = new List<TopicPartition>();
        foreach (string topicName in topics)
        {
            if (!_topics.TryGetValue(topicName, out TopicState? topic))
            {
                continue;
            }

            for (int partition = 0; partition < topic.Partitions.Count; partition++)
            {
                assignment.Add(new TopicPartition(topicName, partition));
            }
        }

        return assignment;
    }
}
