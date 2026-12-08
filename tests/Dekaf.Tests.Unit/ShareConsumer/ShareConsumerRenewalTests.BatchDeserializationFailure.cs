using System.Text;
using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;

namespace Dekaf.Tests.Unit.ShareConsumer;

public sealed partial class ShareConsumerRenewalTests
{
    [Test]
    [MatrixDataSource]
    public async Task PollBatches_MalformedRecord_ReturnsValidPrefix_ThrowsRecord_AndContinues(
        [Matrix(false, true)] bool malformedKey,
        [Matrix(FailingDeserializer.Synchronous, FailingDeserializer.Prepared, FailingDeserializer.FailedPreparation)]
        FailingDeserializer kind,
        [Matrix(ShareAcknowledgementMode.Implicit, ShareAcknowledgementMode.Explicit)] ShareAcknowledgementMode mode)
    {
        (string Key, string Value) bad = malformedKey ? (Malformed, "bad-value") : ("bad-key", Malformed);
        CapturingConnection connection = FailureConnection([("k0", "v0"), bad, ("k2", "v2")]);
        await using Fixture fixture = CreateFailureFixture(connection, kind, mode);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        (List<long> offsets, RecordDeserializationException failure) = await PollBatchesUntilFailureAsync(fixture.Consumer, stop.Token);

        await Assert.That(offsets).IsEquivalentTo([42L]);
        await Assert.That(failure.Origin).IsEqualTo(malformedKey ? DeserializationExceptionOrigin.Key : DeserializationExceptionOrigin.Value);
        await Assert.That(failure.TopicPartition).IsEqualTo(new TopicPartition("topic", 0));
        await Assert.That(failure.Offset).IsEqualTo(43L);
        await Assert.That(failure.InnerException).IsTypeOf<FormatException>();
        await Assert.That(Encoding.UTF8.GetString(failure.KeyData!)).IsEqualTo(bad.Key);
        await Assert.That(Encoding.UTF8.GetString(failure.ValueData!)).IsEqualTo(bad.Value);
        await Assert.That(failure.Headers.Single().Key).IsEqualTo("test");
        await Assert.That(failure.Headers.Single().GetValueAsString()).IsEqualTo("header");

        fixture.Consumer.Acknowledge(failure, AcknowledgeType.Reject);
        await using IAsyncEnumerator<ShareConsumeBatch<string, string>> next = fixture.Consumer.PollBatchesAsync(stop.Token).GetAsyncEnumerator();
        await Assert.That(await next.MoveNextAsync()).IsTrue();
        await Assert.That(ReadBatchValues(next.Current)).IsEquivalentTo([(44L, "v2")]);
        await Assert.That(connection.ShareFetchRequests.Count).IsEqualTo(1);
        // The outcome is sent before the remaining records are delivered.
        await Assert.That(SentOutcomes(connection)).IsEquivalentTo(mode == ShareAcknowledgementMode.Implicit
            ? new Dictionary<long, AcknowledgeType> { [42L] = AcknowledgeType.Accept, [43L] = AcknowledgeType.Reject }
            : new Dictionary<long, AcknowledgeType> { [43L] = AcknowledgeType.Reject });
    }

