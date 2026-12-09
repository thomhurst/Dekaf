using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;

namespace Dekaf.Testing;

public sealed partial class InMemoryKafkaCluster
{
    // Registrations that the admin client removed and that have not joined again or left. A member
    // replaced by another consumer with the same identity is not included: it must not take its place back.
    private readonly HashSet<long> _removedConsumerGroupRegistrations = [];

    internal ConsumerGroupMemberIdentity[] SnapshotConsumerGroupMembers(string groupId)
    {
        lock (_gate)
        {
            ValidateConsumerGroupForMemberRemovalUnderLock(groupId);
            if (!_consumerGroupMembers.TryGetValue(groupId, out Dictionary<string, ConsumerGroupMemberState>? members))
            {
                if (_consumerGroupOffsets.ContainsKey(groupId) || _consumerGroupGenerations.ContainsKey(groupId))
                {
                    return [];
                }

                throw new GroupException(ErrorCode.GroupIdNotFound, $"Consumer group '{groupId}' does not exist.") { GroupId = groupId };
            }

            var snapshot = new ConsumerGroupMemberIdentity[members.Count];
            int index = 0;
            foreach (KeyValuePair<string, ConsumerGroupMemberState> entry in members)
            {
                snapshot[index++] = entry.Value.GroupInstanceId is { } instanceId
                    ? new ConsumerGroupMemberIdentity { GroupInstanceId = instanceId }
                    : new ConsumerGroupMemberIdentity { MemberId = entry.Key };
            }

            return snapshot;
        }
    }

    internal RemoveMembersFromConsumerGroupResult RemoveConsumerGroupMembers(
        string groupId, ConsumerGroupMemberIdentity[] requested)
    {
        lock (_gate)
        {
            ValidateConsumerGroupForMemberRemovalUnderLock(groupId);
            var results = new ConsumerGroupMemberRemovalResult[requested.Length];
            _consumerGroupMembers.TryGetValue(groupId, out Dictionary<string, ConsumerGroupMemberState>? members);
            // Consumer-group LeaveGroup resolves the entire request before evicting members.
            // A static and dynamic identity may refer to the same member in this snapshot.
            for (int index = 0; index < requested.Length; index++)
            {
                ConsumerGroupMemberIdentity identity = requested[index];
                string? memberId = identity.MemberId;
                if (identity.GroupInstanceId is { } instanceId)
                {
                    memberId = _staticConsumerGroupMembers?.GetValueOrDefault((groupId, instanceId));
                }

                results[index] = new ConsumerGroupMemberRemovalResult
                {
                    GroupInstanceId = identity.GroupInstanceId ?? string.Empty,
                    MemberId = memberId ?? string.Empty,
                    ErrorCode = memberId is not null && members is not null && members.ContainsKey(memberId)
                        ? ErrorCode.None : ErrorCode.UnknownMemberId
                };
            }

            bool changed = false;
            foreach (ConsumerGroupMemberRemovalResult result in results)
            {
                if (result.Succeeded && members!.Remove(result.MemberId, out ConsumerGroupMemberState member))
                {
                    changed = true;
                    _removedConsumerGroupRegistrations.Add(member.RegistrationId);
                    if (member.GroupInstanceId is { } removedInstance)
                    {
                        _staticConsumerGroupMembers!.Remove((groupId, removedInstance));
                    }
                }
            }

            if (changed)
            {
                if (members!.Count == 0)
                {
                    _consumerGroupMembers.Remove(groupId);
                    _consumerGroupGenerations[groupId] = 0;
                    // Wake an evicted consumer blocked waiting for records.
                    _recordsChanged.TrySetResult();
                }
                else
                {
                    _consumerGroupGenerations[groupId] = ++_nextConsumerGroupGeneration;
                    RefreshConsumerGroupOwnershipUnderLock(groupId);
                }
            }

            return new RemoveMembersFromConsumerGroupResult { GroupId = groupId, Members = results };
        }
    }

    /// <summary>
    /// Whether the admin client removed this registration and no other consumer took its identity since.
    /// </summary>
    internal bool CanRejoinConsumerGroup(string groupId, string memberId, string? groupInstanceId, long registrationId)
    {
        lock (_gate)
        {
            return _removedConsumerGroupRegistrations.Contains(registrationId) &&
                   !(_consumerGroupMembers.TryGetValue(groupId, out Dictionary<string, ConsumerGroupMemberState>? members) &&
                     members.ContainsKey(memberId)) &&
                   !(groupInstanceId is not null &&
                     _staticConsumerGroupMembers?.ContainsKey((groupId, groupInstanceId)) == true);
        }
    }

    /// <summary>Joins a removed member again, unless <see cref="CanRejoinConsumerGroup"/> is false.</summary>
    internal bool TryRejoinConsumerGroup(
        string groupId,
        string memberId,
        string? groupInstanceId,
        IEnumerable<TopicPartition> subscribedPartitions,
        ref long registrationId,
        out int generation)
    {
        lock (_gate)
        {
            if (!CanRejoinConsumerGroup(groupId, memberId, groupInstanceId, registrationId))
            {
                generation = -1;
                return false;
            }

            generation = RegisterConsumerGroupMember(
                groupId, memberId, subscribedPartitions, out long newRegistrationId, groupInstanceId, registrationId);
            registrationId = newRegistrationId;
            return true;
        }
    }

    private void ValidateConsumerGroupForMemberRemovalUnderLock(string groupId)
    {
        if (_streamsGroupIds?.Contains(groupId) == true || _shareGroupMembers.ContainsKey(groupId)
            || _shareGroupEpochs.ContainsKey(groupId))
        {
            throw new GroupException(ErrorCode.UnsupportedVersion, "Member removal requires a consumer group.") { GroupId = groupId };
        }
    }
}
