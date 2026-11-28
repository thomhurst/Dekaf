using Dekaf.Consumer;

namespace Dekaf.Tests.Unit.Consumer;

public sealed class PrefetchFailureTrackerTests
{
    private static readonly Func<double> NoJitter = static () => 0.5;
    private static readonly PrefetchFailureKey Key = new(BrokerId: 1, ConnectionIndex: 0);
    private static readonly PrefetchPosition[] Positions =
    [
        new(new TopicPartition("topic", 0), Offset: 42),
        new(new TopicPartition("topic", 1), Offset: 84)
    ];

    [Test]
    public async Task Observe_DeterministicFailureTripsAtThreshold()
    {
        PrefetchFailureTracker tracker = CreateTracker();

        PrefetchFailureDecision first = tracker.Observe(Key, Positions, deterministic: true);
        PrefetchFailureDecision second = tracker.Observe(Key, Positions, deterministic: true);
        PrefetchFailureDecision third = tracker.Observe(Key, Positions, deterministic: true);

        await Assert.That(first).IsEqualTo(new PrefetchFailureDecision(100, IsTerminal: false, Count: 1));
        await Assert.That(second).IsEqualTo(new PrefetchFailureDecision(200, IsTerminal: false, Count: 2));
        await Assert.That(third).IsEqualTo(new PrefetchFailureDecision(400, IsTerminal: true, Count: 3));
    }

    [Test]
    public async Task Observe_ChangedPositionRestartsFailureCount()
    {
        PrefetchFailureTracker tracker = CreateTracker();
        tracker.Observe(Key, Positions, deterministic: true);
        tracker.Observe(Key, Positions, deterministic: true);
        PrefetchPosition[] advanced =
        [
            new(new TopicPartition("topic", 0), Offset: 43),
            new(new TopicPartition("topic", 1), Offset: 84)
        ];

        PrefetchFailureDecision decision = tracker.Observe(Key, advanced, deterministic: true);

        await Assert.That(decision).IsEqualTo(new PrefetchFailureDecision(100, IsTerminal: false, Count: 1));
    }

    [Test]
    public async Task Observe_ChangedFailureClassificationRestartsFailureCount()
    {
        PrefetchFailureTracker tracker = CreateTracker();
        tracker.Observe(Key, Positions, deterministic: false);
        tracker.Observe(Key, Positions, deterministic: false);

        PrefetchFailureDecision decision = tracker.Observe(Key, Positions, deterministic: true);

        await Assert.That(decision).IsEqualTo(new PrefetchFailureDecision(100, IsTerminal: false, Count: 1));
    }

    [Test]
    public async Task Observe_TransientFailureBacksOffWithoutBecomingTerminal()
    {
        var tracker = new PrefetchFailureTracker(3, 100, 500, NoJitter);
        PrefetchFailureDecision decision = default;

        for (int i = 0; i < 10; i++)
        {
            decision = tracker.Observe(Key, Positions, deterministic: false);
        }

        await Assert.That(decision.DelayMs).IsEqualTo(500);
        await Assert.That(decision.IsTerminal).IsFalse();
        await Assert.That(decision.Count).IsEqualTo(10);
    }

    [Test]
    public async Task Reset_RestartsFailureCount()
    {
        PrefetchFailureTracker tracker = CreateTracker();
        tracker.Observe(Key, Positions, deterministic: true);
        tracker.Observe(Key, Positions, deterministic: true);

        tracker.Reset(Key);
        PrefetchFailureDecision decision = tracker.Observe(Key, Positions, deterministic: true);

        await Assert.That(decision.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(-1, 100)]
    [Arguments(100, -1)]
    public async Task Constructor_InvalidBackoff_Throws(int initialDelayMs, int maxDelayMs)
    {
        Func<PrefetchFailureTracker> create = () => new PrefetchFailureTracker(3, initialDelayMs, maxDelayMs, NoJitter);

        await Assert.That(create).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(0, 100)]
    [Arguments(100, 0)]
    public async Task Observe_DisabledBackoff_ReturnsZeroDelay(int initialDelayMs, int maxDelayMs)
    {
        var tracker = new PrefetchFailureTracker(3, initialDelayMs, maxDelayMs, NoJitter);

        PrefetchFailureDecision decision = tracker.Observe(Key, Positions, deterministic: false);

        await Assert.That(decision.DelayMs).IsEqualTo(0);
    }

    private static PrefetchFailureTracker CreateTracker()
    {
        return new(terminalThreshold: 3, initialDelayMs: 100, maxDelayMs: 5_000, NoJitter);
    }
}
