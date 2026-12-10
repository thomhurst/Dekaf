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
    public async Task Poll_LeaderMovementPersistsWhileFetchesAreSlow_WarnsOnce()
    {
        // Each error arrives long after the previous retry deadline, as when the application
        // takes a while to process records between polls. The backoff streak restarts every
        // time, but the partition never recovers, so it must still warn.
        var logger = new CapturingLogger();
        await PollAfterFetchResponsesAsync(logger, TimeSpan.FromMilliseconds(50),
            LeaderMovementResponse(ErrorCode.NotLeaderOrFollower),
            LeaderMovementResponse(ErrorCode.FencedLeaderEpoch),
            LeaderMovementResponse(ErrorCode.NotLeaderOrFollower),
            LeaderMovementResponse(ErrorCode.NotLeaderOrFollower),
            CreateFetchResponse(0, 100));

        await Assert.That(PartitionErrorLevels(logger)).IsEqualTo("Debug,Debug,Warning,Debug");
        await Assert.That(Warnings(logger)).Contains("(3 in a row)");
    }

    [Test]
    public async Task Poll_SessionRejectedByAcknowledgeThenFetch_LogsAtDebugOnly()
    {
        // One expiry can reject both a ShareAcknowledge and the next ShareFetch. The acknowledgement
        // reports its own error, so only the fetch counts toward the session-reset warning.
        var logger = new CapturingLogger();
        int fetches = 0;
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2, includeShareAcknowledge: true)
        {
            ShareFetchHandler = (_, _) => ++fetches switch
            {
                1 => new(CreateFetchResponse(0, 100, 3)),
                2 => new(SessionErrorResponse(ErrorCode.ShareSessionNotFound)),
                3 => new(CreateFetchResponse(0, 200)),
                _ => new(SessionErrorResponse(ErrorCode.None))
            },
            ShareAcknowledgeHandler = (_, _) => new(new ShareAcknowledgeResponse
            {
                ErrorCode = ErrorCode.ShareSessionNotFound,
                Responses = [],
                NodeEndpoints = []
            }),
            MetadataHandler = _ => new(BufferedLeaderMetadata(1))
        };
        await using Fixture fixture = CreateFixture(connection, ShareAcknowledgementMode.Implicit,
            maxPollRecords: 1, valueDeserializer: Serializers.String, retryBackoffMs: 1,
            loggerFactory: new CapturingLoggerFactory(logger));
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using (IAsyncEnumerator<ShareConsumeResult<string, string>> first =
            fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator())
        {
            await Assert.That(await first.MoveNextAsync()).IsTrue();
        }

        await using (IAsyncEnumerator<ShareConsumeResult<string, string>> rejected =
            fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator())
        {
            await Assert.That(async () => await rejected.MoveNextAsync()).Throws<Dekaf.Errors.KafkaException>();
        }

        await using (IAsyncEnumerator<ShareConsumeResult<string, string>> next =
            fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator())
        {
            while (await next.MoveNextAsync() && next.Current.Offset != 200)
            {
            }
        }

        await Assert.That(fetches).IsGreaterThanOrEqualTo(3);
        await Assert.That(LevelsOf(logger, "ShareFetch session on broker")).IsEqualTo("Debug");
        await Assert.That(Warnings(logger)).IsEmpty();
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
    private static Task<string> PollAfterFetchResponsesAsync(
        CapturingLogger logger, params ShareFetchResponse[] responses)
    {
        return PollAfterFetchResponsesAsync(logger, TimeSpan.Zero, responses);
    }

    /// <summary>
    /// Serves each response after a fetch after the first <paramref name="delay"/> late. The
    /// retry backoff and fetch wait are 1 ms, so any delay outlasts the backoff streak window.
    /// </summary>
    private static async Task<string> PollAfterFetchResponsesAsync(
        CapturingLogger logger, TimeSpan delay, params ShareFetchResponse[] responses)
    {
        var queue = new Queue<ShareFetchResponse>(responses);
        int served = 0;
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2)
        {
            // Fetches after the last response (prefetch) find nothing new.
            ShareFetchHandler = async (_, cancellationToken) =>
            {
                if (!queue.TryDequeue(out ShareFetchResponse? response))
                {
                    return SessionErrorResponse(ErrorCode.None);
                }

                if (served++ > 0 && delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken);
                }

                return response;
            },
            MetadataHandler = _ => new(BufferedLeaderMetadata(1))
        };
        await using Fixture fixture = CreateFixture(connection, ShareAcknowledgementMode.Implicit,
            valueDeserializer: Serializers.String, retryBackoffMs: 1,
            fetchMaxWaitMs: delay > TimeSpan.Zero ? 1 : 200,
            retryBackoffMaxMs: delay > TimeSpan.Zero ? 1 : null,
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
