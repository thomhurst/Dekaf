using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Protocol;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// Coordinator movement during a broker roll is routine and the heartbeat loop recovers from it,
/// so it stays at Debug until it persists; other failures keep their Warning (#4835, #4838).
/// </summary>
public sealed class GroupHeartbeatFailureLogTests
{
    private static readonly TimeSpan s_belowDelay = GroupHeartbeatFailureLog.CoordinatorMovementWarningDelay - TimeSpan.FromMilliseconds(1);

    [Test]
    [Arguments(ErrorCode.NotCoordinator)]
    [Arguments(ErrorCode.CoordinatorNotAvailable)]
    [Arguments(ErrorCode.CoordinatorLoadInProgress)]
    public async Task CoordinatorMovement_BeforeDelay_IsDebugWithoutWarning(ErrorCode errorCode)
    {
        bool warned = false;

        GroupHeartbeatFailureLogLevel first = GroupHeartbeatFailureLog.Classify(Group(errorCode), TimeSpan.Zero, ref warned);
        GroupHeartbeatFailureLogLevel later = GroupHeartbeatFailureLog.Classify(Group(errorCode), s_belowDelay, ref warned);

        await Assert.That(first).IsEqualTo(GroupHeartbeatFailureLogLevel.CoordinatorMoved);
        await Assert.That(later).IsEqualTo(GroupHeartbeatFailureLogLevel.CoordinatorMoved);
        await Assert.That(warned).IsFalse();
    }

    [Test]
    public async Task CoordinatorMovement_PersistingPastDelay_WarnsOnceThenDebug()
    {
        bool warned = false;
        TimeSpan delay = GroupHeartbeatFailureLog.CoordinatorMovementWarningDelay;

        GroupHeartbeatFailureLogLevel escalated = GroupHeartbeatFailureLog.Classify(
            Group(ErrorCode.NotCoordinator), delay, ref warned);
        GroupHeartbeatFailureLogLevel after = GroupHeartbeatFailureLog.Classify(
            Group(ErrorCode.NotCoordinator), delay + TimeSpan.FromSeconds(5), ref warned);

        await Assert.That(escalated).IsEqualTo(GroupHeartbeatFailureLogLevel.CoordinatorStillMoving);
        await Assert.That(after).IsEqualTo(GroupHeartbeatFailureLogLevel.StillFailing);
        await Assert.That(warned).IsTrue();
    }

    [Test]
    public async Task OtherFailure_FirstInRun_IsWarningThenDebug()
    {
        bool warned = false;

        GroupHeartbeatFailureLogLevel first = GroupHeartbeatFailureLog.Classify(
            new TimeoutException("Heartbeat request timed out"), TimeSpan.Zero, ref warned);
        GroupHeartbeatFailureLogLevel later = GroupHeartbeatFailureLog.Classify(
            Group(ErrorCode.NotCoordinator), TimeSpan.Zero, ref warned);

        await Assert.That(first).IsEqualTo(GroupHeartbeatFailureLogLevel.Failed);
        await Assert.That(later).IsEqualTo(GroupHeartbeatFailureLogLevel.StillFailing);
    }

    [Test]
    public async Task OtherFailure_AfterCoordinatorMovement_StillWarns()
    {
        bool warned = false;

        GroupHeartbeatFailureLog.Classify(Group(ErrorCode.NotCoordinator), TimeSpan.Zero, ref warned);
        GroupHeartbeatFailureLogLevel next = GroupHeartbeatFailureLog.Classify(
            Group(ErrorCode.FencedMemberEpoch), TimeSpan.Zero, ref warned);

        await Assert.That(next).IsEqualTo(GroupHeartbeatFailureLogLevel.Failed);
        await Assert.That(warned).IsTrue();
    }

    private static GroupException Group(ErrorCode errorCode)
    {
        return new GroupException(errorCode, $"ConsumerGroupHeartbeat failed: {errorCode} -");
    }
}
