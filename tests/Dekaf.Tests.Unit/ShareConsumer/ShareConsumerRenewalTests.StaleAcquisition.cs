using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.ShareConsumer;

namespace Dekaf.Tests.Unit.ShareConsumer;

public sealed partial class ShareConsumerRenewalTests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Timeout(10_000)]
    public async Task RecreatedTopic_CommitsCurrentRecordAndReportsBothAcquisitionIds(
        bool inline, bool refresh, CancellationToken cancellationToken)
    {
        var staleId = Guid.NewGuid();
        ShareAcknowledgementCommitResult[]? outcomes = null;
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2, includeShareAcknowledge: true)
        {
            ShareFetchResponses = new([CreateFetchResponse(0, 42, topicId: staleId), CreateFetchResponse(0, 42), CreateFetchResponse(0, 43)]),
            MetadataHandler = _ => new(BufferedLeaderMetadata(1))
        };
        await using Fixture fixture = CreateFixture(connection, acknowledgementCommitCallback: results => outcomes = results.ToArray());
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        fixture.MetadataManager.Metadata.Update(BufferedLeaderMetadata(1, staleId));
        await using IAsyncEnumerator<ShareConsumeResult<string, string>> records = fixture.Consumer.PollAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
        await Assert.That(await records.MoveNextAsync()).IsTrue();
        ShareConsumeResult<string, string> old = records.Current;
        fixture.MetadataManager.Metadata.Update(BufferedLeaderMetadata(1));
        await Assert.That(await records.MoveNextAsync()).IsTrue();
        ShareConsumeResult<string, string> current = records.Current;
        AcknowledgeType currentType = inline ? AcknowledgeType.Reject : AcknowledgeType.Renew;
        if (inline)
        {
            fixture.Consumer.Acknowledge(current, currentType);
        }

        fixture.Consumer.Acknowledge(old, AcknowledgeType.Release);
        if (!inline)
        {
            fixture.Consumer.Acknowledge(current, currentType);
        }

        if (refresh)
        {
            fixture.MetadataManager.Metadata.Update(BufferedLeaderMetadata(-1, Guid.Empty));
        }

        if (inline)
        {
            await Assert.That(await records.MoveNextAsync()).IsTrue();
            ShareFetchRequestTopic topic = connection.ShareFetchRequests[^1].Topics.Single();
            await Assert.That(topic.TopicId).IsEqualTo(current.TopicId);
            await Assert.That(topic.Partitions.Single().AcknowledgementBatches!.Single().AcknowledgeTypes)
                .IsEquivalentTo([(byte)currentType]);
        }
        else
        {
            await Assert.That(async () => await fixture.Consumer.CommitAsync(cancellationToken)).Throws<KafkaException>();
            ShareAcknowledgeTopic topic = connection.ShareAcknowledgeRequests.Single().Topics.Single();
            await Assert.That(topic.TopicId).IsEqualTo(current.TopicId);
            await Assert.That(topic.Partitions.Single().AcknowledgementBatches.Single().AcknowledgeTypes)
                .IsEquivalentTo([(byte)currentType]);
            await Assert.That(GetActiveRenewedRecords(fixture.Consumer, new HashSet<TopicPartition> { new("topic", 0) }).Single()).IsSameReferenceAs(current);
        }

        await Assert.That(outcomes!).Count().IsEqualTo(2);
        ShareAcknowledgementCommitResult stale = outcomes!.Single(outcome => outcome.TopicId == old.TopicId);
        ShareAcknowledgementCommitResult accepted = outcomes!.Single(outcome => outcome.TopicId == current.TopicId);
        await Assert.That(((KafkaException)stale.Exception!).ErrorCode).IsEqualTo(ErrorCode.InvalidRecordState);
        await Assert.That(accepted.Succeeded).IsTrue();
        await Assert.That(CopyOffsets(stale.Offsets)).IsEquivalentTo([42L]);
        await Assert.That(CopyOffsets(accepted.Offsets)).IsEquivalentTo([42L]);
        await Assert.That(HasPendingAcknowledgements(fixture.Consumer)).IsFalse();
    }

    [Test]
    [Timeout(10_000)]
    public async Task RecreatedTopic_StopsReplayingPreviousTopicsRenewal(CancellationToken cancellationToken)
    {
        var replacement = Guid.NewGuid();
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2, includeShareAcknowledge: true)
        {
            ShareFetchResponses = new([CreateFetchResponse(0, 42), CreateFetchResponse(0, 42, topicId: replacement)])
        };
        await using Fixture fixture = CreateFixture(connection);
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        await using IAsyncEnumerator<ShareConsumeResult<string, string>> records = fixture.Consumer.PollAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
        await Assert.That(await records.MoveNextAsync()).IsTrue();
        fixture.Consumer.Acknowledge(records.Current, AcknowledgeType.Renew);
        await fixture.Consumer.CommitAsync(cancellationToken);
        fixture.MetadataManager.Metadata.Update(BufferedLeaderMetadata(1, replacement));

        await Assert.That(await records.MoveNextAsync()).IsTrue();
        await Assert.That(records.Current.TopicId).IsEqualTo(replacement);
        await Assert.That(RenewedRecordStateCount(fixture.Consumer)).IsZero();
    }

    [Test]
    [Timeout(10_000)]
    public async Task RequeuedBatchGap_CannotOverrideReplacementAtSameOffset(CancellationToken cancellationToken)
    {
        ShareAcknowledgementCommitResult[]? outcomes = null;
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2, includeShareAcknowledge: true)
        {
            ShareFetchResponses = new([CreateFetchResponse(0, 42), CreateFetchResponse(0, 43)])
        };
        await using Fixture fixture = CreateFixture(connection, acknowledgementCommitCallback: results => outcomes = results.ToArray());
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        await using IAsyncEnumerator<ShareConsumeBatch<string, string>> batches = fixture.Consumer.PollBatchesAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
        await Assert.That(await batches.MoveNextAsync()).IsTrue();

        // Restore the gap just as a failed inline fetch does, with its original acquisition ID.
        var old = new Dekaf.Metadata.TopicInfo { Name = "topic", TopicId = Guid.NewGuid(), Partitions = [] };
        var gaps = new AcquisitionBatches { AcquisitionTopic = old };
        gaps.Add(new AcknowledgementBatchData(42, 42, AcknowledgementBatchData.GapTypes));
        var failed = new Dictionary<TopicPartition, List<AcknowledgementBatchData>> { [batches.Current.TopicPartition] = gaps };
        InvokePrivate(fixture.Consumer, "RequeueAcknowledgements", failed);
        foreach (ShareBatchRecord<string, string> record in batches.Current)
        {
            batches.Current.Acknowledge(record, AcknowledgeType.Reject);
        }

        await Assert.That(await batches.MoveNextAsync()).IsTrue();
        ShareFetchRequestTopic topic = connection.ShareFetchRequests[^1].Topics.Single();
        await Assert.That(topic.TopicId).IsEqualTo(s_topicId);
        await Assert.That(topic.Partitions.Single().AcknowledgementBatches!.Single().AcknowledgeTypes)
            .IsEquivalentTo([(byte)AcknowledgeType.Reject]);
        await Assert.That(outcomes!).Count().IsEqualTo(2);
        ShareAcknowledgementCommitResult stale = outcomes!.Single(outcome => outcome.TopicId == old.TopicId);
        await Assert.That(((KafkaException)stale.Exception!).ErrorCode).IsEqualTo(ErrorCode.InvalidRecordState);
        await Assert.That(stale.Offsets.Length).IsZero();
        ShareAcknowledgementCommitResult current = outcomes!.Single(outcome => outcome.TopicId == s_topicId);
        await Assert.That(current.Succeeded).IsTrue();
        await Assert.That(CopyOffsets(current.Offsets)).IsEquivalentTo([42L]);
    }

    [Test]
    public async Task Poll_InlineStaleAcquisition_DropsFailedPartitionAndReportsIt()
    {
        using var cancellation = new CancellationTokenSource();
        ShareAcknowledgementCommitResult[]? outcomes = null;
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2)
        {
            ShareFetchResponse = new ShareFetchResponse
            {
                ErrorCode = ErrorCode.None,
                Responses =
                [
                    new ShareFetchResponseTopic
                    {
                        TopicId = s_topicId,
                        Partitions =
                        [
                            new ShareFetchResponsePartition
                            {
                                PartitionIndex = 0,
                                AcknowledgeErrorCode = ErrorCode.TopicAuthorizationFailed,
                                CurrentLeader = new ShareFetchLeaderIdAndEpoch(),
                                AcquiredRecords = []
                            },
                            new ShareFetchResponsePartition
                            {
                                PartitionIndex = 1,
                                AcknowledgeErrorCode = ErrorCode.InvalidRecordState,
                                CurrentLeader = new ShareFetchLeaderIdAndEpoch(),
                                AcquiredRecords = []
                            }
                        ]
                    }
                ],
                NodeEndpoints = []
            },
            OnSend = cancellation.Cancel
        };
        await using Fixture fixture = CreateFixture(connection,
            acknowledgementCommitCallback: results => outcomes = results.ToArray());
        PrepareForPoll(
            fixture.Consumer,
            new TopicPartition("topic", 0),
            new TopicPartition("topic", 1));
        fixture.Consumer.Subscribe("topic");
        EstablishSessions(fixture.Consumer, 1);
        fixture.Consumer.Acknowledge(CreateRecord(partition: 0, offset: 40), AcknowledgeType.Accept);
        fixture.Consumer.Acknowledge(CreateRecord(partition: 1, offset: 41), AcknowledgeType.Accept);

        await using IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync(cancellation.Token).GetAsyncEnumerator();
        await poll.MoveNextAsync();

        // The broker no longer holds partition 1's acquisition, so resending can never succeed.
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> pending = FlushPendingAcknowledgements(fixture.Consumer);
        await Assert.That(pending.Keys).IsEquivalentTo([new TopicPartition("topic", 0)]);
        ShareAcknowledgementCommitResult stale = outcomes!.Single(outcome => outcome.TopicPartition.Partition == 1);
        await Assert.That(((KafkaException)stale.Exception!).ErrorCode).IsEqualTo(ErrorCode.InvalidRecordState);
    }

    [Test]
    public async Task Poll_InlineStaleRenewal_ReleasesRenewalState()
    {
        using var cancellation = new CancellationTokenSource();
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2)
        {
            ShareFetchResponse = new ShareFetchResponse
            {
                ErrorCode = ErrorCode.None,
                AcquisitionLockTimeoutMs = 30_000,
                Responses =
                [
                    new ShareFetchResponseTopic
                    {
                        TopicId = s_topicId,
                        Partitions =
                        [
                            new ShareFetchResponsePartition
                            {
                                PartitionIndex = 0,
                                AcknowledgeErrorCode = ErrorCode.InvalidRecordState,
                                CurrentLeader = new ShareFetchLeaderIdAndEpoch(),
                                AcquiredRecords = []
                            }
                        ]
                    }
                ],
                NodeEndpoints = []
            },
            OnSend = cancellation.Cancel
        };
        await using Fixture fixture = CreateFixture(connection);
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        EstablishSessions(fixture.Consumer, 1);
        fixture.Consumer.Acknowledge(CreateRecord(), AcknowledgeType.Renew);
        await Assert.That(RenewedRecordStateCount(fixture.Consumer)).IsEqualTo(1);

        await using IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync(cancellation.Token).GetAsyncEnumerator();
        await poll.MoveNextAsync();

        // The dropped renewal never succeeds, so its state and retained batch owner must not linger.
        await Assert.That(RenewedRecordStateCount(fixture.Consumer)).IsEqualTo(0);
        await Assert.That(HasPendingAcknowledgements(fixture.Consumer)).IsFalse();
    }

    private static int RenewedRecordStateCount(KafkaShareConsumer<string, string> consumer)
    {
        return (typeof(KafkaShareConsumer<string, string>)
            .GetField("_renewedRecords", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(consumer) as System.Collections.ICollection)?.Count ?? 0;
    }

    [Test]
    public async Task Commit_StaleAcquisition_ReportsWithoutRequeue()
    {
        ShareAcknowledgementCommitResult[]? outcomes = null;
        var connection = new CapturingConnection(ApiKey.ShareAcknowledge, 2)
        {
            ShareAcknowledgeResponse = CreateAcknowledgeResponse(
                (0, ErrorCode.TopicAuthorizationFailed),
                (1, ErrorCode.InvalidRecordState))
        };
        await using Fixture fixture = CreateFixture(
            connection,
            acknowledgementCommitCallback: results => outcomes = results.ToArray());
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Acknowledge(CreateRecord(partition: 0, offset: 40));
        fixture.Consumer.Acknowledge(CreateRecord(partition: 1, offset: 41));

        await Assert.That(async () => await fixture.Consumer.CommitAsync())
            .Throws<KafkaException>();

        await Assert.That(((KafkaException)outcomes![1].Exception!).ErrorCode)
            .IsEqualTo(ErrorCode.InvalidRecordState);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> pending = FlushPendingAcknowledgements(fixture.Consumer);
        await Assert.That(pending.Keys).IsEquivalentTo([new TopicPartition("topic", 0)]);
    }

    [Test]
    public async Task AbandonAcquisition_StopsRenewalReplayWithoutAcknowledging()
    {
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2);
        await using Fixture fixture = CreateFixture(connection);
        var assignment = new HashSet<TopicPartition> { new("topic", 0) };
        PrepareForPoll(fixture.Consumer);
        var hosted = (IHostedShareConsumer)fixture.Consumer;
        ShareConsumeResult<string, string> record = CreateRecord();
        fixture.Consumer.Acknowledge(record, AcknowledgeType.Renew);
        ApplySuccessfulAcknowledgements(fixture.Consumer, RenewalAcknowledgements());
        FlushPendingAcknowledgements(fixture.Consumer);
        await Assert.That(GetActiveRenewedRecords(fixture.Consumer, assignment)).HasSingleItem();

        hosted.AbandonAcquisition(new(record.Topic, record.Partition), record.Offset, record.AcquisitionTopic);

        await Assert.That(GetActiveRenewedRecords(fixture.Consumer, assignment)).IsEmpty();
        await Assert.That(HasPendingAcknowledgements(fixture.Consumer)).IsFalse();
    }
}
