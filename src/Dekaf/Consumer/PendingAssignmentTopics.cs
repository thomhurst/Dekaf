using System.Diagnostics.CodeAnalysis;
using Dekaf.Metadata;

namespace Dekaf.Consumer;

/// <summary>
/// Topic name resolution for a group assignment that names topic IDs metadata does not know yet.
/// While the same broker assignment stays pending, a topic ID it already resolved keeps that name
/// even if a later metadata snapshot leaves the topic out (a full refresh that briefly misses it),
/// so reprocessing the assignment never revokes partitions the broker still assigns. A cached name
/// is dropped once the snapshot maps it to a different, non-empty topic ID (the topic was deleted
/// and recreated), so the old ID never reaches fetches that use the replacement topic's ID. Only IDs
/// that never resolved stay unknown. Shared by the KIP-848 and share group coordinators.
/// </summary>
internal static class PendingAssignmentTopics
{
    /// <summary>
    /// Resolves <paramref name="topicId"/> from <paramref name="snapshot"/>, or else from the names
    /// the same pending assignment resolved earlier while the snapshot does not give that name to
    /// another topic ID.
    /// </summary>
    public static bool TryResolve(
        ClusterMetadataSnapshot snapshot,
        IReadOnlyDictionary<Guid, string>? resolvedNames,
        Guid topicId,
        [NotNullWhen(true)] out string? name)
    {
        if (snapshot.TopicsById.TryGetValue(topicId, out TopicInfo? topic))
        {
            name = topic.Name;
            return true;
        }

        if (resolvedNames is not null
            && resolvedNames.TryGetValue(topicId, out name)
            && !NamesAnotherTopic(snapshot, name, topicId))
        {
            return true;
        }

        name = null;
        return false;
    }

    // An ID lookup can finish between heartbeats. Include any newly resolved names in a
    // routine refresh before it replaces the snapshot the next heartbeat needs.
    internal static IEnumerable<string> IncludeResolvedNames(
        IEnumerable<string> topics, ClusterMetadataSnapshot snapshot, IEnumerable<Guid> assignmentIds)
    {
        var names = new HashSet<string>(topics, StringComparer.Ordinal);
        foreach (Guid id in assignmentIds)
        {
            if (snapshot.TopicsById.TryGetValue(id, out TopicInfo? topic))
            {
                names.Add(topic.Name);
            }
        }

        return names;
    }

    // An error entry (UNKNOWN_TOPIC_OR_PARTITION on a refresh) keeps the name with an empty ID;
    // only a non-empty different ID proves the topic was recreated.
    private static bool NamesAnotherTopic(ClusterMetadataSnapshot snapshot, string name, Guid topicId)
    {
        return snapshot.Topics.TryGetValue(name, out TopicInfo? topic)
        && topic.TopicId != Guid.Empty
        && topic.TopicId != topicId;
    }
}
