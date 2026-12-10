namespace Dekaf.Mirroring;

/// <summary>
/// Creates <see cref="IMirrorClient"/> instances.
/// </summary>
public static class KafkaClientMirroringExtensions
{
    /// <summary>
    /// Creates a MirrorMaker 2 client that reads the cluster <paramref name="client"/> connects to.
    /// The mirror client uses the root client's connections and settings and does not own it:
    /// dispose <paramref name="client"/> when it is no longer needed.
    /// </summary>
    /// <param name="client">The root client of the cluster to read.</param>
    /// <param name="replicationPolicy">
    /// The policy MirrorMaker 2 is configured with; <see langword="null"/> for <see cref="DefaultReplicationPolicy"/>.
    /// </param>
    public static IMirrorClient CreateMirrorClient(this KafkaClient client, IReplicationPolicy? replicationPolicy = null)
    {
        ArgumentNullException.ThrowIfNull(client);

        return new MirrorClient(new KafkaMirrorTopicSource(client), replicationPolicy ?? new DefaultReplicationPolicy());
    }
}
