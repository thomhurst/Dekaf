using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.ShareConsumer;

namespace Dekaf.Tests.Unit.ShareConsumer;

// An application that stops between the batches of a fetch must get the unread ones from its next poll,
// instead of waiting for their acquisition locks to expire (#4496).
public sealed partial class ShareConsumerRenewalTests
{
    [Test]
    [MatrixDataSource]
    public async Task PollBatches_StoppedBetweenBatches_DeliversTheUnreadBatchesOnTheNextPolls(
        [Matrix(false, true)] bool cancel,
        [Matrix(ShareAcknowledgementMode.Implicit, ShareAcknowledgementMode.Explicit)] ShareAcknowledgementMode mode)
    {
        CapturingConnection connection = FailureConnection([("k0", "v0"), ("k1", "v1"), ("k2", "v2")], recordsPerBatch: 1);
        connection.ShareFetchResponses!.Enqueue(CreateFetchResponse(0, 200));
        await using Fixture fixture = CreateFailureFixture(connection, FailingDeserializer.Synchronous, mode);

        for (int index = 0; index < 3; index++)
        {
            // Cancelling after the last batch leaves nothing to keep, so it must not fetch either.
            List<(long Offset, string Value)> records = await ReadOneBatchAsync(fixture.Consumer, cancel);
            await Assert.That(records).IsEquivalentTo([(42L + index, $"v{index}")]);
            await Assert.That(connection.ShareFetchRequests.Count).IsEqualTo(1);
        }

        // The outcomes of earlier batches are sent before the next unread one is delivered.
        await Assert.That(SentOutcomes(connection)).IsEquivalentTo(mode == ShareAcknowledgementMode.Implicit
            ? new Dictionary<long, AcknowledgeType> { [42L] = AcknowledgeType.Accept, [43L] = AcknowledgeType.Accept }
            : []);
        int acknowledgeRequests = connection.ShareAcknowledgeRequests.Count;

        // Nothing is left, so the next poll fetches and carries the last outcome inline.
        await Assert.That((await ReadOneBatchAsync(fixture.Consumer, cancel)).Single().Offset).IsEqualTo(200L);
        await Assert.That(connection.ShareFetchRequests.Count).IsEqualTo(2);
        await Assert.That(connection.ShareAcknowledgeRequests.Count).IsEqualTo(acknowledgeRequests);
    }

    [Test]
    public async Task PollBatches_LeftBeforeLaterPartition_DeliversItOnTheNextPoll()
    {
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2, includeShareAcknowledge: true)
        {
            ShareFetchResponses = new([new ShareFetchResponse
            {
                ErrorCode = ErrorCode.None,
                NodeEndpoints = [],
                Responses = [new ShareFetchResponseTopic
                {
                    TopicId = s_topicId,
                    Partitions = [.. CreateFetchResponse(0, 100).Responses[0].Partitions, .. CreateFetchResponse(1, 300).Responses[0].Partitions]
                }]
            }])
        };
        await using Fixture fixture = CreateFailureFixture(connection, FailingDeserializer.Synchronous, ShareAcknowledgementMode.Explicit);
        PrepareForPoll(fixture.Consumer, new TopicPartition("topic", 0), new TopicPartition("topic", 1));

