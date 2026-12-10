using Dekaf.Consumer;
using Dekaf.Protocol.Messages;
using Microsoft.Extensions.Logging;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// An assignment naming a topic that metadata has not seen yet is routine right after the topic is
/// created or recreated, and the next refresh resolves it. It is logged at Debug, escalated to one
/// Warning only if it stays unknown, and named once it resolves (#4833).
/// </summary>
public sealed partial class ConsumerCoordinatorKip848Tests
{
    private const string LateTopicUnknownDebug =
        "ConsumerGroupHeartbeat: unknown topic ID 00000000-0000-0000-0000-000000000002 in assignment, waiting for metadata to resolve it";

    [Test]
    public async Task ConsumerProtocol_AssignmentTopicResolvedPromptly_IsLoggedAtDebugAndNamedOnceResolved()
    {
        var logger = new CapturingLogger<ConsumerCoordinator>();
        SetupUnresolvedTopicCluster(
            count => LateTopicBeat(count == 1 ? CreateLateAssignment() : null),
            _ => ValueTask.FromResult(CreateLateTopicMetadata(includeLateTopic: true)),
            out _);
        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(heartbeatIntervalMs: 60_000), _connectionPool, _metadataManager, logger);

        await coordinator.EnsureActiveGroupAsync(
            new HashSet<string> { "test-topic", "late-topic" }, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        await WaitForRefreshesAsync(coordinator);
        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);

        await Assert.That(coordinator.HasUnresolvedAssignment).IsFalse();
        await Assert.That(WarningsAndAbove(logger)).IsEmpty();
        await Assert.That(logger.Messages).Contains((LogLevel.Debug, LateTopicUnknownDebug));
        await Assert.That(logger.Messages.Any(static m =>
                m.Level == LogLevel.Debug
                && m.Message.StartsWith(
                    "ConsumerGroupHeartbeat: topic ID 00000000-0000-0000-0000-000000000002 in assignment resolved to topic late-topic after ",
                    StringComparison.Ordinal)))
            .IsTrue();
    }

    [Test]
    public async Task ConsumerProtocol_AssignmentTopicStillUnknownAfterDelay_WarnsOnceThenReportsResolution()
    {
        var logger = new CapturingLogger<ConsumerCoordinator>();
        bool includeLateTopic = false;
        var loopStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SetupUnresolvedTopicCluster(
            count => LateTopicBeat(count == 1 ? CreateLateAssignment() : null),
            // Held until the heartbeat loop stops, so only the test's heartbeats process the assignment.
            AfterLoopStops(loopStopped.Task, _ => CreateLateTopicMetadata(includeLateTopic: Volatile.Read(ref includeLateTopic))),
            out _);
        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(heartbeatIntervalMs: 60_000), _connectionPool, _metadataManager, logger);
        coordinator.UnresolvedTopicWarningDelay = TimeSpan.Zero;

        await coordinator.EnsureActiveGroupAsync(
            new HashSet<string> { "test-topic", "late-topic" }, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();
        loopStopped.SetResult();

        // First seen: Debug only, even with no warning delay.
        await Assert.That(WarningsAndAbove(logger)).IsEmpty();
        await Assert.That(logger.Messages).Contains((LogLevel.Debug, LateTopicUnknownDebug));

        // A refresh that still misses the topic: the next pass warns, once.
        await WaitForRefreshesAsync(coordinator);
        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);
        await WaitForRefreshesAsync(coordinator);
        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);
        await WaitForRefreshesAsync(coordinator);
        await Assert.That(coordinator.HasUnresolvedAssignment).IsTrue();

        (LogLevel Level, string Message)[] warnings = WarningsAndAbove(logger);
        await Assert.That(warnings).Count().IsEqualTo(1);
        await Assert.That(warnings[0].Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(warnings[0].Message).StartsWith(
            "ConsumerGroupHeartbeat: topic ID 00000000-0000-0000-0000-000000000002 in assignment is still unknown after ");

        // The topic appears: the resolution answers the Warning at Information, naming the topic.
        Volatile.Write(ref includeLateTopic, true);
        _metadataManager.Metadata.Update(CreateLateTopicMetadata(includeLateTopic: true));
        await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);

        await Assert.That(coordinator.HasUnresolvedAssignment).IsFalse();
        await Assert.That(logger.Messages.Any(static m =>
                m.Level == LogLevel.Information
                && m.Message.StartsWith(
                    "ConsumerGroupHeartbeat: topic ID 00000000-0000-0000-0000-000000000002 in assignment resolved to topic late-topic after ",
                    StringComparison.Ordinal)))
            .IsTrue();
        await Assert.That(WarningsAndAbove(logger)).Count().IsEqualTo(1);
    }

    [Test]
    public async Task ConsumerProtocol_AssignmentTopicStuckBehindPendingRefresh_StillWarnsOnce()
    {
        var logger = new CapturingLogger<ConsumerCoordinator>();
        // The refresh never answers, so the metadata snapshot never changes.
        var refresh = new TaskCompletionSource<MetadataResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        SetupUnresolvedTopicCluster(
            count => LateTopicBeat(count == 1 ? CreateLateAssignment() : null),
            _ => new ValueTask<MetadataResponse>(refresh.Task),
            out _);
        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(heartbeatIntervalMs: 60_000), _connectionPool, _metadataManager, logger);
        coordinator.UnresolvedTopicWarningDelay = TimeSpan.Zero;

        try
        {
            await coordinator.EnsureActiveGroupAsync(
                new HashSet<string> { "test-topic", "late-topic" }, CancellationToken.None);
            await coordinator.StopHeartbeatAsync();
            await Assert.That(WarningsAndAbove(logger)).IsEmpty();

            await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);
            await InvokeSteadyConsumerGroupHeartbeatAsync(coordinator);

            await Assert.That(coordinator.HasUnresolvedAssignment).IsTrue();
            (LogLevel Level, string Message)[] warnings = WarningsAndAbove(logger);
            await Assert.That(warnings).Count().IsEqualTo(1);
            await Assert.That(warnings[0].Message).StartsWith(
                "ConsumerGroupHeartbeat: topic ID 00000000-0000-0000-0000-000000000002 in assignment is still unknown after ");
        }
        finally
        {
            refresh.TrySetResult(CreateLateTopicMetadata(includeLateTopic: false));
        }
    }

    private static (LogLevel Level, string Message)[] WarningsAndAbove(CapturingLogger<ConsumerCoordinator> logger)
    {
        return [.. logger.Messages.Where(static m => m.Level >= LogLevel.Warning)];
    }
}
