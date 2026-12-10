using System.Collections.Concurrent;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// The broker answers a heartbeat with TopicAuthorizationFailed when the member may not describe
/// a subscribed topic. The member survives it: it keeps heartbeating with its epoch, the next
/// poll reports the failure, and it recovers once the ACL is granted (#4881).
/// </summary>
public sealed partial class ConsumerCoordinatorKip848Tests
{
    [Test]
    public async Task ConsumerProtocol_HeartbeatTopicAuthorizationFailed_KeepsMembershipAndReportsOnPoll()
    {
        SetupFindCoordinator();
        var firstFailureSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondFailure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondFailureSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseThirdFailure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdFailureSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRecovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new ConcurrentQueue<ConsumerGroupHeartbeatRequest>();
        int calls = 0;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                requests.Enqueue(call.ArgAt<ConsumerGroupHeartbeatRequest>(0));
                CancellationToken cancellationToken = call.ArgAt<CancellationToken>(2);
                return Interlocked.Increment(ref calls) switch
                {
                    1 => ValueTask.FromResult(Success()),
                    2 => ValueTask.FromResult(TopicAuthorizationFailed()),
                    3 => RespondAfter(firstFailureSent, releaseSecondFailure, TopicAuthorizationFailed(), cancellationToken),
                    4 => RespondAfter(secondFailureSent, releaseThirdFailure, TopicAuthorizationFailed(), cancellationToken),
                    5 => RespondAfter(thirdFailureSent, releaseRecovery, Success(), cancellationToken),
                    _ => RespondAfter(recovered, new TaskCompletionSource(), Success(), cancellationToken)
                };
            });
        var logger = new CapturingLogger<ConsumerCoordinator>();
        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(retryBackoffMs: 1, retryBackoffMaxMs: 1),
            _connectionPool,
            _metadataManager,
            logger);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        // The loop survived the first failure and sent the next heartbeat. The poll reports the
        // failure once; the member keeps its epoch.
        await firstFailureSent.Task.WaitAsync(TimeSpan.FromSeconds(30));
        AuthorizationException? reported = await Assert.That(async () =>
                await coordinator.RecordPollAsync(CancellationToken.None))
            .Throws<AuthorizationException>();
        await Assert.That(reported!.ErrorCode).IsEqualTo(ErrorCode.TopicAuthorizationFailed);
        await Assert.That(reported.IsFatal).IsFalse();
        await Assert.That(reported.IsRetriable).IsTrue();
        await Assert.That(reported.Message).Contains("[test-topic]");
        await Assert.That(reported.Message).DoesNotContain(" - .");
        await coordinator.RecordPollAsync(CancellationToken.None);
        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
        await Assert.That(coordinator.MemberId).IsEqualTo("member-1");
        await Assert.That(coordinator.GenerationId).IsEqualTo(5);

        // A persisting failure is reported again.
        releaseSecondFailure.SetResult();
        await secondFailureSent.Task.WaitAsync(TimeSpan.FromSeconds(30));
        reported = await Assert.That(async () =>
                await coordinator.RecordPollAsync(CancellationToken.None))
            .Throws<AuthorizationException>();
        await Assert.That(reported!.ErrorCode).IsEqualTo(ErrorCode.TopicAuthorizationFailed);

        // The ACL is granted while a third report is pending: the successful heartbeat clears it.
        releaseThirdFailure.SetResult();
        await thirdFailureSent.Task.WaitAsync(TimeSpan.FromSeconds(30));
        releaseRecovery.SetResult();
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await coordinator.RecordPollAsync(CancellationToken.None);
        await coordinator.StopHeartbeatAsync();

        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
        await Assert.That(coordinator.GenerationId).IsEqualTo(5);
        ConsumerGroupHeartbeatRequest[] sent = requests.ToArray();
        // Every retry re-sends the subscription with the member's epoch; once a heartbeat
        // succeeds, the next one no longer repeats it.
        for (int i = 2; i < 5; i++)
        {
            await Assert.That(sent[i].MemberEpoch).IsEqualTo(5);
            await Assert.That(sent[i].SubscribedTopicNames).IsEquivalentTo(["test-topic"]);
        }

        await Assert.That(sent[5].SubscribedTopicNames).IsNull();

        // One Warning for the run of failures.
        await Assert.That(logger.Messages.Count(static m => m.Level >= LogLevel.Warning)).IsEqualTo(1);

        static ConsumerGroupHeartbeatResponse TopicAuthorizationFailed()
        {
            return new()
            {
                ErrorCode = ErrorCode.TopicAuthorizationFailed,
                HeartbeatIntervalMs = 10
            };
        }
    }

    [Test]
    public async Task ConsumerProtocol_JoinTopicAuthorizationFailed_ReportsEachAttemptAndJoinsOnceAuthorized()
    {
        SetupFindCoordinator();
        int authorized = 0;
        var requests = new ConcurrentQueue<ConsumerGroupHeartbeatRequest>();
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                requests.Enqueue(call.ArgAt<ConsumerGroupHeartbeatRequest>(0));
                return ValueTask.FromResult(Volatile.Read(ref authorized) == 0
                    ? new ConsumerGroupHeartbeatResponse { ErrorCode = ErrorCode.TopicAuthorizationFailed }
                    : Success());
            });
        var logger = new CapturingLogger<ConsumerCoordinator>();
        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(heartbeatIntervalMs: 60_000, retryBackoffMs: 1, retryBackoffMaxMs: 1),
            _connectionPool,
            _metadataManager,
            logger);
        var topics = new HashSet<string> { "test-topic" };

        // Each join attempt reports the denial to its caller as a retriable, non-fatal error.
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            AuthorizationException? exception = await Assert.That(async () =>
                    await coordinator.EnsureActiveGroupAsync(topics, CancellationToken.None))
                .Throws<AuthorizationException>();
            await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.TopicAuthorizationFailed);
            await Assert.That(exception.IsRetriable).IsTrue();
            await Assert.That(exception.IsFatal).IsFalse();
            await Assert.That(requests.Count).IsEqualTo(attempt);
        }

        // Nothing was stored as fatal: once the ACL is granted, the next join succeeds.
        Volatile.Write(ref authorized, 1);
        await coordinator.EnsureActiveGroupAsync(topics, CancellationToken.None);
        await coordinator.StopHeartbeatAsync();

        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
        await Assert.That(coordinator.GenerationId).IsEqualTo(5);
        await coordinator.RecordPollAsync(CancellationToken.None);
        // Every attempt joined with the same member id; the run of denials logged one Warning.
        await Assert.That(requests.Select(static r => r.MemberId).Distinct().Count()).IsEqualTo(1);
        await Assert.That(logger.Messages.Count(static m => m.Level >= LogLevel.Warning)).IsEqualTo(1);
    }

    [Test]
    public async Task ConsumerProtocol_HeartbeatV1TopicAuthorizationFailed_NamesSubscribedTopics()
    {
        // v1+ resends a named-topic subscription with an empty regex; the retry's denial still
        // names the topics.
        _metadataManager.SetApiVersion(ApiKey.ConsumerGroupHeartbeat, 0, 1);
        SetupFindCoordinator();
        var retrySent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRetry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryFailureReported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new ConcurrentQueue<ConsumerGroupHeartbeatRequest>();
        int calls = 0;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                requests.Enqueue(call.ArgAt<ConsumerGroupHeartbeatRequest>(0));
                CancellationToken cancellationToken = call.ArgAt<CancellationToken>(2);
                return Interlocked.Increment(ref calls) switch
                {
                    1 => ValueTask.FromResult(Success()),
                    2 => ValueTask.FromResult(TopicAuthorizationFailed()),
                    3 => RespondAfter(retrySent, releaseRetry, TopicAuthorizationFailed(), cancellationToken),
                    _ => RespondAfter(retryFailureReported, new TaskCompletionSource(), Success(), cancellationToken)
                };
            });
        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(retryBackoffMs: 1, retryBackoffMaxMs: 1),
            _connectionPool,
            _metadataManager);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        // The first denial answers an incremental heartbeat; it is reported and drained.
        await retrySent.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await Assert.That(async () => await coordinator.RecordPollAsync(CancellationToken.None))
            .Throws<AuthorizationException>();

        // The retry resent the subscription with an empty regex and was denied too.
        releaseRetry.SetResult();
        await retryFailureReported.Task.WaitAsync(TimeSpan.FromSeconds(30));
        AuthorizationException? reported = await Assert.That(async () =>
                await coordinator.RecordPollAsync(CancellationToken.None))
            .Throws<AuthorizationException>();
        await coordinator.StopHeartbeatAsync();

        await Assert.That(requests.ToArray()[2].SubscribedTopicRegex).IsEqualTo(string.Empty);
        await Assert.That(reported!.Message).Contains("[test-topic]");
        await Assert.That(reported.Message).DoesNotContain("matching");

        static ConsumerGroupHeartbeatResponse TopicAuthorizationFailed()
        {
            return new()
            {
                ErrorCode = ErrorCode.TopicAuthorizationFailed,
                HeartbeatIntervalMs = 10
            };
        }
    }

    [Test]
    [Timeout(10_000)]
    public async Task ConsumerProtocol_HeartbeatTopicAuthorizationFailed_NotReportedAfterUnsubscribe(
        CancellationToken cancellationToken)
    {
        SetupFindCoordinator();
        var failureSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (call.ArgAt<ConsumerGroupHeartbeatRequest>(0).MemberEpoch == -1)
                {
                    return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse { ErrorCode = ErrorCode.None, MemberId = "member-1", MemberEpoch = -1 });
                }

                return Interlocked.Increment(ref calls) switch
                {
                    1 => ValueTask.FromResult(Success()),
                    2 => ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                    {
                        ErrorCode = ErrorCode.TopicAuthorizationFailed,
                        HeartbeatIntervalMs = 10
                    }),
                    _ => RespondAfter(failureSent, new TaskCompletionSource(), Success(), call.ArgAt<CancellationToken>(2))
                };
            });
        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(retryBackoffMs: 1, retryBackoffMaxMs: 1),
            _connectionPool,
            _metadataManager);

        await coordinator.EnsureActiveGroupAsync(s_leaveTestTopics, cancellationToken);
        await failureSent.Task.WaitAsync(cancellationToken);
        await Assert.That(GetPrivateField<KafkaException?>(coordinator, "_heartbeatErrorToReport") is not null).IsTrue();

        // The application unsubscribes before polling: the old subscription's denial is dropped.
        coordinator.RequestLeaveGroup();
        await GetPrivateField<Task>(coordinator, "_pendingLeave").WaitAsync(cancellationToken);

        await Assert.That(GetPrivateField<KafkaException?>(coordinator, "_heartbeatErrorToReport") is null).IsTrue();
        await coordinator.RecordPollAsync(cancellationToken);
    }

    private static ConsumerGroupHeartbeatResponse Success()
    {
        return new()
        {
            ErrorCode = ErrorCode.None,
            MemberId = "member-1",
            MemberEpoch = 5,
            HeartbeatIntervalMs = 10
        };
    }

    private static async ValueTask<ConsumerGroupHeartbeatResponse> RespondAfter(
        TaskCompletionSource sent,
        TaskCompletionSource release,
        ConsumerGroupHeartbeatResponse response,
        CancellationToken cancellationToken)
    {
        sent.TrySetResult();
        await release.Task.WaitAsync(cancellationToken);
        return response;
    }
}
