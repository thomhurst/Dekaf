using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;
using Microsoft.Extensions.Logging;

namespace Dekaf.Tests.Unit.ShareConsumer;

public sealed partial class ShareConsumerRenewalTests
{
    [Test]
    [Arguments(ErrorCode.ShareSessionNotFound)]
    [Arguments(ErrorCode.InvalidShareSessionEpoch)]
    public async Task Poll_SessionResetFollowedBySuccess_LogsAtDebugOnly(ErrorCode errorCode)
    {
        var logger = new CapturingLogger();
        string sessionLogs = await PollAfterFetchResponsesAsync(logger,
            SessionErrorResponse(errorCode),
            CreateFetchResponse(0, 100),
            SessionErrorResponse(errorCode),
            CreateFetchResponse(0, 101));

        await Assert.That(sessionLogs).IsEqualTo("Debug,Debug");
        await Assert.That(Warnings(logger)).IsEmpty();
    }

    [Test]
    public async Task Poll_SessionResetRepeatsWithoutSuccess_Warns()
    {
        var logger = new CapturingLogger();
        string sessionLogs = await PollAfterFetchResponsesAsync(logger,
            SessionErrorResponse(ErrorCode.ShareSessionNotFound),
            SessionErrorResponse(ErrorCode.InvalidShareSessionEpoch),
            CreateFetchResponse(0, 100));

        await Assert.That(sessionLogs).IsEqualTo("Debug,Warning");
        await Assert.That(Warnings(logger)).Contains("2 session resets in a row");
    }

    [Test]
    public async Task Poll_OtherTopLevelError_StillWarns()
    {
        var logger = new CapturingLogger();
        await PollAfterFetchResponsesAsync(logger,
            SessionErrorResponse(ErrorCode.UnknownServerError),
            CreateFetchResponse(0, 100));

        await Assert.That(logger.Messages.Any(static entry => entry.Level == LogLevel.Warning
            && entry.Message.Contains("ShareFetch top-level error: UnknownServerError"))).IsTrue();
    }

    [Test]
    [Arguments(ErrorCode.NotLeaderOrFollower)]
    [Arguments(ErrorCode.FencedLeaderEpoch)]
    [Arguments(ErrorCode.UnknownLeaderEpoch)]
    public async Task Poll_LeaderMovementRecoveredByRefresh_LogsAtDebugOnly(ErrorCode errorCode)
    {
        var logger = new CapturingLogger();
        await PollAfterFetchResponsesAsync(logger,
            LeaderMovementResponse(errorCode),
            LeaderMovementResponse(errorCode),
            CreateFetchResponse(0, 100));

        string partitionLogs = PartitionErrorLevels(logger);
        await Assert.That(partitionLogs).IsEqualTo("Debug,Debug");
        await Assert.That(Warnings(logger)).IsEmpty();
    }

    [Test]
    public async Task Poll_LeaderMovementPersistsAfterRefreshes_WarnsOnce()
    {
        var logger = new CapturingLogger();
        await PollAfterFetchResponsesAsync(logger,
            LeaderMovementResponse(ErrorCode.NotLeaderOrFollower),
            LeaderMovementResponse(ErrorCode.NotLeaderOrFollower),
            LeaderMovementResponse(ErrorCode.NotLeaderOrFollower),
            LeaderMovementResponse(ErrorCode.NotLeaderOrFollower),
            CreateFetchResponse(0, 100));

        string partitionLogs = PartitionErrorLevels(logger);
        await Assert.That(partitionLogs)
            .IsEqualTo("Debug,Debug,Warning,Debug");
        await Assert.That(Warnings(logger)).Contains("persists after metadata refreshes");
    }

    [Test]
    public async Task Poll_OtherPartitionError_StillWarnsWhenItStarts()
    {
        var logger = new CapturingLogger();
        await PollAfterFetchResponsesAsync(logger,
            LeaderMovementResponse(ErrorCode.UnknownServerError),
            CreateFetchResponse(0, 100));

        await Assert.That(PartitionErrorLevels(logger)).IsEqualTo("Warning");
    }

    /// <summary>
    /// Serves the responses in order to consecutive ShareFetch requests, polls until the record of
    /// the last one arrives, and returns the levels of the session-reset logs in order.
    /// </summary>
    private static async Task<string> PollAfterFetchResponsesAsync(
        CapturingLogger logger, params ShareFetchResponse[] responses)
    {
        var queue = new Queue<ShareFetchResponse>(responses);
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2)
        {
            // Fetches after the last response (prefetch) find nothing new.
            ShareFetchHandler = (_, _) => new(queue.Count > 0 ? queue.Dequeue() : SessionErrorResponse(ErrorCode.None)),
            MetadataHandler = _ => new(BufferedLeaderMetadata(1))
        };
        await using Fixture fixture = CreateFixture(connection, ShareAcknowledgementMode.Implicit,
            valueDeserializer: Serializers.String, retryBackoffMs: 1,
            loggerFactory: new CapturingLoggerFactory(logger));
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await using IAsyncEnumerator<ShareConsumeResult<string, string>> poll =
            fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator();
        while (queue.Count > 0)
        {
            await Assert.That(await poll.MoveNextAsync()).IsTrue();
        }

        return LevelsOf(logger, "ShareFetch session on broker");
    }

    private static string PartitionErrorLevels(CapturingLogger logger)
    {
        return LevelsOf(logger, "ShareFetch partition");
    }

    // The fixture's fake broker does not serve the requests sent while closing, so only fetch logs count.
    private static string Warnings(CapturingLogger logger)
    {
        return string.Join(Environment.NewLine, logger.Messages
            .Where(static entry => entry.Level >= LogLevel.Warning
                && entry.Message.StartsWith("ShareFetch", StringComparison.Ordinal))
            .Select(static entry => entry.Message));
    }

    private static string LevelsOf(CapturingLogger logger, string messagePrefix)
    {
        return string.Join(",", logger.Messages
            .Where(entry => entry.Message.StartsWith(messagePrefix, StringComparison.Ordinal))
            .Select(static entry => entry.Level));
    }

    private static ShareFetchResponse SessionErrorResponse(ErrorCode errorCode)
    {
        return new ShareFetchResponse
        {
            ErrorCode = errorCode,
            Responses = [],
            NodeEndpoints = []
        };
    }

    private static ShareFetchResponse LeaderMovementResponse(ErrorCode errorCode)
    {
        return CreatePartitionErrorResponse((0, errorCode, LeaderId: -1, LeaderEpoch: -1));
    }
}
