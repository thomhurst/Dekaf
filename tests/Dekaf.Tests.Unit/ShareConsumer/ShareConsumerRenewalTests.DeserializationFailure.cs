using System.Buffers;
using System.Text;
using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;

namespace Dekaf.Tests.Unit.ShareConsumer;

public sealed partial class ShareConsumerRenewalTests
{
    private const string Malformed = "malformed";

    public enum FailingDeserializer
    {
        Synchronous,
        Prepared,
        FailedPreparation
    }

    [Test]
    [MatrixDataSource]
    public async Task Poll_MalformedRecord_ReturnsValidPrefix_ThrowsRecord_AndContinues(
        [Matrix(false, true)] bool malformedKey,
        [Matrix(FailingDeserializer.Synchronous, FailingDeserializer.Prepared, FailingDeserializer.FailedPreparation)]
        FailingDeserializer kind,
        [Matrix(ShareAcknowledgementMode.Implicit, ShareAcknowledgementMode.Explicit)] ShareAcknowledgementMode mode)
    {
        (string Key, string Value) bad = malformedKey ? (Malformed, "bad-value") : ("bad-key", Malformed);
        CapturingConnection connection = FailureConnection([("k0", "v0"), bad, ("k2", "v2")]);
        await using Fixture fixture = CreateFailureFixture(connection, kind, mode);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        (List<long> offsets, RecordDeserializationException failure) = await PollUntilFailureAsync(fixture.Consumer, stop.Token);

        await Assert.That(offsets).IsEquivalentTo([42L]);
        await Assert.That(failure.Origin).IsEqualTo(malformedKey ? DeserializationExceptionOrigin.Key : DeserializationExceptionOrigin.Value);
        await Assert.That(failure.TopicPartition).IsEqualTo(new TopicPartition("topic", 0));
        await Assert.That(failure.Offset).IsEqualTo(43L);
        await Assert.That(failure.InnerException).IsTypeOf<FormatException>();
        await Assert.That(Encoding.UTF8.GetString(failure.KeyData!)).IsEqualTo(bad.Key);
        await Assert.That(Encoding.UTF8.GetString(failure.ValueData!)).IsEqualTo(bad.Value);
        await Assert.That(failure.Headers.Single().GetValueAsString()).IsEqualTo("header");

        fixture.Consumer.Acknowledge(failure, AcknowledgeType.Reject);
        await using IAsyncEnumerator<ShareConsumeResult<string, string>> next = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator();
        await Assert.That(await next.MoveNextAsync()).IsTrue();
        await Assert.That(next.Current.Offset).IsEqualTo(44L);
        await Assert.That(next.Current.Value).IsEqualTo("v2");
        await Assert.That(connection.ShareFetchRequests.Count).IsEqualTo(1);
        // The outcome is sent before the remaining records are delivered.
        await Assert.That(SentOutcomes(connection)[43L]).IsEqualTo(AcknowledgeType.Reject);
        await Assert.That(SentOutcomes(connection).TryGetValue(42L, out AcknowledgeType first)).IsEqualTo(mode == ShareAcknowledgementMode.Implicit);
        await Assert.That(first).IsEqualTo(mode == ShareAcknowledgementMode.Implicit ? AcknowledgeType.Accept : default);
    }

    [Test]
    [Arguments(ShareAcknowledgementMode.Implicit)]
    [Arguments(ShareAcknowledgementMode.Explicit)]
    public async Task Poll_MalformedRecord_NotAcknowledged_IsReleasedAndNeverAccepted(ShareAcknowledgementMode mode)
    {
        CapturingConnection connection = FailureConnection([("k0", Malformed)]);
        await using Fixture fixture = CreateFailureFixture(connection, FailingDeserializer.Synchronous, mode);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await PollUntilFailureAsync(fixture.Consumer, stop.Token);

        await fixture.Consumer.CommitAsync(stop.Token);

        await Assert.That(SentOutcomes(connection)).IsEquivalentTo(new Dictionary<long, AcknowledgeType> { [42L] = AcknowledgeType.Release });
    }

