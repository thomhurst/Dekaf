using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;

namespace Dekaf.Testing;

public sealed partial class InMemoryKafkaCluster
{
    internal GroupDescription DescribeConsumerGroup(string groupId)
    {
        lock (_gate)
        {
            if (_classicGroupDescriptions?.TryGetValue(groupId, out ClassicGroupDescription? snapshot) == true)
            {
                var classicMembers = new MemberDescription[snapshot.Members.Count];
                for (int i = 0; i < classicMembers.Length; i++)
                {
                    ClassicGroupMemberDescription member = snapshot.Members[i];
                    classicMembers[i] = new MemberDescription
                    {
                        MemberId = member.MemberId,
                        GroupInstanceId = member.GroupInstanceId,
                        ClientId = member.ClientId,
                        ClientHost = member.ClientHost,
                        Assignment = member.Assignment?.ToArray()
                    };
                }

                return new GroupDescription
                {
                    GroupId = groupId,
                    ProtocolType = snapshot.ProtocolType,
                    ProtocolData = snapshot.ProtocolData,
                    State = snapshot.State,
                    CoordinatorId = snapshot.CoordinatorId,
                    AuthorizedOperations = snapshot.AuthorizedOperations ?? int.MinValue,
                    Members = classicMembers
                };
            }

            bool hasGeneration = _consumerGroupGenerations.TryGetValue(groupId, out int generation);
            if (!hasGeneration && !_consumerGroupOffsets.ContainsKey(groupId))
            {
                throw new GroupException(
                    ErrorCode.GroupIdNotFound,
                    $"DescribeConsumerGroups failed for group '{groupId}': {ErrorCode.GroupIdNotFound}: Group {groupId} not found.")
                {
                    GroupId = groupId
                };
            }

            string state = "Empty";
            var descriptions = new List<MemberDescription>();
            if (_consumerGroupMembers.TryGetValue(groupId, out Dictionary<string, ConsumerGroupMemberState>? members))
            {
                if (members.Count > 0)
                {
                    state = "Stable";
                }

                Dictionary<string, HashSet<TopicPartition>> assignments = BuildConsumerGroupAssignments(groupId);
                foreach ((string memberId, ConsumerGroupMemberState member) in members)
                {
                    descriptions.Add(new MemberDescription
                    {
                        MemberId = memberId,
                        GroupInstanceId = member.GroupInstanceId,
                        MemberEpoch = generation,
                        Assignment = assignments[memberId].ToArray()
                    });
                }
            }

            return new GroupDescription
            {
                GroupId = groupId,
                ProtocolType = hasGeneration ? "consumer" : "",
                State = state,
                CoordinatorId = 0,
                GroupEpoch = hasGeneration ? generation : null,
                AssignmentEpoch = hasGeneration ? generation : null,
                Members = descriptions
            };
        }
    }
}