    [Test]
    [Arguments(ShareAcknowledgementMode.Implicit)]
    [Arguments(ShareAcknowledgementMode.Explicit)]
    public async Task PollBatches_MalformedRecord_NotAcknowledged_IsReleased_AndCannotBeAcknowledgedLater(ShareAcknowledgementMode mode)
    {
        CapturingConnection connection = FailureConnection([("k0", Malformed)]);
        await using Fixture fixture = CreateFailureFixture(connection, FailingDeserializer.Synchronous, mode);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        (_, RecordDeserializationException failure) = await PollBatchesUntilFailureAsync(fixture.Consumer, stop.Token);

        await fixture.Consumer.CommitAsync(stop.Token);

        await Assert.That(SentOutcomes(connection)).IsEquivalentTo(new Dictionary<long, AcknowledgeType> { [42L] = AcknowledgeType.Release });
        await Assert.That(() => fixture.Consumer.Acknowledge(failure, AcknowledgeType.Reject)).Throws<InvalidOperationException>();
        await Assert.That(() => fixture.Consumer.Acknowledge(failure, AcknowledgeType.Renew)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task PollBatches_MalformedRecord_CannotBeAcknowledgedThroughAnotherConsumer()
    {
        CapturingConnection connection = FailureConnection([("k0", Malformed)]);
        await using Fixture fixture = CreateFailureFixture(connection, FailingDeserializer.Synchronous, ShareAcknowledgementMode.Explicit);
        await using Fixture other = CreateFailureFixture(
            FailureConnection([("k0", "v0")]), FailingDeserializer.Synchronous, ShareAcknowledgementMode.Explicit);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        (_, RecordDeserializationException failure) = await PollBatchesUntilFailureAsync(fixture.Consumer, stop.Token);

        await Assert.That(() => other.Consumer.Acknowledge(failure, AcknowledgeType.Reject)).Throws<ArgumentException>();

        await fixture.Consumer.CommitAsync(stop.Token);
        await Assert.That(SentOutcomes(connection)).IsEquivalentTo(new Dictionary<long, AcknowledgeType> { [42L] = AcknowledgeType.Release });
    }

    [Test]
    [Arguments(FailingDeserializer.Synchronous, 1)]
    [Arguments(FailingDeserializer.Synchronous, 10)]
    [Arguments(FailingDeserializer.FailedPreparation, 1)]
    [Arguments(FailingDeserializer.FailedPreparation, 10)]
    public async Task PollBatches_ConsecutiveMalformedRecords_AreThrownOneByOne(FailingDeserializer kind, int recordsPerBatch)
    {
        CapturingConnection connection = FailureConnection(
            [("k0", Malformed), ("k1", Malformed), ("k2", "v2"), ("k3", Malformed)], recordsPerBatch);
        connection.ShareFetchResponses!.Enqueue(CreateFetchResponse(0, 200));
        await using Fixture fixture = CreateFailureFixture(connection, kind, ShareAcknowledgementMode.Explicit);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var failures = new List<long>();
        var delivered = new List<long>();
        for (int poll = 0; poll < 3; poll++)
        {
            (List<long> offsets, RecordDeserializationException failure) = await PollBatchesUntilFailureAsync(fixture.Consumer, stop.Token);
            delivered.AddRange(offsets);
            failures.Add(failure.Offset);
            fixture.Consumer.Acknowledge(failure, AcknowledgeType.Accept);
        }

        await Assert.That(failures).IsEquivalentTo([42L, 43L, 45L]);
        await Assert.That(delivered).IsEquivalentTo([44L]);
        await Assert.That(connection.ShareFetchRequests.Count).IsEqualTo(1);

        // Nothing is left of the first fetch, so the next poll starts another one.
        await using IAsyncEnumerator<ShareConsumeBatch<string, string>> next = fixture.Consumer.PollBatchesAsync(stop.Token).GetAsyncEnumerator();
        await Assert.That(await next.MoveNextAsync()).IsTrue();
        await Assert.That(ReadBatchValues(next.Current).Single().Offset).IsEqualTo(200L);
        await Assert.That(connection.ShareFetchRequests.Count).IsEqualTo(2);
    }

    [Test]
    public async Task PollBatches_MalformedRecord_InSparseBatch_AcknowledgesOnlyMissingOffsetsAsGaps()
    {
        // Records at 42, 44 and 46; the broker acquired 42 to 47.
        CapturingConnection connection = FailureConnection([("k0", "v0"), ("k1", Malformed), ("k2", "v2")], offsetStep: 2);
        connection.ShareFetchResponses!.Enqueue(CreateFetchResponse(0, 200));
        await using Fixture fixture = CreateFailureFixture(connection, FailingDeserializer.Synchronous, ShareAcknowledgementMode.Implicit);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        (List<long> offsets, RecordDeserializationException failure) = await PollBatchesUntilFailureAsync(fixture.Consumer, stop.Token);
        await Assert.That(offsets).IsEquivalentTo([42L]);
        await Assert.That(failure.Offset).IsEqualTo(44L);
        fixture.Consumer.Acknowledge(failure, AcknowledgeType.Reject);

        await using IAsyncEnumerator<ShareConsumeBatch<string, string>> next = fixture.Consumer.PollBatchesAsync(stop.Token).GetAsyncEnumerator();
        await Assert.That(await next.MoveNextAsync()).IsTrue();
        await Assert.That(ReadBatchValues(next.Current)).IsEquivalentTo([(46L, "v2")]);
        await fixture.Consumer.CommitAsync(stop.Token);

        await Assert.That(SentOutcomes(connection)).IsEquivalentTo(new Dictionary<long, AcknowledgeType>
        {
            [42L] = AcknowledgeType.Accept,
            [43L] = AcknowledgeType.Gap,
            [44L] = AcknowledgeType.Reject,
            [45L] = AcknowledgeType.Gap,
            [46L] = AcknowledgeType.Accept
        });
    }

    [Test]
    public async Task PollBatches_MalformedRecord_ContinuesWithLaterPartitions()
    {
        CapturingConnection connection = FailureConnection([("k0", Malformed)]);
        ShareFetchResponse response = connection.ShareFetchResponses!.Dequeue();
        connection.ShareFetchResponses.Enqueue(new ShareFetchResponse
        {
            ErrorCode = ErrorCode.None,
            NodeEndpoints = [],
            Responses = [new ShareFetchResponseTopic
            {
                TopicId = s_topicId,
                Partitions = [.. CreateFetchResponse(1, 100).Responses[0].Partitions, .. response.Responses[0].Partitions,
                    .. CreateFetchResponse(2, 300).Responses[0].Partitions]
            }]
        });
        await using Fixture fixture = CreateFailureFixture(connection, FailingDeserializer.Synchronous, ShareAcknowledgementMode.Explicit);
        PrepareForPoll(fixture.Consumer, new TopicPartition("topic", 0), new TopicPartition("topic", 1), new TopicPartition("topic", 2));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        (List<long> offsets, _) = await PollBatchesUntilFailureAsync(fixture.Consumer, stop.Token);
        await Assert.That(offsets).IsEquivalentTo([100L]);

        await using IAsyncEnumerator<ShareConsumeBatch<string, string>> next = fixture.Consumer.PollBatchesAsync(stop.Token).GetAsyncEnumerator();
        await Assert.That(await next.MoveNextAsync()).IsTrue();

        await Assert.That(next.Current.TopicPartition.Partition).IsEqualTo(2);
        await Assert.That(connection.ShareFetchRequests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task PollBatches_CancelledPreparation_DeliversTheBatchOnTheNextPoll()
    {
        CapturingConnection connection = FailureConnection([("k0", "v0"), ("k1", "v1")]);
        var preparer = new BlockingPreparer();
        await using Fixture fixture = CreateFixture(connection, ShareAcknowledgementMode.Explicit, valueDeserializer: preparer);
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        using (var cancellation = new CancellationTokenSource())
        {
            await using IAsyncEnumerator<ShareConsumeBatch<string, string>> cancelled = fixture.Consumer.PollBatchesAsync(cancellation.Token).GetAsyncEnumerator();
            Task<bool> pending = cancelled.MoveNextAsync().AsTask();
            await preparer.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await cancellation.CancelAsync();
            await Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(10))).Throws<OperationCanceledException>();
        }

        preparer.Ready = true;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using IAsyncEnumerator<ShareConsumeBatch<string, string>> next = fixture.Consumer.PollBatchesAsync(stop.Token).GetAsyncEnumerator();
        await Assert.That(await next.MoveNextAsync()).IsTrue();

        await Assert.That(ReadBatchValues(next.Current)).IsEquivalentTo([(42L, "v0"), (43L, "v1")]);
        await Assert.That(connection.ShareFetchRequests.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Stop_AfterBatchFailure_SendsItsOutcome_AndDeliversNothingMore(bool unsubscribe)
    {
        CapturingConnection connection = FailureConnection([("k0", Malformed), ("k1", "v1")]);
        await using Fixture fixture = CreateFailureFixture(connection, FailingDeserializer.Synchronous, ShareAcknowledgementMode.Explicit);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        (_, RecordDeserializationException failure) = await PollBatchesUntilFailureAsync(fixture.Consumer, stop.Token);
        fixture.Consumer.Acknowledge(failure, AcknowledgeType.Reject);

        if (unsubscribe)
        {
            fixture.Consumer.Unsubscribe();
            await using IAsyncEnumerator<ShareConsumeBatch<string, string>> next = fixture.Consumer.PollBatchesAsync(stop.Token).GetAsyncEnumerator();
            await Assert.That(await next.MoveNextAsync()).IsFalse();
        }

        await fixture.Consumer.CloseAsync(stop.Token);

        await Assert.That(SentOutcomes(connection)).IsEquivalentTo(new Dictionary<long, AcknowledgeType> { [42L] = AcknowledgeType.Reject });
        await Assert.That(() => fixture.Consumer.Acknowledge(failure, AcknowledgeType.Accept)).Throws<InvalidOperationException>();
    }

    private static List<(long Offset, string Value)> ReadBatchValues(ShareConsumeBatch<string, string> batch)
    {
        var records = new List<(long Offset, string Value)>();
        foreach (ShareBatchRecord<string, string> record in batch)
        {
            records.Add((record.Offset, record.Value));
        }

        return records;
    }

    private static async Task<(List<long> Offsets, RecordDeserializationException Failure)> PollBatchesUntilFailureAsync(
        KafkaShareConsumer<string, string> consumer, CancellationToken cancellationToken)
    {
        var offsets = new List<long>();
        try
        {
            await foreach (ShareConsumeBatch<string, string> batch in consumer.PollBatchesAsync(cancellationToken))
            {
                offsets.AddRange(ReadBatchValues(batch).Select(record => record.Offset));
            }
        }
        catch (RecordDeserializationException failure)
        {
            return (offsets, failure);
        }

        throw new InvalidOperationException("The poll ended without a deserialization failure.");
    }

    private sealed class BlockingPreparer : MalformedDeserializer, IAsyncDeserializerPreparer<string>
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Ready;

        public bool TryDeserialize(ReadOnlyMemory<byte> data, SerializationContext context, out string value)
        {
            value = Deserialize(data, context);
            return Ready || value != "v1";
        }

        public async ValueTask PrepareAsync(ReadOnlyMemory<byte> data, SerializationContext context, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }
}
