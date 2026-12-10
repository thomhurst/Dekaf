using Dekaf.Metadata;
using Dekaf.Protocol.Messages;
using Dekaf.ShareConsumer;
using Microsoft.Extensions.Logging;

namespace Dekaf.Tests.Unit.ShareConsumer;

/// <summary>
/// An assignment naming a topic that metadata has not seen yet is routine right after the topic is
/// created or recreated, and the next refresh resolves it. It is logged at Debug, escalated to one
/// Warning only if it stays unknown, and named once it resolves (#4833).
/// </summary>
public sealed partial class ShareConsumerCoordinatorTests
{
    private const string ShareLateTopicUnknownDebug =
        "ShareGroupHeartbeat: unknown topic ID 00000000-0000-0000-0000-000000000002 in assignment, waiting for metadata to resolve it";

    private const string ShareLateTopicResolvedPrefix =
        "ShareGroupHeartbeat: topic ID 00000000-0000-0000-0000-000000000002 in assignment resolved to topic late after ";

    [Test]
    public async Task Assignment_TopicResolvedPromptly_IsLoggedAtDebugAndNamedOnceResolved(CancellationToken cancellationToken)
    {
        var logger = new CapturingLogger();
        var cluster = new UnresolvedTopicCluster("share-late-topic-quiet");
        var refreshResponse = new TaskCompletionSource<MetadataResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        cluster.Heartbeat = count => Beat(count == 1 ? CreateLateAssignment() : null);
        cluster.Metadata = _ => new ValueTask<MetadataResponse>(refreshResponse.Task);
        await using MetadataManager metadata = cluster.CreateMetadataManager();
        await using var coordinator = new ShareConsumerCoordinator(cluster.Options, cluster.Pool, metadata, logger);
        coordinator.UpdateSubscription(["first", "late"]);

        await coordinator.EnsureActiveGroupAsync(cancellationToken);
        await coordinator.StopHeartbeatAsync();
        refreshResponse.SetResult(CreateClusterMetadata(includeLateTopic: true));
        await coordinator.UnresolvedAssignmentRefreshTask.WaitAsync(cancellationToken);
        await SendHeartbeatAsync(coordinator, cancellationToken);

        await Assert.That(coordinator.HasUnresolvedAssignment).IsFalse();
        await Assert.That(logger.Messages.Where(static m => m.Level >= LogLevel.Warning)).IsEmpty();
        await Assert.That(logger.Messages).Contains((LogLevel.Debug, ShareLateTopicUnknownDebug));
        await Assert.That(logger.Messages.Any(static m =>
                m.Level == LogLevel.Debug && m.Message.StartsWith(ShareLateTopicResolvedPrefix, StringComparison.Ordinal)))
            .IsTrue();
    }

