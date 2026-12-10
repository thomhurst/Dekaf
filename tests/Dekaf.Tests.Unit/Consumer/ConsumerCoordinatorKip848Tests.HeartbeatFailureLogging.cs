using Dekaf.Consumer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// A heartbeat that finds the coordinator moved is routine during a broker roll: the loop finds
/// the new coordinator and carries on, so it is logged at Debug without a stack trace (#4835).
/// </summary>
public sealed partial class ConsumerCoordinatorKip848Tests
{
    [Test]
    public async Task ConsumerProtocol_HeartbeatNotCoordinator_IsLoggedAtDebugAndRecovers()
    {
        SetupFindCoordinator();
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        _connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                int call = Interlocked.Increment(ref calls);
                if (call >= 3)
                {
                    recovered.TrySetResult();
                }

                bool moved = call == 2;
                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = moved ? ErrorCode.NotCoordinator : ErrorCode.None,
                    ErrorMessage = moved ? "Coordinator moved" : null,
                    MemberId = "member-1",
                    MemberEpoch = 1,
                    HeartbeatIntervalMs = 10
                });
            });
        var logger = new CapturingLogger<ConsumerCoordinator>();
        await using var coordinator = new ConsumerCoordinator(
            CreateConsumerProtocolOptions(retryBackoffMs: 1, retryBackoffMaxMs: 1), _connectionPool, _metadataManager, logger);

        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await coordinator.StopHeartbeatAsync();

        await Assert.That(logger.Messages.Where(static m => m.Level >= LogLevel.Warning)).IsEmpty();
        await Assert.That(logger.Messages).Contains((LogLevel.Debug,
            "Heartbeat failed with NotCoordinator (attempt 1); re-discovering coordinator and retrying"));
    }
}