    [Test]
    [Arguments(FailingDeserializer.Synchronous)]
    [Arguments(FailingDeserializer.FailedPreparation)]
    public async Task Poll_ConsecutiveMalformedRecords_AreThrownOneByOne_AcrossBatches(FailingDeserializer kind)
    {
        CapturingConnection connection = FailureConnection(
            [("k0", Malformed), ("k1", Malformed), ("k2", "v2"), ("k3", Malformed)], recordsPerBatch: 1);
        await using Fixture fixture = CreateFailureFixture(connection, kind, ShareAcknowledgementMode.Explicit);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var failures = new List<long>();
        var delivered = new List<long>();
        for (int poll = 0; poll < 3; poll++)
        {
            (List<long> offsets, RecordDeserializationException failure) = await PollUntilFailureAsync(fixture.Consumer, stop.Token);
            delivered.AddRange(offsets);
            failures.Add(failure.Offset);
            fixture.Consumer.Acknowledge(failure, AcknowledgeType.Accept);
        }

        await Assert.That(failures).IsEquivalentTo([42L, 43L, 45L]);
        await Assert.That(delivered).IsEquivalentTo([44L]);
        await Assert.That(connection.ShareFetchRequests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Poll_UndeliveredFailure_SurvivesIteratorRestart()
    {
        CapturingConnection connection = FailureConnection([("k0", "v0"), ("k1", "v1"), ("k2", Malformed)]);
        await using Fixture fixture = CreateFailureFixture(
            connection, FailingDeserializer.Synchronous, ShareAcknowledgementMode.Explicit);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using (IAsyncEnumerator<ShareConsumeResult<string, string>> first = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator())
        {
            await Assert.That(await first.MoveNextAsync()).IsTrue();
            await Assert.That(await first.MoveNextAsync()).IsTrue();
        }

        (List<long> offsets, RecordDeserializationException failure) = await PollUntilFailureAsync(fixture.Consumer, stop.Token);

        await Assert.That(offsets).IsEmpty();
        await Assert.That(failure.Offset).IsEqualTo(44L);
        await Assert.That(connection.ShareFetchRequests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task SubscriptionChange_WithUndeliveredFailure_ReleasesItsRecord()
    {
        CapturingConnection connection = FailureConnection([("k0", "v0"), ("k1", Malformed), ("k2", "v2")]);
        await using Fixture fixture = CreateFailureFixture(connection, FailingDeserializer.Synchronous, ShareAcknowledgementMode.Explicit);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using (IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator())
        {
            await Assert.That(await poll.MoveNextAsync()).IsTrue();
        }

        fixture.Consumer.Subscribe("other");

        AcknowledgementBatchData released = FlushPendingAcknowledgements(fixture.Consumer)[new("topic", 0)].Single();
        await Assert.That((released.FirstOffset, released.LastOffset)).IsEqualTo((43L, 44L));
        await Assert.That(released.AcknowledgeTypes.Distinct()).IsEquivalentTo([(byte)AcknowledgeType.Release]);
    }

    [Test]
    public async Task AssignmentChange_WithUndeliveredFailure_ReleasesItWithoutThrowing()
    {
        CapturingConnection connection = FailureConnection([("k0", "v0"), ("k1", Malformed)]);
        connection.ShareFetchResponses!.Enqueue(CreateFetchResponse(1, 200));
        await using Fixture fixture = CreateFailureFixture(connection, FailingDeserializer.Synchronous, ShareAcknowledgementMode.Explicit);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using (IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator())
        {
            await Assert.That(await poll.MoveNextAsync()).IsTrue();
        }

        PrepareForPoll(fixture.Consumer, new TopicPartition("topic", 1));
        await using IAsyncEnumerator<ShareConsumeResult<string, string>> next = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator();
        await Assert.That(await next.MoveNextAsync()).IsTrue();

        await Assert.That(next.Current.Partition).IsEqualTo(1);
        await Assert.That(SentOutcomes(connection)[43L]).IsEqualTo(AcknowledgeType.Release);
    }

    [Test]
    public async Task AbandonedAcquisition_OfMalformedRecord_SendsNoAcknowledgement()
    {
        CapturingConnection connection = FailureConnection([("k0", Malformed)]);
        await using Fixture fixture = CreateFailureFixture(connection, FailingDeserializer.Synchronous, ShareAcknowledgementMode.Explicit);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        (_, RecordDeserializationException failure) = await PollUntilFailureAsync(fixture.Consumer, stop.Token);
        var record = (ShareConsumeResult<string, string>)failure.ShareRecord!;

        ((IHostedShareConsumer)fixture.Consumer).AbandonAcquisition(failure.TopicPartition, failure.Offset, record.AcquisitionTopic);
        await fixture.Consumer.CommitAsync(stop.Token);

        await Assert.That(connection.ShareAcknowledgeRequests).IsEmpty();
    }

    [Test]
    public async Task AcknowledgeFailure_RejectsRenewalAndForeignExceptions()
    {
        CapturingConnection connection = FailureConnection([("k0", Malformed)]);
        await using Fixture fixture = CreateFailureFixture(connection, FailingDeserializer.Synchronous, ShareAcknowledgementMode.Explicit);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        (_, RecordDeserializationException failure) = await PollUntilFailureAsync(fixture.Consumer, stop.Token);
        var foreign = new RecordDeserializationException(DeserializationExceptionOrigin.Value, new TopicPartition("topic", 0), 42, 0,
            Dekaf.Consumer.TimestampType.CreateTime, null, null, null, new FormatException());

        await Assert.That(() => fixture.Consumer.Acknowledge(failure, AcknowledgeType.Renew)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => fixture.Consumer.Acknowledge(foreign, AcknowledgeType.Reject)).Throws<ArgumentException>();
    }

    [Test]
    [Arguments(40L, 1)]
    [Arguments(42L, 500)]
    public async Task Poll_MalformedRecord_WithActiveRenewal_IsThrownOnce(long renewedOffset, int maxPollRecords)
    {
        // 40: the replay uses the whole record budget. 42: the failed delivery supersedes the renewed one.
        CapturingConnection connection = FailureConnection([("k0", Malformed)]);
        await using Fixture fixture = CreateFailureFixture(
            connection, FailingDeserializer.Synchronous, ShareAcknowledgementMode.Explicit, maxPollRecords);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        fixture.Consumer.Acknowledge(
            CreateRecord(offset: renewedOffset, acquisitionTopic: fixture.MetadataManager.Metadata.GetTopic("topic")),
            AcknowledgeType.Renew);
        ApplySuccessfulAcknowledgements(fixture.Consumer, FlushPendingAcknowledgements(fixture.Consumer));
        var offsets = new List<long>();

        RecordDeserializationException? failure = await Assert.That(async () =>
        {
            await foreach (ShareConsumeResult<string, string> record in fixture.Consumer.PollAsync(stop.Token))
            {
                offsets.Add(record.Offset);
                if (offsets.Count > 1)
                {
                    break;
                }
            }
        }).Throws<RecordDeserializationException>();

        await Assert.That(failure!.Offset).IsEqualTo(42L);
        await Assert.That(offsets).IsEquivalentTo(renewedOffset == 42L ? Array.Empty<long>() : [renewedOffset]);
    }

    private static async Task<(List<long> Offsets, RecordDeserializationException Failure)> PollUntilFailureAsync(
        KafkaShareConsumer<string, string> consumer, CancellationToken cancellationToken)
    {
        var offsets = new List<long>();
        try
        {
            await foreach (ShareConsumeResult<string, string> record in consumer.PollAsync(cancellationToken))
            {
                offsets.Add(record.Offset);
            }
        }
        catch (RecordDeserializationException failure)
        {
            return (offsets, failure);
        }

        throw new InvalidOperationException("The poll ended without a deserialization failure.");
    }

    private static Dictionary<long, AcknowledgeType> SentOutcomes(CapturingConnection connection)
    {
        var outcomes = new Dictionary<long, AcknowledgeType>();
        foreach (ShareAcknowledgeBatch batch in connection.ShareAcknowledgeRequests
            .SelectMany(request => request.Topics).SelectMany(topic => topic.Partitions)
            .SelectMany(partition => partition.AcknowledgementBatches))
        {
            long offset = batch.FirstOffset;
            foreach (byte type in ExpandAcknowledgementTypes(batch.FirstOffset, batch.LastOffset, batch.AcknowledgeTypes))
            {
                outcomes[offset++] = (AcknowledgeType)type;
            }
        }

        return outcomes;
    }

    private static Fixture CreateFailureFixture(CapturingConnection connection, FailingDeserializer kind,
        ShareAcknowledgementMode mode, int maxPollRecords = 500)
    {
        Fixture fixture = CreateFixture(connection, mode, maxPollRecords,
            valueDeserializer: CreateMalformedDeserializer(kind), keyDeserializer: CreateMalformedDeserializer(kind));
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        return fixture;
    }

    private static IDeserializer<string> CreateMalformedDeserializer(FailingDeserializer kind)
    {
        return kind == FailingDeserializer.Synchronous
            ? new MalformedDeserializer()
            : new MalformedPreparer(kind == FailingDeserializer.FailedPreparation);
    }

    private static CapturingConnection FailureConnection(
        (string Key, string Value)[] records, int recordsPerBatch = int.MaxValue, int offsetStep = 1)
    {
        var buffer = new ArrayBufferWriter<byte>();
        long baseOffset = 42L;
        foreach ((string Key, string Value)[] chunk in records.Chunk(recordsPerBatch))
        {
            using var batch = new RecordBatch
            {
                BaseOffset = baseOffset,
                LastOffsetDelta = (chunk.Length * offsetStep) - 1,
                Records = chunk.Select((record, index) => new Record
                {
                    OffsetDelta = index * offsetStep,
                    Key = Encoding.UTF8.GetBytes(record.Key),
                    Value = Encoding.UTF8.GetBytes(record.Value),
                    Headers = [new Header("test", "header"u8.ToArray())],
                    HeaderCount = 1
                }).ToList()
            };
            batch.Write(buffer);
            baseOffset += chunk.Length * offsetStep;
        }

        return new CapturingConnection(ApiKey.ShareFetch, 2, includeShareAcknowledge: true)
        {
            ShareFetchResponses = new([new ShareFetchResponse
            {
                ErrorCode = ErrorCode.None,
                NodeEndpoints = [],
                Responses = [new ShareFetchResponseTopic
                {
                    TopicId = s_topicId,
                    Partitions = [new ShareFetchResponsePartition
                    {
                        PartitionIndex = 0,
                        CurrentLeader = new(),
                        RecordBytes = buffer.WrittenMemory,
                        AcquiredRecords = [new ShareFetchAcquiredRecords
                        {
                            FirstOffset = 42,
                            LastOffset = 42 + (records.Length * offsetStep) - 1,
                            DeliveryCount = 1
                        }]
                    }]
                }]
            }]),
            ShareAcknowledgeResponse = CreateAcknowledgeResponse((0, ErrorCode.None))
        };
    }

    private class MalformedDeserializer : IDeserializer<string>
    {
        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            string text = Encoding.UTF8.GetString(data.Span);
            return text == Malformed ? throw new FormatException("malformed") : text;
        }
    }

    private sealed class MalformedPreparer(bool failPreparation) : MalformedDeserializer, IAsyncDeserializerPreparer<string>
    {
        public bool TryDeserialize(ReadOnlyMemory<byte> data, SerializationContext context, out string value)
        {
            if (failPreparation && Encoding.UTF8.GetString(data.Span) == Malformed)
            {
                value = string.Empty;
                return false;
            }

            value = Deserialize(data, context);
            return true;
        }

        public async ValueTask PrepareAsync(ReadOnlyMemory<byte> data, SerializationContext context, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            throw new FormatException("malformed");
        }
    }
}
