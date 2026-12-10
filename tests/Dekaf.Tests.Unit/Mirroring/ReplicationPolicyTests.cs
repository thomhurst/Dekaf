using Dekaf.Mirroring;

namespace Dekaf.Tests.Unit.Mirroring;

/// <summary>
/// Expected values follow MirrorMaker 2's DefaultReplicationPolicy and IdentityReplicationPolicy.
/// </summary>
public sealed class ReplicationPolicyTests
{
    [Test]
    public async Task Default_NamesRemoteAndInternalTopics()
    {
        var policy = new DefaultReplicationPolicy();

        await Assert.That(policy.FormatRemoteTopic("us-west", "orders")).IsEqualTo("us-west.orders");
        await Assert.That(policy.OffsetSyncsTopic("us-east")).IsEqualTo("mm2-offset-syncs.us-east.internal");
        await Assert.That(policy.CheckpointsTopic("us-west")).IsEqualTo("us-west.checkpoints.internal");
        await Assert.That(policy.HeartbeatsTopic).IsEqualTo("heartbeats");
    }

    [Test]
    [Arguments("us-west.orders", "us-west", "orders")]
    [Arguments("a.b.orders", "a", "b.orders")]
    [Arguments("orders", null, null)]
    [Arguments("orders.", null, null)]
    [Arguments("orders..", null, null)]
    [Arguments(".orders", "", "orders")]
    public async Task Default_ParsesSourceAndUpstreamTopic(string topic, string? source, string? upstream)
    {
        var policy = new DefaultReplicationPolicy();

        await Assert.That(policy.TopicSource(topic)).IsEqualTo(source);
        await Assert.That(policy.UpstreamTopic(topic)).IsEqualTo(upstream);
    }

    [Test]
    public async Task Default_OriginalTopicFollowsEveryHop()
    {
        var policy = new DefaultReplicationPolicy();

        await Assert.That(policy.OriginalTopic("a.b.orders")).IsEqualTo("orders");
        await Assert.That(policy.OriginalTopic("orders")).IsEqualTo("orders");
        await Assert.That(policy.IsHeartbeatsTopic("a.b.heartbeats")).IsTrue();
        await Assert.That(policy.IsHeartbeatsTopic("a.orders")).IsFalse();
    }

    [Test]
    public async Task Default_ClassifiesInternalTopics()
    {
        var policy = new DefaultReplicationPolicy();

        await Assert.That(policy.IsCheckpointsTopic("us-west.checkpoints.internal")).IsTrue();
        await Assert.That(policy.IsCheckpointsTopic("us-west.orders")).IsFalse();
        await Assert.That(policy.IsMirrorInternalTopic("mm2-offset-syncs.us-east.internal")).IsTrue();
        await Assert.That(policy.IsInternalTopic("__consumer_offsets")).IsTrue();
        await Assert.That(policy.IsInternalTopic("mm2-configs.us-west.internal")).IsTrue();
        await Assert.That(policy.IsInternalTopic(".hidden")).IsTrue();
        await Assert.That(policy.IsInternalTopic("us-west.checkpoints.internal")).IsTrue();
        await Assert.That(policy.IsInternalTopic("us-west.orders")).IsFalse();

        // Kafka 4.0 (KIP-1074) replicates user topics that only end in an internal suffix.
        await Assert.That(policy.IsMirrorInternalTopic("orders.internal")).IsFalse();
        await Assert.That(policy.IsInternalTopic("orders.internal")).IsFalse();
        await Assert.That(policy.IsInternalTopic("connect-offsets-internal")).IsFalse();
    }

    [Test]
    public async Task Default_CustomSeparatorAppliesToInternalTopicsUnlessDisabled()
    {
        var policy = new DefaultReplicationPolicy("_");
        var legacy = new DefaultReplicationPolicy("_", internalTopicSeparatorEnabled: false);

        await Assert.That(policy.FormatRemoteTopic("west", "orders")).IsEqualTo("west_orders");
        await Assert.That(policy.TopicSource("west_orders")).IsEqualTo("west");
        await Assert.That(policy.CheckpointsTopic("west")).IsEqualTo("west_checkpoints_internal");
        await Assert.That(policy.OffsetSyncsTopic("east")).IsEqualTo("mm2-offset-syncs_east_internal");
        await Assert.That(legacy.CheckpointsTopic("west")).IsEqualTo("west.checkpoints.internal");
        await Assert.That(legacy.OffsetSyncsTopic("east")).IsEqualTo("mm2-offset-syncs.east.internal");
        await Assert.That(legacy.FormatRemoteTopic("west", "orders")).IsEqualTo("west_orders");
        await Assert.That(policy.IsMirrorInternalTopic("mm2-offset-syncs_east_internal")).IsTrue();
        await Assert.That(policy.IsMirrorInternalTopic("west_checkpoints_internal")).IsTrue();
        await Assert.That(policy.IsMirrorInternalTopic("orders_internal")).IsFalse();
        await Assert.That(policy.IsInternalTopic("billing-internal")).IsFalse();
        await Assert.That(legacy.IsMirrorInternalTopic("mm2-offset-syncs.east.internal")).IsTrue();
        await Assert.That(legacy.IsMirrorInternalTopic("orders.internal")).IsFalse();
    }

    [Test]
    public async Task Identity_KeepsTopicNamesButPrefixesHeartbeats()
    {
        var policy = new IdentityReplicationPolicy("us-west");

        await Assert.That(policy.FormatRemoteTopic("us-west", "orders")).IsEqualTo("orders");
        await Assert.That(policy.TopicSource("orders")).IsEqualTo("us-west");
        await Assert.That(policy.UpstreamTopic("orders")).IsEqualTo("orders");
        await Assert.That(policy.OriginalTopic("orders")).IsEqualTo("orders");
        await Assert.That(policy.FormatRemoteTopic("us-west", "heartbeats")).IsEqualTo("us-west.heartbeats");
        await Assert.That(policy.TopicSource("us-west.heartbeats")).IsEqualTo("us-west");
        await Assert.That(policy.IsHeartbeatsTopic("us-west.heartbeats")).IsTrue();
        await Assert.That(policy.CheckpointsTopic("us-west")).IsEqualTo("us-west.checkpoints.internal");
        await Assert.That(new IdentityReplicationPolicy().TopicSource("orders")).IsNull();
    }
}