        await Assert.That((await ReadOneBatchAsync(fixture.Consumer)).Single().Offset).IsEqualTo(100L);
        await Assert.That((await ReadOneBatchAsync(fixture.Consumer)).Single().Offset).IsEqualTo(300L);
        await Assert.That(connection.ShareFetchRequests.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PollBatches_LeftBeforeFailureIsThrown_ReportsItOnTheNextPoll(bool failureIsLast)
    {
        (string Key, string Value)[] records = failureIsLast
            ? [("k0", "v0"), ("k1", Malformed)]
            : [("k0", "v0"), ("k1", Malformed), ("k2", "v2")];
        CapturingConnection connection = FailureConnection(records);
        connection.ShareFetchResponses!.Enqueue(CreateFetchResponse(0, 200));
        await using Fixture fixture = CreateFailureFixture(connection, FailingDeserializer.Synchronous, ShareAcknowledgementMode.Implicit);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Assert.That(await ReadOneBatchAsync(fixture.Consumer)).IsEquivalentTo([(42L, "v0")]);

        (List<long> offsets, RecordDeserializationException failure) = await PollBatchesUntilFailureAsync(fixture.Consumer, stop.Token);

        await Assert.That(offsets).IsEmpty();
        await Assert.That(failure.Offset).IsEqualTo(43L);
        await Assert.That(connection.ShareFetchRequests.Count).IsEqualTo(1);
        fixture.Consumer.Acknowledge(failure, AcknowledgeType.Reject);
        // The failure is reported once, and the records after it follow.
        await Assert.That((await ReadOneBatchAsync(fixture.Consumer)).Single().Offset).IsEqualTo(failureIsLast ? 200L : 44L);
        await Assert.That(SentOutcomes(connection)).IsEquivalentTo(new Dictionary<long, AcknowledgeType>
        {
            [42L] = AcknowledgeType.Accept,
            [43L] = AcknowledgeType.Reject
        });
    }

    [Test]
    public async Task PollBatches_LeftBeforeTrailingGap_AcknowledgesItOnTheNextPoll()
    {
        // A record at 42; the broker acquired 42 and 43.
        CapturingConnection connection = FailureConnection([("k0", "v0")], offsetStep: 2);
        connection.ShareFetchResponses!.Enqueue(CreateFetchResponse(0, 200));
        await using Fixture fixture = CreateFailureFixture(connection, FailingDeserializer.Synchronous, ShareAcknowledgementMode.Implicit);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Assert.That(await ReadOneBatchAsync(fixture.Consumer)).IsEquivalentTo([(42L, "v0")]);
        await Assert.That((await ReadOneBatchAsync(fixture.Consumer)).Single().Offset).IsEqualTo(200L);

        IEnumerable<byte> inlineTypes = connection.ShareFetchRequests[^1].Topics
            .SelectMany(topic => topic.Partitions).SelectMany(partition => partition.AcknowledgementBatches ?? [])
            .Where(batch => batch.FirstOffset <= 43 && batch.LastOffset >= 43).SelectMany(batch => batch.AcknowledgeTypes);
        await Assert.That(inlineTypes).Contains((byte)AcknowledgeType.Gap);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Stop_AfterLeavingBetweenBatches_ClosesTheSession_AndDeliversNothingMore(bool unsubscribe)
    {
        CapturingConnection connection = FailureConnection([("k0", "v0"), ("k1", Malformed), ("k2", "v2")]);
        await using Fixture fixture = CreateFailureFixture(connection, FailingDeserializer.Synchronous, ShareAcknowledgementMode.Implicit);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Assert.That(await ReadOneBatchAsync(fixture.Consumer)).IsEquivalentTo([(42L, "v0")]);

        if (unsubscribe)
        {
            fixture.Consumer.Unsubscribe();
            await using IAsyncEnumerator<ShareConsumeBatch<string, string>> next = fixture.Consumer.PollBatchesAsync(stop.Token).GetAsyncEnumerator();
            await Assert.That(await next.MoveNextAsync()).IsFalse();
        }

        await fixture.Consumer.CloseAsync(stop.Token);

        // Closing the share session releases every record that was not acknowledged.
        int closingEpoch = unsubscribe
            ? connection.ShareAcknowledgeRequests[^1].ShareSessionEpoch
            : connection.ShareFetchRequests[^1].ShareSessionEpoch;
        await Assert.That(closingEpoch).IsEqualTo(ShareSessionManager.CloseEpoch);
        await Assert.That(SentOutcomes(connection)).IsEquivalentTo(new Dictionary<long, AcknowledgeType> { [42L] = AcknowledgeType.Release });
    }

    [Test]
    public async Task PollBatches_LeftAfterResubscribing_DoesNotDeliverReleasedRecords()
    {
        CapturingConnection connection = FailureConnection([("k0", "v0"), ("k1", "v1")], recordsPerBatch: 1);
        await using Fixture fixture = CreateFailureFixture(connection, FailingDeserializer.Synchronous, ShareAcknowledgementMode.Explicit);
        await foreach (ShareConsumeBatch<string, string> _ in fixture.Consumer.PollBatchesAsync())
        {
            // Unsubscribe releases the unread records, so leaving the loop must not keep them.
            fixture.Consumer.Unsubscribe();
            fixture.Consumer.Subscribe("topic");
            break;
        }

        object? detached = typeof(KafkaShareConsumer<string, string>)
            .GetField("_detachedFetch", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(fixture.Consumer);
        await Assert.That(detached).IsNull();
    }

    private static async Task<List<(long Offset, string Value)>> ReadOneBatchAsync(
        KafkaShareConsumer<string, string> consumer, bool cancel = false)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using IAsyncEnumerator<ShareConsumeBatch<string, string>> poll = consumer.PollBatchesAsync(stop.Token).GetAsyncEnumerator();
        await Assert.That(await poll.MoveNextAsync()).IsTrue();
        List<(long Offset, string Value)> records = ReadBatchValues(poll.Current);
        if (cancel)
        {
            await stop.CancelAsync();
            await Assert.That(async () => await poll.MoveNextAsync()).Throws<OperationCanceledException>();
        }

        return records;
    }
}
