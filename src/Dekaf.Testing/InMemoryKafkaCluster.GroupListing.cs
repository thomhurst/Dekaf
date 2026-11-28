using Dekaf.Admin;

namespace Dekaf.Testing;

public sealed partial class InMemoryKafkaCluster
{
    // Only administrative Streams offset creation allocates this set. Consumer delivery
    // does not need to maintain a second per-message or per-membership registry.
    private HashSet<string>? _streamsGroupIds;

    internal IReadOnlyList<GroupListing> ListGroupInventory()
    {
        lock (_gate)
        {
            var ids = new HashSet<string>(_consumerGroupOffsets.Keys, StringComparer.Ordinal);
            ids.UnionWith(_consumerGroupGenerations.Keys);
            if (_streamsGroupIds is not null)
            {
                ids.UnionWith(_streamsGroupIds);
            }

            Dictionary<string, ClassicGroupDescription>? classicDescriptions = _classicGroupDescriptions;
            if (classicDescriptions is not null)
            {
                ids.ExceptWith(classicDescriptions.Keys);
            }

            var result = new List<GroupListing>(ids.Count + (classicDescriptions?.Count ?? 0));
            foreach (string id in ids)
            {
                bool streams = _streamsGroupIds?.Contains(id) == true;
                bool consumer = _consumerGroupGenerations.ContainsKey(id);
                bool active = _consumerGroupMembers.TryGetValue(id, out Dictionary<string, ConsumerGroupMemberState>? members) && members.Count > 0;
                (string? type, string? protocol) = (streams, consumer) switch
                {
                    (true, _) => ("streams", "streams"),
                    (_, true) => ("consumer", "consumer"),
                    _ => ("classic", "")
                };
                result.Add(new GroupListing
                {
                    GroupId = id,
                    GroupType = type,
                    ProtocolType = protocol,
                    State = active ? "Stable" : "Empty"
                });
            }

            if (classicDescriptions is not null)
            {
                foreach ((string id, ClassicGroupDescription classic) in classicDescriptions)
                {
                    ids.Add(id);
                    result.Add(new GroupListing
                    {
                        GroupId = id,
                        GroupType = "classic",
                        ProtocolType = classic.ProtocolType,
                        State = classic.State
                    });
                }
            }

            foreach (InMemoryShareGroupListing share in ListShareGroups())
            {
                if (!ids.Add(share.GroupId))
                {
                    continue;
                }

                result.Add(new GroupListing
                {
                    GroupId = share.GroupId,
                    GroupType = "share",
                    ProtocolType = "share",
                    State = share.HasActiveMembers ? "Stable" : "Empty"
                });
            }

            result.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.GroupId, right.GroupId));
            return result;
        }
    }
}
