using Dekaf.Mirroring;

namespace Dekaf.Tests.Unit.Mirroring;

public sealed class OffsetSyncHistoryTests
{
    private static readonly TopicPartition s_orders = new("orders", 0);

    [Test]
    public async Task Translate_UsesNearestPrecedingSync()
    {
        OffsetSyncHistory history = History((100, 40), (200, 150), (300, 260));

        await Assert.That(history.Translate(s_orders, 200)).IsEqualTo(
            new OffsetTranslation(OffsetTranslationStatus.Exact, 150, Sync(200, 150)));
        await Assert.That(history.Translate(s_orders, 250)).IsEqualTo(
            new OffsetTranslation(OffsetTranslationStatus.AfterSync, 151, Sync(200, 150)));
        await Assert.That(history.Translate(s_orders, 299)).IsEqualTo(
            new OffsetTranslation(OffsetTranslationStatus.AfterSync, 151, Sync(200, 150)));
        await Assert.That(history.Translate(s_orders, 5000)).IsEqualTo(
            new OffsetTranslation(OffsetTranslationStatus.AfterSync, 261, Sync(300, 260)));
    }

    [Test]
    public async Task Translate_BeforeOldestSync_IsNotTranslated()
    {
        OffsetSyncHistory history = History((100, 40), (200, 150));

        OffsetTranslation translation = history.Translate(s_orders, 99);

        await Assert.That(translation).IsEqualTo(
            new OffsetTranslation(OffsetTranslationStatus.BeforeOldestSync, -1, Sync(100, 40)));
        await Assert.That(translation.IsTranslated).IsFalse();
    }

    [Test]
    public async Task Translate_UnknownPartition_HasNoSync()
    {
        OffsetSyncHistory history = History((100, 40));

        OffsetTranslation translation = history.Translate(new TopicPartition("orders", 1), 100);

        await Assert.That(translation).IsEqualTo(new OffsetTranslation(OffsetTranslationStatus.NoSync, -1, null));
        await Assert.That(history.Translate(new TopicPartition("payments", 0), 100).Status).IsEqualTo(OffsetTranslationStatus.NoSync);
    }

    [Test]
    public async Task Translate_RejectsNegativeOffset()
    {
        OffsetSyncHistory history = History((100, 40));

        await Assert.That(() => history.Translate(s_orders, -1)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Add_SourceTruncation_DiscardsEarlierSyncs()
    {
        // The source topic was recreated: offsets restart below the earlier syncs.
        OffsetSyncHistory history = History((100, 40), (200, 150), (10, 160));

        await Assert.That(history.Translate(s_orders, 150).Status).IsEqualTo(OffsetTranslationStatus.AfterSync);
        await Assert.That(history.Translate(s_orders, 150).DownstreamOffset).IsEqualTo(161);
        await Assert.That(history.Translate(s_orders, 5).Status).IsEqualTo(OffsetTranslationStatus.BeforeOldestSync);
    }

    [Test]
    public async Task Add_TargetTruncation_DiscardsEarlierSyncs()
    {
        // The target topic was recreated: target offsets go backwards.
        OffsetSyncHistory history = History((100, 40), (200, 150), (300, 5));

        await Assert.That(history.Translate(s_orders, 250).Status).IsEqualTo(OffsetTranslationStatus.BeforeOldestSync);
        await Assert.That(history.Translate(s_orders, 300).DownstreamOffset).IsEqualTo(5);
    }

    [Test]
    public async Task Add_LaterSourceOffsetAtTheSameTargetOffset_DiscardsEarlierSyncs()
    {
        // The target topic was recreated, and replication restarted at source offset 200 (for
        // example, compaction removed the records in between): 200 now sits at target offset 0.
        OffsetSyncHistory history = History((100, 0), (200, 0));

        await Assert.That(history.Translate(s_orders, 150).Status).IsEqualTo(OffsetTranslationStatus.BeforeOldestSync);
        await Assert.That(history.Translate(s_orders, 200).DownstreamOffset).IsEqualTo(0);
        await Assert.That(history.TranslateConsumerGroupOffsets(
            new Dictionary<TopicPartition, long> { [s_orders] = 150 }, "us-west").Offsets).IsEmpty();
    }

    [Test]
    public async Task Add_SameUpstreamOffset_ReplacesLatest()
    {
        OffsetSyncHistory history = History((100, 40), (100, 45));

        await Assert.That(history.Translate(s_orders, 100).DownstreamOffset).IsEqualTo(45);
        await Assert.That(history.TryGetLatest(s_orders, out MirrorOffsetSync latest)).IsTrue();
        await Assert.That(latest).IsEqualTo(Sync(100, 45));
        await Assert.That(history.TryGetLatest(new TopicPartition("x", 0), out _)).IsFalse();
    }

    [Test]
    public async Task Add_RejectsNegativeOffsets()
    {
        var history = new OffsetSyncHistory();

        await Assert.That(() => history.Add(new MirrorOffsetSync(s_orders, -1, 0))).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => history.Add(new MirrorOffsetSync(s_orders, 0, -1))).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => history.Add(new MirrorOffsetSync(new TopicPartition("orders", -1), 0, 0))).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task TranslateConsumerGroupOffsets_MapsToRemoteTopicsAndReportsUntranslated()
    {
        var history = new OffsetSyncHistory();
        history.Add(new MirrorOffsetSync(new TopicPartition("orders", 0), 100, 40));
        history.Add(new MirrorOffsetSync(new TopicPartition("orders", 1), 50, 50));
        var sourceOffsets = new Dictionary<TopicPartition, long>
        {
            [new TopicPartition("orders", 0)] = 120,
            [new TopicPartition("orders", 1)] = 50,
            [new TopicPartition("orders", 2)] = 7,
            [new TopicPartition("payments", 0)] = -1
        };

        MirroredConsumerGroupOffsets result = history.TranslateConsumerGroupOffsets(sourceOffsets, "us-west");

        await Assert.That(result.Offsets.Count).IsEqualTo(2);
        await Assert.That(result.Offsets[new TopicPartition("us-west.orders", 0)]).IsEqualTo(new TopicPartitionOffset("us-west.orders", 0, 41));
        await Assert.That(result.Offsets[new TopicPartition("us-west.orders", 1)]).IsEqualTo(new TopicPartitionOffset("us-west.orders", 1, 50));
        await Assert.That(result.Untranslated.Count).IsEqualTo(1);
        await Assert.That(result.Untranslated[new TopicPartition("orders", 2)].Status).IsEqualTo(OffsetTranslationStatus.NoSync);
    }

    [Test]
    public async Task TranslateConsumerGroupOffsets_UsesReplicationPolicy()
    {
        OffsetSyncHistory history = History((10, 10));

        MirroredConsumerGroupOffsets result = history.TranslateConsumerGroupOffsets(
            new Dictionary<TopicPartition, long> { [s_orders] = 10 },
            "us-west",
            new IdentityReplicationPolicy());

        await Assert.That(result.Offsets[s_orders]).IsEqualTo(new TopicPartitionOffset("orders", 0, 10));
    }

    private static MirrorOffsetSync Sync(long upstream, long downstream)
    {
        return new MirrorOffsetSync(s_orders, upstream, downstream);
    }

    private static OffsetSyncHistory History(params (long Upstream, long Downstream)[] syncs)
    {
        var history = new OffsetSyncHistory();
        foreach ((long upstream, long downstream) in syncs)
        {
            history.Add(Sync(upstream, downstream));
        }

        return history;
    }
}