    [Test]
    public async Task Assignment_TopicStillUnknownAfterDelay_WarnsOnceThenReportsResolution(CancellationToken cancellationToken)
    {
        var logger = new CapturingLogger();
        var cluster = new UnresolvedTopicCluster("share-late-topic-warn");
        var firstRefresh = new TaskCompletionSource<MetadataResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool includeLateTopic = false;
        cluster.Heartbeat = count => Beat(count == 1 ? CreateLateAssignment() : null);
        // The first refresh waits for the test, so only the test's heartbeats process the assignment.
        cluster.Metadata = count => count == 1
            ? new ValueTask<MetadataResponse>(firstRefresh.Task)
            : ValueTask.FromResult(CreateClusterMetadata(includeLateTopic: Volatile.Read(ref includeLateTopic)));
        await using MetadataManager metadata = cluster.CreateMetadataManager();
        await using var coordinator = new ShareConsumerCoordinator(cluster.Options, cluster.Pool, metadata, logger);
        coordinator.UnresolvedTopicWarningDelay = TimeSpan.Zero;
        coordinator.UpdateSubscription(["first", "late"]);

        await coordinator.EnsureActiveGroupAsync(cancellationToken);
        await coordinator.StopHeartbeatAsync();

        // First seen: Debug only, even with no warning delay.
        await Assert.That(logger.Messages.Where(static m => m.Level >= LogLevel.Warning)).IsEmpty();
        await Assert.That(logger.Messages).Contains((LogLevel.Debug, ShareLateTopicUnknownDebug));

        // A refresh that still misses the topic: the next passes warn once.
        firstRefresh.SetResult(CreateClusterMetadata(includeLateTopic: false));
        await coordinator.UnresolvedAssignmentRefreshTask.WaitAsync(cancellationToken);
        await SendHeartbeatAsync(coordinator, cancellationToken);
        await coordinator.UnresolvedAssignmentRefreshTask.WaitAsync(cancellationToken);
        await SendHeartbeatAsync(coordinator, cancellationToken);
        await Assert.That(coordinator.HasUnresolvedAssignment).IsTrue();

        (LogLevel Level, string Message)[] warnings = [.. logger.Messages.Where(static m => m.Level >= LogLevel.Warning)];
        await Assert.That(warnings).Count().IsEqualTo(1);
        await Assert.That(warnings[0].Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(warnings[0].Message).StartsWith(
            "ShareGroupHeartbeat: topic ID 00000000-0000-0000-0000-000000000002 in assignment is still unknown after ");

        // The topic appears: the resolution answers the Warning at Information, naming the topic.
        Volatile.Write(ref includeLateTopic, true);
        await coordinator.UnresolvedAssignmentRefreshTask.WaitAsync(cancellationToken);
        metadata.Metadata.Update(CreateClusterMetadata(includeLateTopic: true));
        await SendHeartbeatAsync(coordinator, cancellationToken);

        await Assert.That(coordinator.HasUnresolvedAssignment).IsFalse();
        await Assert.That(logger.Messages.Any(static m =>
                m.Level == LogLevel.Information && m.Message.StartsWith(ShareLateTopicResolvedPrefix, StringComparison.Ordinal)))
            .IsTrue();
        await Assert.That(logger.Messages.Count(static m => m.Level >= LogLevel.Warning)).IsEqualTo(1);
    }

    [Test]
    public async Task Assignment_TopicStuckBehindPendingRefresh_StillWarnsOnce(CancellationToken cancellationToken)
    {
        var logger = new CapturingLogger();
        var cluster = new UnresolvedTopicCluster("share-late-topic-stuck");
        // The refresh never answers, so the metadata snapshot never changes.
        var refresh = new TaskCompletionSource<MetadataResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        cluster.Heartbeat = count => Beat(count == 1 ? CreateLateAssignment() : null);
        cluster.Metadata = _ => new ValueTask<MetadataResponse>(refresh.Task);
        await using MetadataManager metadata = cluster.CreateMetadataManager();
        await using var coordinator = new ShareConsumerCoordinator(cluster.Options, cluster.Pool, metadata, logger);
        coordinator.UnresolvedTopicWarningDelay = TimeSpan.Zero;
        coordinator.UpdateSubscription(["first", "late"]);

        try
        {
            await coordinator.EnsureActiveGroupAsync(cancellationToken);
            await coordinator.StopHeartbeatAsync();
            await Assert.That(logger.Messages.Where(static m => m.Level >= LogLevel.Warning)).IsEmpty();

            await SendHeartbeatAsync(coordinator, cancellationToken);
            await SendHeartbeatAsync(coordinator, cancellationToken);

            await Assert.That(coordinator.HasUnresolvedAssignment).IsTrue();
            (LogLevel Level, string Message)[] warnings = [.. logger.Messages.Where(static m => m.Level >= LogLevel.Warning)];
            await Assert.That(warnings).Count().IsEqualTo(1);
            await Assert.That(warnings[0].Message).StartsWith(
                "ShareGroupHeartbeat: topic ID 00000000-0000-0000-0000-000000000002 in assignment is still unknown after ");
        }
        finally
        {
            refresh.TrySetResult(CreateClusterMetadata(includeLateTopic: false));
        }
    }
}
