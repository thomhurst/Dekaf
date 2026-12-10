using System.Buffers;
using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Dekaf.Tests.Unit.ShareConsumer;

public sealed partial class ShareConsumerRenewalTests
{
    private static readonly Guid s_topicId = Guid.Parse("01234567-89ab-cdef-0123-456789abcdef");

    [Test]
    public async Task ShareFetch_Renewal_UsesV2AndZeroFetchLimits()
    {
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2);
        await using Fixture fixture = CreateFixture(connection);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> acknowledgements = MixedAcknowledgements();

        await InvokeShareFetchAsync(
            fixture.Consumer,
            acknowledgements,
            [new TopicPartition("topic", 0), new TopicPartition("topic", 1)]);

        ShareFetchRequest request = connection.ShareFetchRequest!;
        await Assert.That(connection.LastApiVersion).IsEqualTo((short)2);
        await Assert.That(request.IsRenewAck).IsTrue();
        await Assert.That(request.MaxWaitMs).IsEqualTo(0);
        await Assert.That(request.MinBytes).IsEqualTo(0);
        await Assert.That(request.MaxBytes).IsEqualTo(0);
        await Assert.That(request.MaxRecords).IsEqualTo(0);
        await Assert.That(request.BatchSize).IsEqualTo(0);
        byte[] acknowledgementTypes = request.Topics[0].Partitions
            .SelectMany(static partition => partition.AcknowledgementBatches!)
            .SelectMany(static batch => batch.AcknowledgeTypes)
            .ToArray();
        await Assert.That(acknowledgementTypes).Contains((byte)AcknowledgeType.Accept);
        await Assert.That(acknowledgementTypes).Contains((byte)AcknowledgeType.Renew);
        await Assert.That(acknowledgementTypes).Contains((byte)AcknowledgeType.Reject);
    }

    [Test]
    public async Task ShareFetch_Renewal_OnV1Broker_SendsOtherPartitionsWithoutRenewal()
    {
        var connection = new CapturingConnection(ApiKey.ShareFetch, 1);
        await using Fixture fixture = CreateFixture(connection);

        await InvokeShareFetchAsync(
            fixture.Consumer,
            MixedAcknowledgements(),
            [new TopicPartition("topic", 0), new TopicPartition("topic", 1)]);

        ShareFetchRequest request = connection.ShareFetchRequest!;
        await Assert.That(connection.SendCount).IsEqualTo(1);
        await Assert.That(request.IsRenewAck).IsFalse();
        await Assert.That(request.MaxWaitMs).IsGreaterThan(0);
        await Assert.That(AcknowledgedPartitions(request)).IsEquivalentTo([0]);
    }

    [Test]
    public async Task ShareAcknowledge_Renewal_UsesV2AndPublishesLockTimeout()
    {
        var connection = new CapturingConnection(ApiKey.ShareAcknowledge, 2)
        {
            ShareAcknowledgeResponse = new ShareAcknowledgeResponse
            {
                ErrorCode = ErrorCode.None,
                AcquisitionLockTimeoutMs = 45_000,
                Responses = [],
                NodeEndpoints = []
            }
        };
        await using Fixture fixture = CreateFixture(connection);

        await InvokeShareAcknowledgeAsync(fixture, RenewalAcknowledgements());

        await Assert.That(connection.LastApiVersion).IsEqualTo((short)2);
        await Assert.That(connection.ShareAcknowledgeRequest!.IsRenewAck).IsTrue();
        await Assert.That(fixture.Consumer.AcquisitionLockTimeoutMs).IsEqualTo(45_000);
        await Assert.That(GetSessionEpoch(fixture.Consumer, 1)).IsEqualTo(1);
    }

    [Test]
    public async Task ShareAcknowledge_OnlyRenewal_OnV1Broker_SendsNothing()
    {
        var connection = new CapturingConnection(ApiKey.ShareAcknowledge, 1);
        await using Fixture fixture = CreateFixture(connection);

        await InvokeShareAcknowledgeAsync(fixture, RenewalAcknowledgements());

        await Assert.That(connection.SendCount).IsEqualTo(0);
    }

    [Test]
    public async Task Commit_RenewalOnV1Broker_SendsOtherPartitionsAndDropsRenewal()
    {
        ShareAcknowledgementCommitResult[]? outcomes = null;
        var connection = new CapturingConnection(ApiKey.ShareAcknowledge, 1);
        await using Fixture fixture = CreateFixture(
            connection,
            acknowledgementCommitCallback: results => outcomes = results.ToArray());
        PrepareForPoll(
            fixture.Consumer,
            new TopicPartition("topic", 0),
            new TopicPartition("topic", 1));
        fixture.Consumer.Acknowledge(CreateRecord(partition: 0, offset: 39), AcknowledgeType.Accept);
        fixture.Consumer.Acknowledge(CreateRecord(partition: 0, offset: 40), AcknowledgeType.Renew);
        fixture.Consumer.Acknowledge(CreateRecord(partition: 1, offset: 41), AcknowledgeType.Accept);

        BrokerVersionException? exception = await Assert.That(async () => await fixture.Consumer.CommitAsync())
            .Throws<BrokerVersionException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnsupportedVersion);
        await Assert.That(connection.ShareAcknowledgeRequests).HasSingleItem();
        ShareAcknowledgeRequest first = connection.ShareAcknowledgeRequests[0];
        await Assert.That(first.IsRenewAck).IsFalse();
        await Assert.That(first.Topics.SelectMany(static topic => topic.Partitions)
                .Select(static partition => partition.PartitionIndex).ToArray())
            .IsEquivalentTo([1]);
        await Assert.That(outcomes!.Single(static outcome => outcome.TopicPartition.Partition == 0).Exception)
            .IsTypeOf<BrokerVersionException>();
        await Assert.That(outcomes!.Single(static outcome => outcome.TopicPartition.Partition == 1).Succeeded)
            .IsTrue();
        await Assert.That(GetActiveRenewedRecords(fixture.Consumer, new HashSet<TopicPartition> { new("topic", 0) }))
            .IsEmpty();

        // The Renew is not queued again, so the next commit sends the partition's Accept and succeeds.
        await fixture.Consumer.CommitAsync();

        await Assert.That(connection.ShareAcknowledgeRequests).Count().IsEqualTo(2);
        ShareAcknowledgePartition retried = connection.ShareAcknowledgeRequests[1].Topics.Single().Partitions.Single();
        await Assert.That(retried.PartitionIndex).IsEqualTo(0);
        ShareAcknowledgeBatch retriedBatch = retried.AcknowledgementBatches.Single();
        await Assert.That(retriedBatch.FirstOffset).IsEqualTo(39);
        await Assert.That(retriedBatch.LastOffset).IsEqualTo(39);
        await Assert.That(retriedBatch.AcknowledgeTypes).IsEquivalentTo(new[] { (byte)AcknowledgeType.Accept });
        await Assert.That(HasPendingAcknowledgements(fixture.Consumer)).IsFalse();
    }

    [Test]
    public async Task Acknowledge_Renewal_InImplicitMode_IsRejected()
    {
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2);
        await using Fixture fixture = CreateFixture(connection, ShareAcknowledgementMode.Implicit);

        await Assert.That(() => fixture.Consumer.Acknowledge(CreateRecord(), AcknowledgeType.Renew))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task ShareFetch_RenewalFlag_IsScopedToBrokerPartitions()
    {
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2);
        await using Fixture fixture = CreateFixture(connection);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> acknowledgements = MixedAcknowledgements();

        await InvokeShareFetchAsync(
            fixture.Consumer,
            acknowledgements,
            [new TopicPartition("topic", 0)]);
        await Assert.That(connection.ShareFetchRequest!.IsRenewAck).IsFalse();
        await Assert.That(connection.ShareFetchRequest.MaxWaitMs).IsGreaterThan(0);

        await InvokeShareFetchAsync(
            fixture.Consumer,
            acknowledgements,
            [new TopicPartition("topic", 1)]);
        await Assert.That(connection.ShareFetchRequest!.IsRenewAck).IsTrue();
        await Assert.That(connection.ShareFetchRequest.MaxWaitMs).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Poll_AcquisitionTimestamp_UsesEachBrokerResponseAndSurvivesBuffering(bool bufferRecords)
    {
        long[] received = new long[2];
        var first = new CapturingConnection(ApiKey.ShareFetch, 2)
        {
            ShareFetchResponse = CreateFetchResponse(partition: 0, offset: 42, recordCount: 2),
            OnSend = () => received[0] = System.Diagnostics.Stopwatch.GetTimestamp()
        };
        var second = new CapturingConnection(ApiKey.ShareFetch, 2, brokerId: 2)
        {
            ShareFetchResponse = CreateFetchResponse(partition: 1, offset: 100),
            OnSend = () => received[1] = System.Diagnostics.Stopwatch.GetTimestamp()
        };
        await using Fixture fixture = CreateFixture(first, secondConnection: second);
        var hosted = (IHostedShareConsumer)fixture.Consumer;
        hosted.ObserveAcknowledgements(static _ =>
        {
        });
        PrepareForPoll(fixture.Consumer, new TopicPartition("topic", 0), new TopicPartition("topic", 1));
        fixture.Consumer.Subscribe("topic");
        if (bufferRecords)
        {
            ShareConsumeResult<string, string> renewed = CreateRecord(acquisitionTopic: fixture.MetadataManager.Metadata.GetTopic("topic"));
            fixture.Consumer.Acknowledge(renewed, AcknowledgeType.Renew);
            ApplySuccessfulAcknowledgements(fixture.Consumer, FlushPendingAcknowledgements(fixture.Consumer));
        }

        await using IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync().GetAsyncEnumerator();
        var timestamps = new Dictionary<int, long>();
        for (int index = 0; index < 3; index++)
        {
            await Assert.That(await poll.MoveNextAsync()).IsTrue();
            long timestamp = hosted.AcquisitionStartedTimestamp;
            long responseBoundary = received[poll.Current.Partition];
            await Assert.That(timestamp).IsGreaterThanOrEqualTo(responseBoundary);
            long lastResponseBoundary = Math.Max(received[0], received[1]);
            if (responseBoundary < lastResponseBoundary)
            {
                await Assert.That(timestamp).IsLessThan(lastResponseBoundary);
            }

            if (timestamps.TryGetValue(poll.Current.Partition, out long earlierRecordTimestamp))
            {
                await Assert.That(timestamp).IsEqualTo(earlierRecordTimestamp);
            }

            timestamps[poll.Current.Partition] = timestamp;
        }

        await Assert.That(timestamps.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Poll_RenewalSuccess_ReplaysRecordAndPublishesLockTimeout()
    {
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2)
        {
            ShareFetchResponse = new ShareFetchResponse
            {
                ErrorCode = ErrorCode.None,
                AcquisitionLockTimeoutMs = 30_000,
                Responses = [],
                NodeEndpoints = []
            }
        };
        await using Fixture fixture = CreateFixture(connection);
        ShareConsumeResult<string, string> record = CreateRecord();
        var hosted = (IHostedShareConsumer)fixture.Consumer;
        hosted.ObserveAcknowledgements(static _ =>
        {
        });
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        fixture.Consumer.Acknowledge(record, AcknowledgeType.Renew);

        long beforePoll = System.Diagnostics.Stopwatch.GetTimestamp();
        await using IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync().GetAsyncEnumerator();
        bool moved = await poll.MoveNextAsync();

        await Assert.That(moved).IsTrue();
        await Assert.That(ReferenceEquals(poll.Current, record)).IsTrue();
        await Assert.That(fixture.Consumer.AcquisitionLockTimeoutMs).IsEqualTo(30_000);
        await Assert.That(fixture.Consumer.RenewedRecordReplayCount).IsEqualTo(1);
        await Assert.That(hosted.AcquisitionStartedTimestamp).IsGreaterThanOrEqualTo(beforePoll);
    }

    [Test]
    public async Task Poll_FetchedRecord_ReservesBudgetBeforeRenewalReplay()
    {
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2)
        {
            ShareFetchResponse = CreateFetchResponse(partition: 0, offset: 100)
        };
        await using Fixture fixture = CreateFixture(connection, maxPollRecords: 1);
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        fixture.Consumer.Acknowledge(CreateRecord(), AcknowledgeType.Renew);
        ApplySuccessfulAcknowledgements(fixture.Consumer, RenewalAcknowledgements());
        FlushPendingAcknowledgements(fixture.Consumer);

        await using IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync().GetAsyncEnumerator();
        bool moved = await poll.MoveNextAsync();

        await Assert.That(moved).IsTrue();
        await Assert.That(poll.Current.Offset).IsEqualTo(100);
        var assignment = new HashSet<TopicPartition> { new("topic", 0) };
        await Assert.That(GetActiveRenewedRecords(fixture.Consumer, assignment)).HasSingleItem();
    }

    [Test]
    public async Task Commit_RenewalRetry_PreservesEachSuccessfulResponseTimeForReplay()
    {
        var received = new List<long>();
        CapturingConnection connection = null!;
        connection = new CapturingConnection(ApiKey.ShareAcknowledge, 2, supportShareFetch: true)
        {
            ShareAcknowledgeResponses = new Queue<ShareAcknowledgeResponse>(
            [
                CreateAcknowledgeResponse((0, ErrorCode.None), (1, ErrorCode.RequestTimedOut)),
                CreateAcknowledgeResponse((1, ErrorCode.None))
            ]),
            OnSend = () =>
            {
                if (connection.ShareAcknowledgeRequests.Count > received.Count)
                {
                    received.Add(System.Diagnostics.Stopwatch.GetTimestamp());
                }
            }
        };
        await using Fixture fixture = CreateFixture(connection);
        var hosted = (IHostedShareConsumer)fixture.Consumer;
        hosted.ObserveAcknowledgements(static _ =>
        {
        });
        PrepareForPoll(fixture.Consumer, new TopicPartition("topic", 0), new TopicPartition("topic", 1));
        fixture.Consumer.Subscribe("topic");
        fixture.Consumer.Acknowledge(CreateRecord(partition: 0, offset: 40), AcknowledgeType.Renew);
        fixture.Consumer.Acknowledge(CreateRecord(partition: 1, offset: 41), AcknowledgeType.Renew);

        await fixture.Consumer.CommitAsync();
        long beforeReplay = System.Diagnostics.Stopwatch.GetTimestamp();
        await Assert.That(received.Count).IsEqualTo(2);
        await using IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync().GetAsyncEnumerator();
        for (int index = 0; index < 2; index++)
        {
            await Assert.That(await poll.MoveNextAsync()).IsTrue();
            int partition = poll.Current.Partition;
            await Assert.That(hosted.AcquisitionStartedTimestamp).IsGreaterThanOrEqualTo(received[partition]);
            await Assert.That(hosted.AcquisitionStartedTimestamp).IsLessThanOrEqualTo(beforeReplay);
            if (partition == 0)
            {
                await Assert.That(hosted.AcquisitionStartedTimestamp).IsLessThan(received[1]);
            }
        }
    }

    [Test]
    public async Task Poll_TerminalDispositionSkipsRemainingRenewedSnapshot()
    {
        await using Fixture fixture = CreateFixture(new CapturingConnection(ApiKey.ShareFetch, 2));
        var hosted = (IHostedShareConsumer)fixture.Consumer;
        hosted.ObserveAcknowledgements(static _ =>
        {
        });
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        ShareConsumeResult<string, string> first = CreateRecord(offset: 42);
        ShareConsumeResult<string, string> second = CreateRecord(offset: 43);
        fixture.Consumer.Acknowledge(first, AcknowledgeType.Renew);
        fixture.Consumer.Acknowledge(second, AcknowledgeType.Renew);
        using var cancellation = new CancellationTokenSource();
        await using IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync(cancellation.Token).GetAsyncEnumerator();
        await Assert.That(await poll.MoveNextAsync()).IsTrue();

        fixture.Consumer.Acknowledge(first, AcknowledgeType.Accept);
        fixture.Consumer.Acknowledge(second, AcknowledgeType.Accept);
        await cancellation.CancelAsync();

        await Assert.That(await poll.MoveNextAsync()).IsFalse();
    }

    [Test]
    public async Task Poll_MaxPollRecords_ProcessesEveryBrokerResponse()
    {
        var firstConnection = new CapturingConnection(ApiKey.ShareFetch, 2)
        {
            ShareFetchResponse = CreateFetchResponse(partition: 0, offset: 100)
        };
        var secondConnection = new CapturingConnection(ApiKey.ShareFetch, 2, brokerId: 2)
        {
            ShareFetchResponse = new ShareFetchResponse
            {
                ErrorCode = ErrorCode.None,
                Responses = [],
                NodeEndpoints = []
            }
        };
        await using Fixture fixture = CreateFixture(
            firstConnection,
            maxPollRecords: 1,
            secondConnection: secondConnection);
        PrepareForPoll(
            fixture.Consumer,
            new TopicPartition("topic", 0),
            new TopicPartition("topic", 1));
        fixture.Consumer.Subscribe("topic");

        await using IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync().GetAsyncEnumerator();
        bool moved = await poll.MoveNextAsync();

        await Assert.That(moved).IsTrue();
        await Assert.That(poll.Current.Offset).IsEqualTo(100);
        await Assert.That(GetSessionEpoch(fixture.Consumer, 1)).IsEqualTo(1);
        await Assert.That(GetSessionEpoch(fixture.Consumer, 2)).IsEqualTo(1);
    }

    [Test]
    public async Task Poll_RenewalOnV1Broker_SendsOtherAcknowledgementsAndDropsRenewal()
    {
        using var cancellation = new CancellationTokenSource();
        ShareAcknowledgementCommitResult[]? outcomes = null;
        var connection = new CapturingConnection(ApiKey.ShareFetch, 1)
        {
            OnSend = cancellation.Cancel
        };
        await using Fixture fixture = CreateFixture(
            connection,
            acknowledgementCommitCallback: results => outcomes = results.ToArray());
        PrepareForPoll(
            fixture.Consumer,
            new TopicPartition("topic", 0),
            new TopicPartition("topic", 1));
        fixture.Consumer.Subscribe("topic");
        EstablishSessions(fixture.Consumer, 1);
        fixture.Consumer.Acknowledge(CreateRecord(partition: 0, offset: 39), AcknowledgeType.Accept);
        fixture.Consumer.Acknowledge(CreateRecord(partition: 0, offset: 40), AcknowledgeType.Renew);
        fixture.Consumer.Acknowledge(CreateRecord(partition: 1, offset: 41), AcknowledgeType.Accept);

        await using IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync(cancellation.Token).GetAsyncEnumerator();
        await poll.MoveNextAsync();

        ShareFetchRequest request = connection.ShareFetchRequest!;
        await Assert.That(request.IsRenewAck).IsFalse();
        await Assert.That(AcknowledgedPartitions(request)).IsEquivalentTo([1]);
        await Assert.That(GetSessionEpoch(fixture.Consumer, 1)).IsEqualTo(2);
        await Assert.That(outcomes!.Single(static outcome => outcome.TopicPartition.Partition == 0).Exception)
            .IsTypeOf<BrokerVersionException>();
        await Assert.That(GetActiveRenewedRecords(fixture.Consumer, new HashSet<TopicPartition> { new("topic", 0) }))
            .IsEmpty();

        // The Renew is not queued again; the partition's Accept goes out with the next request.
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> pending = FlushPendingAcknowledgements(fixture.Consumer);
        await Assert.That(pending.Keys).IsEquivalentTo([new TopicPartition("topic", 0)]);
        AcknowledgementBatchData batch = pending[new TopicPartition("topic", 0)].Single();
        await Assert.That(batch.FirstOffset).IsEqualTo(39);
        await Assert.That(batch.LastOffset).IsEqualTo(39);
        await Assert.That(batch.AcknowledgeTypes).IsEquivalentTo(new[] { (byte)AcknowledgeType.Accept });
    }

    [Test]
    public async Task Poll_TransportFailureWithAcknowledgements_RequeuesFailedBrokerAndProcessesSuccessfulBroker()
    {
        using var cancellation = new CancellationTokenSource();
        var firstConnection = new CapturingConnection(ApiKey.ShareFetch, 2)
        {
            ShareFetchException = new KafkaException(
                ErrorCode.RequestTimedOut,
                "simulated timeout"),
            OnSend = cancellation.Cancel
        };
        var secondConnection = new CapturingConnection(ApiKey.ShareFetch, 2, brokerId: 2)
        {
            ShareFetchResponse = new ShareFetchResponse
            {
                ErrorCode = ErrorCode.None,
                Responses = [],
                NodeEndpoints = []
            }
        };
        await using Fixture fixture = CreateFixture(
            firstConnection,
            secondConnection: secondConnection);
        PrepareForPoll(
            fixture.Consumer,
            new TopicPartition("topic", 0),
            new TopicPartition("topic", 1));
        fixture.Consumer.Subscribe("topic");
        EstablishSessions(fixture.Consumer, 1, 2);
        fixture.Consumer.Acknowledge(CreateRecord(partition: 0, offset: 40), AcknowledgeType.Renew);
        fixture.Consumer.Acknowledge(CreateRecord(partition: 1, offset: 41), AcknowledgeType.Accept);

        await using IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync(cancellation.Token).GetAsyncEnumerator();
        await Assert.That(await poll.MoveNextAsync()).IsFalse();

        // A failed request that carried acknowledgements is not retried: its session is gone,
        // and the request that opens the next one cannot carry them.
        await Assert.That(firstConnection.ShareFetchRequests).HasSingleItem();
        await Assert.That(GetSessionEpoch(fixture.Consumer, 1)).IsEqualTo(0);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> pending = FlushPendingAcknowledgements(fixture.Consumer);
        await Assert.That(pending.Keys).IsEquivalentTo([new TopicPartition("topic", 0)]);
        await Assert.That(GetSessionEpoch(fixture.Consumer, 2)).IsEqualTo(2);
    }

    [Test]
    public async Task Poll_CancelledRetry_WithoutAcknowledgements_StopsAndProcessesSuccessfulBroker()
    {
        using var cancellation = new CancellationTokenSource();
        var firstConnection = new CapturingConnection(ApiKey.ShareFetch, 2)
        {
            ShareFetchException = new KafkaException(
                ErrorCode.RequestTimedOut,
                "simulated timeout"),
            OnSend = cancellation.Cancel
        };
        var secondConnection = new CapturingConnection(ApiKey.ShareFetch, 2, brokerId: 2);
        await using Fixture fixture = CreateFixture(
            firstConnection,
            secondConnection: secondConnection);
        PrepareForPoll(
            fixture.Consumer,
            new TopicPartition("topic", 0),
            new TopicPartition("topic", 1));
        fixture.Consumer.Subscribe("topic");
        EstablishSessions(fixture.Consumer, 1, 2);
        fixture.Consumer.Acknowledge(CreateRecord(partition: 1, offset: 41), AcknowledgeType.Accept);

        await using IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync(cancellation.Token).GetAsyncEnumerator();
        await Assert.That(async () => await poll.MoveNextAsync())
            .Throws<OperationCanceledException>();

        await Assert.That(HasPendingAcknowledgements(fixture.Consumer)).IsFalse();
        await Assert.That(GetSessionEpoch(fixture.Consumer, 1)).IsEqualTo(0);
        await Assert.That(GetSessionEpoch(fixture.Consumer, 2)).IsEqualTo(2);
    }

    [Test]
    public async Task Poll_CancelledResponseRetry_RequeuesFailedBrokerAndProcessesSuccessfulBroker()
    {
        using var cancellation = new CancellationTokenSource();
        var firstConnection = new CapturingConnection(ApiKey.ShareFetch, 2)
        {
            ShareFetchResponse = new ShareFetchResponse
            {
                ErrorCode = ErrorCode.RequestTimedOut,
                Responses = [],
                NodeEndpoints = []
            },
            OnSend = cancellation.Cancel
        };
        var secondConnection = new CapturingConnection(ApiKey.ShareFetch, 2, brokerId: 2)
        {
            ShareFetchResponse = new ShareFetchResponse
            {
                ErrorCode = ErrorCode.None,
                Responses = [],
                NodeEndpoints = []
            }
        };
        await using Fixture fixture = CreateFixture(
            firstConnection,
            secondConnection: secondConnection);
        PrepareForPoll(
            fixture.Consumer,
            new TopicPartition("topic", 0),
            new TopicPartition("topic", 1));
        fixture.Consumer.Subscribe("topic");
        EstablishSessions(fixture.Consumer, 1, 2);
        fixture.Consumer.Acknowledge(CreateRecord(partition: 0, offset: 42), AcknowledgeType.Renew);
        fixture.Consumer.Acknowledge(CreateRecord(partition: 1, offset: 43), AcknowledgeType.Accept);

        await using IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync(cancellation.Token).GetAsyncEnumerator();
        await Assert.That(async () => await poll.MoveNextAsync())
            .Throws<OperationCanceledException>();

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> pending = FlushPendingAcknowledgements(fixture.Consumer);
        await Assert.That(pending.Keys).IsEquivalentTo([new TopicPartition("topic", 0)]);
        await Assert.That(GetSessionEpoch(fixture.Consumer, 2)).IsEqualTo(2);
    }

    [Test]
    public async Task Poll_InlineAcknowledgementError_RequeuesAndDoesNotReplayRenewal()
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
                                AcknowledgeErrorCode = ErrorCode.TopicAuthorizationFailed,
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
        var assignment = new HashSet<TopicPartition> { new("topic", 0) };
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        fixture.Consumer.Acknowledge(CreateRecord(), AcknowledgeType.Renew);

        await using IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync(cancellation.Token).GetAsyncEnumerator();
        bool moved = await poll.MoveNextAsync();

        await Assert.That(moved).IsFalse();
        await Assert.That(GetActiveRenewedRecords(fixture.Consumer, assignment)).IsEmpty();
        await Assert.That(HasPendingAcknowledgements(fixture.Consumer)).IsTrue();
    }

    [Test]
    public async Task Poll_InlineAcknowledgementError_RequeuesOnlyFailedPartition()
    {
        using var cancellation = new CancellationTokenSource();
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
                                AcknowledgeErrorCode = ErrorCode.None,
                                CurrentLeader = new ShareFetchLeaderIdAndEpoch(),
                                AcquiredRecords = []
                            },
                            new ShareFetchResponsePartition
                            {
                                PartitionIndex = 1,
                                AcknowledgeErrorCode = ErrorCode.TopicAuthorizationFailed,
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
        PrepareForPoll(
            fixture.Consumer,
            new TopicPartition("topic", 0),
            new TopicPartition("topic", 1));
        fixture.Consumer.Subscribe("topic");
        EstablishSessions(fixture.Consumer, 1);
        fixture.Consumer.Acknowledge(CreateRecord(partition: 0, offset: 40), AcknowledgeType.Accept);
        fixture.Consumer.Acknowledge(CreateRecord(partition: 1, offset: 41), AcknowledgeType.Renew);

        await using IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync(cancellation.Token).GetAsyncEnumerator();
        await poll.MoveNextAsync();

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> pending = FlushPendingAcknowledgements(fixture.Consumer);
        await Assert.That(pending.Keys).IsEquivalentTo([new TopicPartition("topic", 1)]);
    }

    [Test]
    public async Task Commit_PartitionError_RequeuesOnlyFailedPartition()
    {
        var connection = new CapturingConnection(ApiKey.ShareAcknowledge, 2)
        {
            ShareAcknowledgeResponse = new ShareAcknowledgeResponse
            {
                ErrorCode = ErrorCode.None,
                Responses =
                [
                    new ShareAcknowledgeResponseTopic
                    {
                        TopicId = s_topicId,
                        Partitions =
                        [
                            new ShareAcknowledgeResponsePartition
                            {
                                PartitionIndex = 0,
                                ErrorCode = ErrorCode.None,
                                CurrentLeader = new ShareAcknowledgeLeaderIdAndEpoch()
                            },
                            new ShareAcknowledgeResponsePartition
                            {
                                PartitionIndex = 1,
                                ErrorCode = ErrorCode.TopicAuthorizationFailed,
                                CurrentLeader = new ShareAcknowledgeLeaderIdAndEpoch()
                            }
                        ]
                    }
                ],
                NodeEndpoints = []
            }
        };
        await using Fixture fixture = CreateFixture(connection);
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Acknowledge(CreateRecord(partition: 0, offset: 40), AcknowledgeType.Accept);
        fixture.Consumer.Acknowledge(CreateRecord(partition: 1, offset: 41), AcknowledgeType.Renew);

        await Assert.That(async () => await fixture.Consumer.CommitAsync())
            .Throws<KafkaException>();

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> pending = FlushPendingAcknowledgements(fixture.Consumer);
        await Assert.That(pending.Keys).IsEquivalentTo([new TopicPartition("topic", 1)]);
    }

    [Test]
    public async Task Commit_RetriablePartitionError_RetriesOnlyFailedPartition()
    {
        var connection = new CapturingConnection(ApiKey.ShareAcknowledge, 2)
        {
            ShareAcknowledgeResponses = new Queue<ShareAcknowledgeResponse>(
            [
                CreateAcknowledgeResponse(
                    (0, ErrorCode.None),
                    (1, ErrorCode.RequestTimedOut)),
                CreateAcknowledgeResponse((1, ErrorCode.None))
            ])
        };
        await using Fixture fixture = CreateFixture(connection);
        Dekaf.Telemetry.ShareConsumerTelemetryMetrics metrics = EnableShareTelemetry(fixture.Consumer);
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Acknowledge(CreateRecord(partition: 0, offset: 40), AcknowledgeType.Accept);
        fixture.Consumer.Acknowledge(CreateRecord(partition: 1, offset: 41), AcknowledgeType.Renew);

        await fixture.Consumer.CommitAsync();

        await Assert.That(connection.ShareAcknowledgeRequests).Count().IsEqualTo(2);
        int[] retryPartitions = connection.ShareAcknowledgeRequests[1].Topics
            .SelectMany(static topic => topic.Partitions)
            .Select(static partition => partition.PartitionIndex)
            .ToArray();
        await Assert.That(retryPartitions).IsEquivalentTo([1]);
        await Assert.That(HasPendingAcknowledgements(fixture.Consumer)).IsFalse();
        await Assert.That(ShareMetricValue(metrics, "acknowledgements.send.total")).IsEqualTo(3d);
        await Assert.That(ShareMetricValue(metrics, "acknowledgements.error.total")).IsEqualTo(1d);
    }

    [Test]
    public async Task Commit_Success_ReportsOrderedPartitionOutcomes()
    {
        ShareAcknowledgementCommitResult[]? outcomes = null;
        var connection = new CapturingConnection(ApiKey.ShareAcknowledge, 2);
        await using Fixture fixture = CreateFixture(
            connection,
            acknowledgementCommitCallback: results => outcomes = results.ToArray());
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Acknowledge(CreateRecord(partition: 1, offset: 41));
        fixture.Consumer.Acknowledge(CreateRecord(partition: 0, offset: 42));
        fixture.Consumer.Acknowledge(CreateRecord(partition: 0, offset: 40));

        await fixture.Consumer.CommitAsync();

        await Assert.That(outcomes).IsNotNull();
        await Assert.That(outcomes!).Count().IsEqualTo(2);
        await Assert.That(outcomes![0].TopicPartition).IsEqualTo(new TopicPartition("topic", 0));
        await Assert.That(CopyOffsets(outcomes[0].Offsets)).IsEquivalentTo([40L, 42L]);
        await Assert.That(outcomes[0].Succeeded).IsTrue();
        await Assert.That(outcomes[1].TopicPartition).IsEqualTo(new TopicPartition("topic", 1));
        await Assert.That(CopyOffsets(outcomes[1].Offsets)).IsEquivalentTo([41L]);
        await Assert.That(outcomes[1].Succeeded).IsTrue();
    }

    [Test]
    public async Task Commit_RetriableFailure_ReportsOnlyFinalSuccess()
    {
        int callbackCount = 0;
        ShareAcknowledgementCommitResult[]? outcomes = null;
        var connection = new CapturingConnection(ApiKey.ShareAcknowledge, 2)
        {
            ShareAcknowledgeResponses = new Queue<ShareAcknowledgeResponse>(
            [
                CreateAcknowledgeResponse((0, ErrorCode.RequestTimedOut)),
                CreateAcknowledgeResponse((0, ErrorCode.None))
            ])
        };
        await using Fixture fixture = CreateFixture(
            connection,
            acknowledgementCommitCallback: results =>
            {
                callbackCount++;
                outcomes = results.ToArray();
            });
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Acknowledge(CreateRecord());

        await fixture.Consumer.CommitAsync();

        await Assert.That(connection.ShareAcknowledgeRequests).Count().IsEqualTo(2);
        await Assert.That(callbackCount).IsEqualTo(1);
        await Assert.That(outcomes).HasSingleItem();
        await Assert.That(outcomes![0].Succeeded).IsTrue();
    }

    [Test]
    public async Task Commit_TerminalFailure_ReportsPerPartitionAfterRequeue()
    {
        ShareAcknowledgementCommitResult[]? outcomes = null;
        bool pendingDuringCallback = false;
        KafkaShareConsumer<string, string>? consumer = null;
        var connection = new CapturingConnection(ApiKey.ShareAcknowledge, 2)
        {
            ShareAcknowledgeResponse = CreateAcknowledgeResponse(
                (0, ErrorCode.None),
                (1, ErrorCode.TopicAuthorizationFailed))
        };
        await using Fixture fixture = CreateFixture(
            connection,
            acknowledgementCommitCallback: results =>
            {
                outcomes = results.ToArray();
                pendingDuringCallback = HasPendingAcknowledgements(consumer!);
            });
        consumer = fixture.Consumer;
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Acknowledge(CreateRecord(partition: 0, offset: 40));
        fixture.Consumer.Acknowledge(CreateRecord(partition: 1, offset: 41));

        await Assert.That(async () => await fixture.Consumer.CommitAsync())
            .Throws<KafkaException>();

        await Assert.That(outcomes).IsNotNull();
        await Assert.That(outcomes![0].Succeeded).IsTrue();
        await Assert.That(outcomes[1].Exception).IsTypeOf<KafkaException>();
        await Assert.That(((KafkaException)outcomes[1].Exception!).ErrorCode)
            .IsEqualTo(ErrorCode.TopicAuthorizationFailed);
        await Assert.That(pendingDuringCallback).IsTrue();
    }

    [Test]
    public async Task Commit_RemovedTopic_RefreshesPendingAcknowledgementsByName()
    {
        var connection = new CapturingConnection(ApiKey.ShareAcknowledge, 2)
        {
            ShareAcknowledgeResponses = new Queue<ShareAcknowledgeResponse>(
            [
                CreateAcknowledgeResponse((0, ErrorCode.RequestTimedOut)),
                CreateAcknowledgeResponse((0, ErrorCode.None))
            ])
        };
        await using Fixture fixture = CreateFixture(connection);
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Acknowledge(CreateRecord());
        fixture.MetadataManager.SetConsumerTopicProvider(static () => ["new-topic"]);
        var scopedMetadata = new MetadataResponse
        {
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }],
            Topics = []
        };
        fixture.MetadataManager.Metadata.Update(scopedMetadata);

        // Evict the old topic as soon as retry metadata is published, before the next request.
        using IDisposable registration = fixture.MetadataManager.AddBrokerCountDiscoveredCallback(_ =>
        {
            if (connection.ShareAcknowledgeRequests.Count == 1)
            {
                fixture.MetadataManager.Metadata.Update(scopedMetadata);
            }
        });

        await fixture.Consumer.CommitAsync();

        await Assert.That(connection.MetadataRequests).Count().IsEqualTo(2);
        foreach (MetadataRequest request in connection.MetadataRequests)
        {
            await Assert.That(request.Topics!.Select(static topic => topic.Name!)).IsEquivalentTo(["topic"]);
            await Assert.That(request.AllowAutoTopicCreation).IsFalse();
        }

        await Assert.That(connection.ShareAcknowledgeRequests).Count().IsEqualTo(2);
        foreach (ShareAcknowledgeRequest request in connection.ShareAcknowledgeRequests)
        {
            ShareAcknowledgeTopic topic = request.Topics.Single();
            await Assert.That(topic.TopicId).IsEqualTo(s_topicId);
            ShareAcknowledgePartition partition = topic.Partitions.Single();
            await Assert.That(partition.PartitionIndex).IsEqualTo(0);
            await Assert.That(partition.AcknowledgementBatches.Single().FirstOffset).IsEqualTo(42);
        }

        await Assert.That(HasPendingAcknowledgements(fixture.Consumer)).IsFalse();
    }

    [Test]
    public async Task Commit_SharedRefreshRetainsRecoveredRouteUntilAcknowledgementIsRouted()
    {
        var sharedTopics = new SharedTopicInterests();
        var connection = new CapturingConnection(ApiKey.ShareAcknowledge, 2);
        await using Fixture fixture = CreateFixture(connection, sharedTopics: sharedTopics);
        fixture.Consumer.Subscribe("topic");
        fixture.Consumer.Acknowledge(CreateRecord());
        fixture.Consumer.Subscribe("new-topic");
        PrepareForPoll(fixture.Consumer, new TopicPartition("new-topic", 0));

        var siblingResponse = new MetadataResponse
        {
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }],
            Topics = []
        };
        fixture.MetadataManager.Metadata.Update(siblingResponse);
        // Apply a sibling's already-in-flight response at the point the retry publishes the recovered route.
        using IDisposable registration = fixture.MetadataManager.AddBrokerCountDiscoveredCallback(_ =>
            fixture.MetadataManager.Metadata.Update(siblingResponse, mergeTopics: false, scope: [], retainedTopics: sharedTopics.GetTopics()));

        await fixture.Consumer.CommitAsync();

        await Assert.That(connection.ShareAcknowledgeRequests).HasSingleItem();
        await Assert.That(connection.ShareAcknowledgeRequests[0].Topics.Single().TopicId).IsEqualTo(s_topicId);
        await Assert.That(sharedTopics.GetTopics()!).IsEquivalentTo(["new-topic"]);
    }

    [Test]
    public async Task Commit_UnresolvedLeader_RequeuesAndReportsPartitionFailure()
    {
        ShareAcknowledgementCommitResult[]? outcomes = null;
        var connection = new CapturingConnection(ApiKey.ShareAcknowledge, 2);
        await using Fixture fixture = CreateFixture(
            connection,
            acknowledgementCommitCallback: results => outcomes = results.ToArray());
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Acknowledge(CreateRecord(topic: "missing-topic"));

        await Assert.That(async () => await fixture.Consumer.CommitAsync())
            .Throws<KafkaException>();

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> pending = FlushPendingAcknowledgements(fixture.Consumer);
        await Assert.That(pending.Keys)
            .IsEquivalentTo([new TopicPartition("missing-topic", 0)]);
        await Assert.That(outcomes).HasSingleItem();
        await Assert.That(((KafkaException)outcomes![0].Exception!).ErrorCode)
            .IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(connection.ShareAcknowledgeRequests).IsEmpty();
    }

    [Test]
    public async Task Commit_CallbackException_DoesNotChangeSuccess()
    {
        var connection = new CapturingConnection(ApiKey.ShareAcknowledge, 2);
        await using Fixture fixture = CreateFixture(
            connection,
            acknowledgementCommitCallback: static _ => throw new InvalidOperationException("callback"));
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Acknowledge(CreateRecord());

        await fixture.Consumer.CommitAsync();

        await Assert.That(HasPendingAcknowledgements(fixture.Consumer)).IsFalse();
    }

    [Test]
    public async Task Commit_Cancellation_RequeuesAndReportsFailure()
    {
        using var cancellation = new CancellationTokenSource();
        ShareAcknowledgementCommitResult[]? outcomes = null;
        var connection = new CapturingConnection(ApiKey.ShareAcknowledge, 2)
        {
            ShareAcknowledgeResponse = CreateAcknowledgeResponse(
                (0, ErrorCode.None),
                (1, ErrorCode.RequestTimedOut)),
            OnSend = cancellation.Cancel
        };
        await using Fixture fixture = CreateFixture(
            connection,
            acknowledgementCommitCallback: results => outcomes = results.ToArray());
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Acknowledge(CreateRecord(partition: 0, offset: 40));
        fixture.Consumer.Acknowledge(CreateRecord(partition: 1, offset: 41));

        await Assert.That(async () => await fixture.Consumer.CommitAsync(cancellation.Token))
            .Throws<OperationCanceledException>();

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> pending = FlushPendingAcknowledgements(fixture.Consumer);
        await Assert.That(pending.Keys).IsEquivalentTo([new TopicPartition("topic", 1)]);
        await Assert.That(outcomes).IsNotNull();
        await Assert.That(outcomes![0].Succeeded).IsTrue();
        await Assert.That(outcomes[1].Exception).IsTypeOf<OperationCanceledException>();
    }

    [Test]
    [Arguments(ShareAcknowledgementMode.Implicit)]
    [Arguments(ShareAcknowledgementMode.Explicit)]
    public async Task Poll_InlineAcknowledgement_ReportsOutcomeInBothModes(
        ShareAcknowledgementMode acknowledgementMode)
    {
        using var cancellation = new CancellationTokenSource();
        ShareAcknowledgementCommitResult[]? outcomes = null;
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2)
        {
            OnSend = cancellation.Cancel
        };
        await using Fixture fixture = CreateFixture(
            connection,
            acknowledgementMode,
            acknowledgementCommitCallback: results => outcomes = results.ToArray());
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        EstablishSessions(fixture.Consumer, 1);
        if (acknowledgementMode == ShareAcknowledgementMode.Implicit)
        {
            TrackDeliveredRecord(fixture.Consumer, new TopicPartition("topic", 0), 42);
        }
        else
        {
            fixture.Consumer.Acknowledge(CreateRecord());
        }

        await using IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync(cancellation.Token).GetAsyncEnumerator();
        await poll.MoveNextAsync();

        await Assert.That(outcomes).HasSingleItem();
        await Assert.That(outcomes![0].Succeeded).IsTrue();
        await Assert.That(CopyOffsets(outcomes[0].Offsets)).IsEquivalentTo([42L]);
    }

    [Test]
    public async Task Dispose_Flush_ReportsAcknowledgementOutcome()
    {
        int callbackCount = 0;
        var connection = new CapturingConnection(ApiKey.ShareAcknowledge, 2);
        Fixture fixture = CreateFixture(
            connection,
            acknowledgementCommitCallback: _ => callbackCount++);
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Acknowledge(CreateRecord());

        await fixture.DisposeAsync();

        await Assert.That(callbackCount).IsEqualTo(1);
    }

    [Test]
    public async Task Poll_SessionLoss_PreservesRenewalForRetry()
    {
        using var cancellation = new CancellationTokenSource();
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2)
        {
            ShareFetchResponse = new ShareFetchResponse
            {
                ErrorCode = ErrorCode.ShareSessionNotFound,
                Responses = [],
                NodeEndpoints = []
            },
            OnSend = cancellation.Cancel
        };
        await using Fixture fixture = CreateFixture(connection);
        var assignment = new HashSet<TopicPartition> { new("topic", 0) };
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        ShareConsumeResult<string, string> record = CreateRecord();
        fixture.Consumer.Acknowledge(record, AcknowledgeType.Renew);

        await using IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync(cancellation.Token).GetAsyncEnumerator();
        bool moved = await poll.MoveNextAsync();

        await Assert.That(moved).IsFalse();
        await Assert.That(HasPendingAcknowledgements(fixture.Consumer)).IsTrue();
        ApplySuccessfulAcknowledgements(fixture.Consumer, RenewalAcknowledgements());
        List<ShareConsumeResult<string, string>> active = GetActiveRenewedRecords(fixture.Consumer, assignment);
        await Assert.That(active).HasSingleItem();
        await Assert.That(ReferenceEquals(active[0], record)).IsTrue();
    }

    [Test]
    public async Task Poll_SessionLoss_ReplaysActiveRenewal()
    {
        using var cancellation = new CancellationTokenSource();
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2)
        {
            ShareFetchResponse = new ShareFetchResponse
            {
                ErrorCode = ErrorCode.ShareSessionNotFound,
                Responses = [],
                NodeEndpoints = []
            },
            OnSend = cancellation.Cancel
        };
        await using Fixture fixture = CreateFixture(connection);
        var assignment = new HashSet<TopicPartition> { new("topic", 0) };
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        ShareConsumeResult<string, string> record = CreateRecord();
        fixture.Consumer.Acknowledge(record, AcknowledgeType.Renew);
        ApplySuccessfulAcknowledgements(fixture.Consumer, RenewalAcknowledgements());

        await using IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync(cancellation.Token).GetAsyncEnumerator();
        bool moved = await poll.MoveNextAsync();

        await Assert.That(moved).IsTrue();
        await Assert.That(ReferenceEquals(poll.Current, record)).IsTrue();
        List<ShareConsumeResult<string, string>> active = GetActiveRenewedRecords(fixture.Consumer, assignment);
        await Assert.That(active).HasSingleItem();
        await Assert.That(ReferenceEquals(active[0], record)).IsTrue();
    }

    [Test]
    public async Task SuccessfulRenewal_ReplaysRecordUntilTerminalAcknowledgementSucceeds()
    {
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2);
        await using Fixture fixture = CreateFixture(connection);
        ShareConsumeResult<string, string> record = CreateRecord();
        var assignment = new HashSet<TopicPartition> { new("topic", 0) };

        fixture.Consumer.Acknowledge(record, AcknowledgeType.Renew);
        ApplySuccessfulAcknowledgements(fixture.Consumer, RenewalAcknowledgements());

        List<ShareConsumeResult<string, string>> replayed = GetActiveRenewedRecords(fixture.Consumer, assignment);
        await Assert.That(replayed).HasSingleItem();
        await Assert.That(ReferenceEquals(replayed[0], record)).IsTrue();
        await Assert.That(fixture.Consumer.RenewalRequestCount).IsEqualTo(1);

        fixture.Consumer.Acknowledge(record, AcknowledgeType.Accept);
        await Assert.That(GetActiveRenewedRecords(fixture.Consumer, assignment)).HasSingleItem();

        ApplySuccessfulAcknowledgements(fixture.Consumer, TerminalAcknowledgements());
        await Assert.That(GetActiveRenewedRecords(fixture.Consumer, assignment)).IsEmpty();
    }

    [Test]
    [Arguments(AcknowledgeType.Accept)]
    [Arguments(AcknowledgeType.Release)]
    [Arguments(AcknowledgeType.Reject)]
    public async Task HostedTerminalAcknowledgement_RemovesLocalReplayButRetainsPendingSubmission(AcknowledgeType type)
    {
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2);
        await using Fixture fixture = CreateFixture(connection);
        ((IHostedShareConsumer)fixture.Consumer).ObserveAcknowledgements(static _ =>
        {
        });
        ShareConsumeResult<string, string> record = CreateRecord();
        var assignment = new HashSet<TopicPartition> { new("topic", 0) };

        fixture.Consumer.Acknowledge(record, AcknowledgeType.Renew);
        ApplySuccessfulAcknowledgements(fixture.Consumer, RenewalAcknowledgements());
        await Assert.That(GetActiveRenewedRecords(fixture.Consumer, assignment)).HasSingleItem();

        fixture.Consumer.Acknowledge(record, type);

        await Assert.That(GetActiveRenewedRecords(fixture.Consumer, assignment)).IsEmpty();
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> pending = FlushPendingAcknowledgements(fixture.Consumer);
        await Assert.That(pending[new TopicPartition("topic", 0)].Single().AcknowledgeTypes)
            .IsEquivalentTo(new byte[] { (byte)type });
    }

    [Test]
    public async Task RenewedRecord_IsRemovedByRedeliveryOrAssignmentLoss()
    {
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2);
        await using Fixture fixture = CreateFixture(connection);
        var assignment = new HashSet<TopicPartition> { new("topic", 0) };

        fixture.Consumer.Acknowledge(CreateRecord(), AcknowledgeType.Renew);
        ApplySuccessfulAcknowledgements(fixture.Consumer, RenewalAcknowledgements());
        InvokePrivate(fixture.Consumer, "RemoveRenewedRecord", new AcquiredPartition(new TopicPartition("topic", 0), null), 42L);
        await Assert.That(GetActiveRenewedRecords(fixture.Consumer, assignment)).IsEmpty();

        fixture.Consumer.Acknowledge(CreateRecord(), AcknowledgeType.Renew);
        ApplySuccessfulAcknowledgements(fixture.Consumer, RenewalAcknowledgements());
        InvokePrivate(
            fixture.Consumer,
            "RemoveRenewedRecordsOutsideAssignment",
            new HashSet<TopicPartition>());
        await Assert.That(GetActiveRenewedRecords(fixture.Consumer, assignment)).IsEmpty();
    }

    [Test]
    public async Task Dispose_ClearsRenewedRecords()
    {
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2);
        Fixture fixture = CreateFixture(connection);
        var assignment = new HashSet<TopicPartition> { new("topic", 0) };
        fixture.Consumer.Acknowledge(CreateRecord(), AcknowledgeType.Renew);
        ApplySuccessfulAcknowledgements(fixture.Consumer, RenewalAcknowledgements());

        await fixture.DisposeAsync();

        await Assert.That(GetActiveRenewedRecords(fixture.Consumer, assignment)).IsEmpty();
    }

    [Test]
    public async Task Dispose_FlushesPendingAcknowledgements()
    {
        var connection = new CapturingConnection(ApiKey.ShareAcknowledge, 2)
        {
            ShareAcknowledgeResponse = new ShareAcknowledgeResponse
            {
                ErrorCode = ErrorCode.None,
                Responses = [],
                NodeEndpoints = []
            }
        };
        await using Fixture fixture = CreateFixture(connection);
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Acknowledge(CreateRecord(), AcknowledgeType.Accept);

        await fixture.Consumer.DisposeAsync();

        await Assert.That(connection.ShareAcknowledgeRequest).IsNotNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Close_ImplicitDelivery_ReleasesInsteadOfAccepting(bool dispose)
    {
        var connection = new CapturingConnection(ApiKey.ShareAcknowledge, 2);
        await using Fixture fixture = CreateFixture(connection, ShareAcknowledgementMode.Implicit);
        PrepareForPoll(fixture.Consumer);
        TrackDeliveredRecord(fixture.Consumer, new TopicPartition("topic", 0), 42);

        if (dispose)
        {
            await fixture.Consumer.DisposeAsync();
        }
        else
        {
            await fixture.Consumer.CloseAsync();
        }

        ShareAcknowledgeBatch acknowledgement = connection.ShareAcknowledgeRequest!.Topics[0].Partitions[0].AcknowledgementBatches[0];
        await Assert.That(acknowledgement.AcknowledgeTypes[0]).IsEqualTo((byte)AcknowledgeType.Release);
    }

    [Test]
    [Arguments(AcknowledgeType.Accept)]
    [Arguments(AcknowledgeType.Release)]
    [Arguments(AcknowledgeType.Reject)]
    [Arguments(AcknowledgeType.Renew)]
    public async Task Close_ExplicitDisposition_PreservesSelectedOutcome(AcknowledgeType type)
    {
        var connection = new CapturingConnection(ApiKey.ShareAcknowledge, 2);
        await using Fixture fixture = CreateFixture(connection);
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Acknowledge(CreateRecord(), type);

        await fixture.Consumer.CloseAsync();

        ShareAcknowledgeBatch acknowledgement = connection.ShareAcknowledgeRequest!.Topics[0].Partitions[0].AcknowledgementBatches[0];
        await Assert.That(acknowledgement.AcknowledgeTypes[0]).IsEqualTo((byte)type);
    }

    [Test]
    [Arguments(AcknowledgeType.Accept)]
    [Arguments(AcknowledgeType.Release)]
    [Arguments(AcknowledgeType.Reject)]
    [Arguments(AcknowledgeType.Renew)]
    public async Task Unsubscribe_ExplicitDisposition_PreservesSelectedOutcome(AcknowledgeType type)
    {
        var connection = new CapturingConnection(ApiKey.ShareAcknowledge, 2);
        await using Fixture fixture = CreateFixture(connection);
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Acknowledge(CreateRecord(), type);

        fixture.Consumer.Unsubscribe();
        // Disposal awaits the tracked best-effort release task.
        await fixture.Consumer.DisposeAsync();

        ShareAcknowledgeBatch acknowledgement = connection.ShareAcknowledgeRequest!.Topics[0].Partitions[0].AcknowledgementBatches[0];
        await Assert.That(acknowledgement.AcknowledgeTypes[0]).IsEqualTo((byte)type);
    }

    [Test]
    [Arguments(AcknowledgeType.Accept, false, false)]
    [Arguments(AcknowledgeType.Reject, false, true)]
    [Arguments(AcknowledgeType.Accept, true, false)]
    [Arguments(AcknowledgeType.Reject, true, true)]
    public async Task Unsubscribe_RemovedTopic_RecoversOnlyOriginalAcquisition(AcknowledgeType type, bool recreated, bool batchPoll, CancellationToken cancellationToken)
    {
        var refreshed = new TaskCompletionSource<MetadataResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2, includeShareAcknowledge: true)
        {
            ShareFetchResponse = CreateFetchResponse(0, 42),
            MetadataHandler = _ => new(refreshed.Task)
        };
        var otherBroker = new CapturingConnection(ApiKey.ShareAcknowledge, 2);
        await using Fixture fixture = CreateFixture(connection, secondConnection: otherBroker);
        PrepareForPoll(fixture.Consumer);
        EstablishSessions(fixture.Consumer, 1, 2);
        fixture.Consumer.Subscribe("topic");
        if (batchPoll)
        {
            await using IAsyncEnumerator<ShareConsumeBatch<string, string>> poll = fixture.Consumer.PollBatchesAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
            await Assert.That(await poll.MoveNextAsync()).IsTrue();
            ShareConsumeBatch<string, string> batch = poll.Current;
            foreach (ShareBatchRecord<string, string> record in batch)
            {
                batch.Acknowledge(record, type);
            }
        }
        else
        {
            await using IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
            await Assert.That(await poll.MoveNextAsync()).IsTrue();
            fixture.Consumer.Acknowledge(poll.Current, type);
        }

        fixture.Consumer.Subscribe("replacement");
        MetadataResponse recovered = BufferedLeaderMetadata(1, recreated ? Guid.NewGuid() : s_topicId);
        var replacementId = Guid.NewGuid();
        fixture.MetadataManager.Metadata.Update(new MetadataResponse
        {
            Brokers = recovered.Brokers,
            Topics = [new TopicMetadata
            {
                Name = "replacement",
                TopicId = replacementId,
                Partitions = recovered.Topics[0].Partitions,
                ErrorCode = ErrorCode.None
            }]
        });
        if (!batchPoll)
        {
            fixture.Consumer.Acknowledge(CreateRecord(topic: "replacement"), AcknowledgeType.Accept);
        }

        fixture.Consumer.Unsubscribe();
        // A routine refresh evicts the other routed topic while the explicit lookup is in flight.
        fixture.MetadataManager.Metadata.Update(new MetadataResponse { Brokers = recovered.Brokers, Topics = [] });
        refreshed.SetResult(recovered);
        await fixture.Consumer.DisposeAsync();

        MetadataRequest lookup = connection.MetadataRequests.Single();
        await Assert.That(lookup.Topics!.Single().Name).IsEqualTo("topic");
        await Assert.That(lookup.AllowAutoTopicCreation).IsFalse();
        ShareAcknowledgeRequest final = connection.ShareAcknowledgeRequests.Single();
        await Assert.That(final.ShareSessionEpoch).IsEqualTo(ShareSessionManager.CloseEpoch);
        var expectedIds = new List<Guid>();
        if (!batchPoll)
        {
            expectedIds.Add(replacementId);
        }

        if (!recreated)
        {
            expectedIds.Add(s_topicId);
            ShareAcknowledgeTopic topic = final.Topics.Single(topic => topic.TopicId == s_topicId);
            ShareAcknowledgeBatch disposition = topic.Partitions.Single().AcknowledgementBatches.Single();
            await Assert.That(disposition.FirstOffset).IsEqualTo(42);
            await Assert.That(disposition.AcknowledgeTypes.Single()).IsEqualTo((byte)type);
        }

        await Assert.That(final.Topics.Select(static topic => topic.TopicId)).IsEquivalentTo(expectedIds);
        await Assert.That(otherBroker.ShareAcknowledgeRequests.Single().ShareSessionEpoch).IsEqualTo(ShareSessionManager.CloseEpoch);
    }

    [Test]
    public async Task Unsubscribe_ImplicitDelivery_ReleasesInsteadOfAccepting()
    {
        var connection = new CapturingConnection(ApiKey.ShareAcknowledge, 2);
        await using Fixture fixture = CreateFixture(connection, ShareAcknowledgementMode.Implicit);
        PrepareForPoll(fixture.Consumer);
        TrackDeliveredRecord(fixture.Consumer, new TopicPartition("topic", 0), 42);

        fixture.Consumer.Unsubscribe();
        await fixture.Consumer.DisposeAsync();

        ShareAcknowledgeBatch acknowledgement = connection.ShareAcknowledgeRequest!.Topics[0].Partitions[0].AcknowledgementBatches[0];
        await Assert.That(acknowledgement.AcknowledgeTypes[0]).IsEqualTo((byte)AcknowledgeType.Release);
    }

    [Test]
    public async Task Close_CancelledAcknowledgement_NeverRequeuesImplicitAccept()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var connection = new CapturingConnection(ApiKey.ShareAcknowledge, 2)
        {
            OnSend = () => throw new OperationCanceledException(cancellation.Token)
        };
        await using Fixture fixture = CreateFixture(connection, ShareAcknowledgementMode.Implicit);
        PrepareForPoll(fixture.Consumer);
        TrackDeliveredRecord(fixture.Consumer, new TopicPartition("topic", 0), 42);

        // Close handles acknowledgement failures as best effort; unexpected exceptions must fail this test.
        await fixture.Consumer.CloseAsync(cancellation.Token);

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> pending = FlushPendingAcknowledgements(fixture.Consumer);
        await Assert.That(pending[new TopicPartition("topic", 0)][0].AcknowledgeTypes[0])
            .IsEqualTo((byte)AcknowledgeType.Release);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Poll_OversizedAcquisition_DoesNotDiscardRemainder(bool requiresPreparation)
    {
        using var stop = new CancellationTokenSource();
        int sends = 0;
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2)
        {
            ShareFetchResponses = new Queue<ShareFetchResponse>([CreateFetchResponse(0, 42, recordCount: 5)]),
            OnSend = () =>
            {
                if (++sends == 3)
                {
                    stop.Cancel();
                }
            }
        };
        PausedDeserializerPreparer? preparer = requiresPreparation ? new PausedDeserializerPreparer() : null;
        preparer?.Release.SetResult();
        await using Fixture fixture = CreateFixture(connection, maxPollRecords: 2, valueDeserializer: preparer);
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        var offsets = new List<long>();
        try
        {
            await foreach (ShareConsumeResult<string, string> record in fixture.Consumer.PollAsync(stop.Token))
            {
                offsets.Add(record.Offset);
                if (offsets.Count == 5)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

        await Assert.That(offsets).IsEquivalentTo([42L, 43L, 44L, 45L, 46L]);
        await Assert.That(connection.ShareFetchRequest!.MaxRecords).IsEqualTo(2);
    }

    [Test]
    [Arguments(false, 2)]
    [Arguments(true, 2)]
    [Arguments(false, 5)]
    [Arguments(true, 5)]
    public async Task Poll_NewEnumerator_ResumesUndisclosedAcquisition(bool requiresPreparation, int recordCount)
    {
        using var stop = new CancellationTokenSource();
        int sends = 0;
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2)
        {
            ShareFetchResponses = new Queue<ShareFetchResponse>([CreateFetchResponse(0, 42, recordCount)]),
            OnSend = () =>
            {
                if (++sends == 3)
                {
                    stop.Cancel();
                }
            }
        };
        PausedDeserializerPreparer? preparer = requiresPreparation ? new PausedDeserializerPreparer() : null;
        preparer?.Release.SetResult();
        await using Fixture fixture = CreateFixture(connection, maxPollRecords: 2, valueDeserializer: preparer);
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        var offsets = new List<long>();
        try
        {
            for (int index = 0; index < recordCount; index++)
            {
                await using IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator();
                if (await poll.MoveNextAsync())
                {
                    offsets.Add(poll.Current.Offset);
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

        await Assert.That(offsets.Count).IsEqualTo(recordCount);
        for (int index = 0; index < recordCount; index++)
        {
            await Assert.That(offsets[index]).IsEqualTo(42 + index);
        }

        await Assert.That(sends).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Poll_PartialEnumeration_DoesNotTrackUnyieldedRecords(bool requiresPreparation)
    {
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2)
        {
            ShareFetchResponse = CreateFetchResponse(0, 42, recordCount: 2)
        };
        PausedDeserializerPreparer? preparer = requiresPreparation ? new PausedDeserializerPreparer() : null;
        await using Fixture fixture = CreateFixture(connection, ShareAcknowledgementMode.Implicit, valueDeserializer: preparer);
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        await using (IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync().GetAsyncEnumerator())
        {
            ValueTask<bool> moveNext = poll.MoveNextAsync();
            if (preparer is not null)
            {
                await preparer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await Assert.That(moveNext.IsCompleted).IsFalse();
                preparer.Release.SetResult();
            }

            await Assert.That(await moveNext).IsTrue();
            await Assert.That(poll.Current.Offset).IsEqualTo(42);
        }

        Dictionary<TopicPartition, List<AcknowledgementBatchData>> pending = FlushPendingAcknowledgements(fixture.Consumer);
        AcknowledgementBatchData batch = pending[new TopicPartition("topic", 0)][0];
        await Assert.That(batch.FirstOffset).IsEqualTo(42);
        await Assert.That(batch.LastOffset).IsEqualTo(42);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Poll_PreparedParsingFails_ReleasesUndisclosedPayload(bool failDuringPreparation)
    {
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2)
        {
            ShareFetchResponse = CreateFetchResponse(0, 42, recordCount: 2)
        };
        var preparer = new FailingAfterFirstRecordPreparer(failDuringPreparation);
        await using Fixture fixture = CreateFixture(connection, valueDeserializer: preparer);
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        var owners = (List<ShareRecordBatchOwner>)typeof(KafkaShareConsumer<string, string>)
            .GetField("_polledBatchOwners", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(fixture.Consumer)!;
        preparer.CaptureOwner = () => owners[0];
        await using IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync().GetAsyncEnumerator();

        await Assert.That(async () => await poll.MoveNextAsync()).Throws<OperationCanceledException>();

        await Assert.That(owners.Count).IsEqualTo(0);
        await Assert.That(preparer.UndisclosedOwner).IsNotNull();
        await Assert.That(() => preparer.UndisclosedOwner!.Retain()).Throws<InvalidOperationException>();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task Poll_LaterPartitionFails_ReleasesBufferedOwnersAndPreservesDeliveries(
        bool buffered, bool failDuringPreparation)
    {
        var firstConnection = new CapturingConnection(ApiKey.ShareFetch, 2)
        {
            ShareFetchResponse = CreateFetchResponse(0, 100)
        };
        var secondConnection = new CapturingConnection(ApiKey.ShareFetch, 2, brokerId: 2)
        {
            ShareFetchResponse = CreateFetchResponse(1, 200)
        };
        var preparer = new FailingAfterFirstRecordPreparer(failDuringPreparation);
        await using Fixture fixture = CreateFixture(firstConnection, secondConnection: secondConnection,
            valueDeserializer: preparer);
        PrepareForPoll(fixture.Consumer, new TopicPartition("topic", 0), new TopicPartition("topic", 1));
        fixture.Consumer.Subscribe("topic");
        ShareConsumeResult<string, string> renewed = CreateRecord();
        if (buffered)
        {
            fixture.Consumer.Acknowledge(renewed, AcknowledgeType.Renew);
            ApplySuccessfulAcknowledgements(fixture.Consumer, RenewalAcknowledgements());
            FlushPendingAcknowledgements(fixture.Consumer);
        }

        var owners = (List<ShareRecordBatchOwner>)typeof(KafkaShareConsumer<string, string>)
            .GetField("_polledBatchOwners", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(fixture.Consumer)!;
        preparer.CaptureOwner = () => owners[0];
        await using IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync().GetAsyncEnumerator();
        ShareConsumeResult<string, string>? delivered = null;
        if (!buffered)
        {
            await Assert.That(await poll.MoveNextAsync()).IsTrue();
            delivered = poll.Current;
            await Assert.That(delivered.Offset).IsEqualTo(100);
        }

        await Assert.That(async () => await poll.MoveNextAsync()).Throws<OperationCanceledException>();

        await Assert.That(preparer.UndisclosedOwner).IsNotNull();
        await Assert.That(owners.Count).IsEqualTo(buffered ? 0 : 1);
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> released = FlushPendingAcknowledgements(fixture.Consumer);
        await Assert.That(released[new("topic", 1)][0].FirstOffset).IsEqualTo(200);
        await Assert.That(released[new("topic", 1)][0].AcknowledgeTypes)
            .IsEquivalentTo([(byte)AcknowledgeType.Release]);
        await Assert.That(released.ContainsKey(new("topic", 0))).IsEqualTo(buffered);
        if (buffered)
        {
            await Assert.That(released[new("topic", 0)][0].AcknowledgeTypes)
                .IsEquivalentTo([(byte)AcknowledgeType.Release]);
        }

        if (buffered)
        {
            await Assert.That(() => preparer.UndisclosedOwner!.Retain()).Throws<InvalidOperationException>();
            List<ShareConsumeResult<string, string>> active = GetActiveRenewedRecords(fixture.Consumer, new HashSet<TopicPartition> { new("topic", 0) });
            await Assert.That(active).HasSingleItem();
            await Assert.That(ReferenceEquals(active[0], renewed)).IsTrue();
        }
        else
        {
            preparer.UndisclosedOwner!.Retain();
            preparer.UndisclosedOwner.Release();
            await Assert.That(delivered!.Value).IsEqualTo("new-value");
        }
    }

    // Cancellation does not identify a bad record, so it discards the whole undisclosed window.
    private sealed class FailingAfterFirstRecordPreparer(bool failDuringPreparation)
        : IDeserializer<string>, IAsyncDeserializerPreparer<string>
    {
        private int _calls;
        internal Func<ShareRecordBatchOwner> CaptureOwner
        {
            get; set;
        } = null!;
        internal ShareRecordBatchOwner? UndisclosedOwner
        {
            get; private set;
        }

        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return Serializers.String.Deserialize(data, context);
        }

        public bool TryDeserialize(ReadOnlyMemory<byte> data, SerializationContext context, out string value)
        {
            if (_calls++ == 0)
            {
                value = Deserialize(data, context);
                return true;
            }

            UndisclosedOwner = CaptureOwner();
            if (!failDuringPreparation)
            {
                throw new OperationCanceledException("Deserializer failure");
            }

            value = string.Empty;
            return false;
        }

        public ValueTask PrepareAsync(ReadOnlyMemory<byte> data, SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.FromException(new OperationCanceledException("Preparation failure"));
        }
    }

    private static Fixture CreateFixture(
        CapturingConnection connection,
        ShareAcknowledgementMode acknowledgementMode = ShareAcknowledgementMode.Explicit,
        int maxPollRecords = 500,
        CapturingConnection? secondConnection = null,
        ShareAcknowledgementCommitCallback? acknowledgementCommitCallback = null,
        IDeserializer<string>? valueDeserializer = null,
        IDeserializer<string>? keyDeserializer = null,
        Func<CancellationToken, ValueTask<IKafkaConnection>>? leaseHandler = null,
        int fetchMaxWaitMs = 200,
        int retryBackoffMs = 100,
        SharedTopicInterests? sharedTopics = null,
        ILoggerFactory? loggerFactory = null,
        int? retryBackoffMaxMs = null,
        int maxDecompressedBatchBytes = RecordBatch.DefaultMaxDecompressedBatchBytes)
    {
        var options = new ShareConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            GroupId = "share-group",
            AcknowledgementMode = acknowledgementMode,
            MaxPollRecords = maxPollRecords,
            FetchMaxWaitMs = fetchMaxWaitMs,
            RetryBackoffMs = retryBackoffMs,
            RetryBackoffMaxMs = retryBackoffMaxMs ?? Math.Max(retryBackoffMs, 1000),
            AcknowledgementCommitCallback = acknowledgementCommitCallback,
            MaxDecompressedBatchBytes = maxDecompressedBatchBytes
        };
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(1, Arg.Any<CancellationToken>()).Returns(connection);
        if (leaseHandler is not null)
        {
            pool.GetConnectionAsync(1, Arg.Any<CancellationToken>())
                .Returns(call => leaseHandler(call.Arg<CancellationToken>()));
        }

        if (secondConnection is not null)
        {
            pool.GetConnectionAsync(2, Arg.Any<CancellationToken>()).Returns(secondConnection);
        }

        if (connection.SupportsShareGroup)
        {
            pool.GetConnectionByIndexAsync(1, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(connection);
        }

        var metadataManager = new MetadataManager(pool, options.BootstrapServers) { SharedTopics = sharedTopics };
        metadataManager.Metadata.Update(new MetadataResponse
        {
            Brokers = secondConnection is null
                ? [new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }]
                :
                [
                    new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 },
                    new BrokerMetadata { NodeId = 2, Host = "localhost", Port = 9093 }
                ],
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = "topic",
                    TopicId = s_topicId,
                    Partitions =
                    [
                        new PartitionMetadata
                        {
                            ErrorCode = ErrorCode.None,
                            PartitionIndex = 0,
                            LeaderId = 1,
                            ReplicaNodes = [1],
                            IsrNodes = [1]
                        },
                        new PartitionMetadata
                        {
                            ErrorCode = ErrorCode.None,
                            PartitionIndex = 1,
                            LeaderId = secondConnection is null ? 1 : 2,
                            ReplicaNodes = [secondConnection is null ? 1 : 2],
                            IsrNodes = [secondConnection is null ? 1 : 2]
                        }
                    ]
                }
            ]
        });
        var consumer = new KafkaShareConsumer<string, string>(
            options,
            keyDeserializer ?? Substitute.For<IDeserializer<string>>(),
            valueDeserializer ?? Substitute.For<IDeserializer<string>>(),
            pool,
            metadataManager,
            loggerFactory);
        SetMemberId(consumer, "member-1");
        return new Fixture(consumer, metadataManager);
    }

    private sealed class PausedDeserializerPreparer : IDeserializer<string>, IAsyncDeserializerPreparer<string>
    {
        private bool _prepared;
        public TaskCompletionSource Entered
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return Serializers.String.Deserialize(data, context);
        }

        public bool TryDeserialize(ReadOnlyMemory<byte> data, SerializationContext context, out string value)
        {
            value = _prepared ? Deserialize(data, context) : string.Empty;
            return _prepared;
        }

        public async ValueTask PrepareAsync(ReadOnlyMemory<byte> data, SerializationContext context, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            _prepared = true;
        }
    }

    private static ShareFetchResponse CreateFetchResponse(int partition, long offset, int recordCount = 1,
        int recordsPerBatch = int.MaxValue, bool withHeaders = false, Guid? topicId = null)
    {
        var buffer = new ArrayBufferWriter<byte>();
        for (int firstIndex = 0; firstIndex < recordCount;)
        {
            int batchCount = Math.Min(recordsPerBatch, recordCount - firstIndex);
            using var batch = new RecordBatch
            {
                BaseOffset = offset + firstIndex,
                LastOffsetDelta = batchCount - 1,
                Records = Enumerable.Range(0, batchCount).Select(index => new Record
                {
                    OffsetDelta = index,
                    IsKeyNull = true,
                    Value = "new-value"u8.ToArray(),
                    Headers = withHeaders ? [new Header("test", "header"u8.ToArray())] : null,
                    HeaderCount = withHeaders ? 1 : 0
                }).ToList()
            };
            batch.Write(buffer);
            firstIndex += batchCount;
        }

        return new ShareFetchResponse
        {
            ErrorCode = ErrorCode.None,
            Responses =
            [
                new ShareFetchResponseTopic
                {
                    TopicId = topicId ?? s_topicId,
                    Partitions =
                    [
                        new ShareFetchResponsePartition
                        {
                            PartitionIndex = partition,
                            CurrentLeader = new ShareFetchLeaderIdAndEpoch(),
                            RecordBytes = buffer.WrittenMemory,
                            AcquiredRecords =
                            [
                                new ShareFetchAcquiredRecords
                                {
                                    FirstOffset = offset,
                                    LastOffset = offset + recordCount - 1,
                                    DeliveryCount = 1
                                }
                            ]
                        }
                    ]
                }
            ],
            NodeEndpoints = []
        };
    }

    private static Dictionary<TopicPartition, List<AcknowledgementBatchData>> RenewalAcknowledgements()
    {
        return new()
        {
            [new TopicPartition("topic", 0)] =
            [
                new AcknowledgementBatchData(
                    42,
                    42,
                    [(byte)AcknowledgeType.Renew])
            ]
        };
    }

    private static Dictionary<TopicPartition, List<AcknowledgementBatchData>> TerminalAcknowledgements()
    {
        return new()
        {
            [new TopicPartition("topic", 0)] =
            [
                new AcknowledgementBatchData(
                    42,
                    42,
                    [(byte)AcknowledgeType.Accept])
            ]
        };
    }

    private static ShareAcknowledgeResponse CreateAcknowledgeResponse(
        params (int Partition, ErrorCode ErrorCode)[] partitions)
    {
        return new()
        {
            ErrorCode = ErrorCode.None,
            Responses =
            [
                new ShareAcknowledgeResponseTopic
                {
                    TopicId = s_topicId,
                    Partitions = partitions.Select(static partition =>
                        new ShareAcknowledgeResponsePartition
                        {
                            PartitionIndex = partition.Partition,
                            ErrorCode = partition.ErrorCode,
                            CurrentLeader = new ShareAcknowledgeLeaderIdAndEpoch()
                        }).ToArray()
                }
            ],
            NodeEndpoints = []
        };
    }

    private static Dictionary<TopicPartition, List<AcknowledgementBatchData>> RenewalAcknowledgementsForBothPartitions()
    {
        return new()
        {
            [new TopicPartition("topic", 0)] =
            [
                new AcknowledgementBatchData(
                    40,
                    40,
                    [(byte)AcknowledgeType.Renew])
            ],
            [new TopicPartition("topic", 1)] =
            [
                new AcknowledgementBatchData(
                    41,
                    41,
                    [(byte)AcknowledgeType.Renew])
            ]
        };
    }

    private static Dictionary<TopicPartition, List<AcknowledgementBatchData>> MixedAcknowledgements()
    {
        return new()
        {
            [new TopicPartition("topic", 0)] =
            [
                new AcknowledgementBatchData(
                    40,
                    40,
                    [(byte)AcknowledgeType.Accept])
            ],
            [new TopicPartition("topic", 1)] =
            [
                new AcknowledgementBatchData(
                    41,
                    42,
                    [(byte)AcknowledgeType.Renew, (byte)AcknowledgeType.Reject])
            ]
        };
    }

    private static int[] AcknowledgedPartitions(ShareFetchRequest request)
    {
        return request.Topics
            .SelectMany(static topic => topic.Partitions)
            .Where(static partition => partition.AcknowledgementBatches is { Count: > 0 })
            .Select(static partition => partition.PartitionIndex)
            .ToArray();
    }

    private static ShareConsumeResult<string, string> CreateRecord(
        int partition = 0,
        long offset = 42,
        string topic = "topic",
        Dekaf.Metadata.TopicInfo? acquisitionTopic = null)
    {
        return new()
        {
            Topic = topic,
            AcquisitionTopic = acquisitionTopic,
            Partition = partition,
            Offset = offset,
            Value = "value",
            DeliveryCount = 1
        };
    }

    private static Task InvokeShareFetchAsync(
        KafkaShareConsumer<string, string> consumer,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> acknowledgements,
        List<TopicPartition>? partitions = null)
    {
        return (Task)InvokePrivate(
            consumer,
            "SendShareFetchForPartitionsAsync",
            1,
            partitions ?? [new TopicPartition("topic", 0)],
            acknowledgements,
            CancellationToken.None)!;
    }

    private static Task InvokeShareAcknowledgeAsync(
        Fixture fixture,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> acknowledgements,
        CancellationToken cancellationToken = default)
    {
        return (Task)InvokePrivate(
            fixture.Consumer,
            "SendAcknowledgeAsync",
            1,
            acknowledgements,
            false,
            fixture.MetadataManager.Metadata.CaptureSnapshot().Topics,
            cancellationToken,
            false)!;
    }

    private static void ApplySuccessfulAcknowledgements(
        KafkaShareConsumer<string, string> consumer,
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> acknowledgements)
    {
        InvokePrivate(consumer, "ApplySuccessfulAcknowledgements", acknowledgements, System.Diagnostics.Stopwatch.GetTimestamp());
    }

    private static List<ShareConsumeResult<string, string>> GetActiveRenewedRecords(
        KafkaShareConsumer<string, string> consumer,
        IReadOnlySet<TopicPartition> assignment)
    {
        return (List<ShareConsumeResult<string, string>>)InvokePrivate(
            consumer,
            "GetActiveRenewedRecords",
            assignment,
            10)!;
    }

    private static bool HasPendingAcknowledgements(
        KafkaShareConsumer<string, string> consumer)
    {
        object tracker = typeof(KafkaShareConsumer<string, string>)
            .GetField("_ackTracker", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(consumer)!;
        return (bool)tracker.GetType()
            .GetProperty("HasPending", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(tracker)!;
    }

    private static long[] CopyOffsets(ShareAcknowledgedOffsets offsets)
    {
        long[] copy = new long[offsets.Length];
        offsets.CopyTo(copy);
        return copy;
    }

    private static Dictionary<TopicPartition, List<AcknowledgementBatchData>> FlushPendingAcknowledgements(
        KafkaShareConsumer<string, string> consumer)
    {
        var tracker = (AcknowledgementTracker)typeof(KafkaShareConsumer<string, string>)
            .GetField("_ackTracker", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(consumer)!;
        return tracker.Flush();
    }

    private static void TrackDeliveredRecord(
        KafkaShareConsumer<string, string> consumer,
        TopicPartition topicPartition,
        long offset)
    {
        var tracker = (AcknowledgementTracker)typeof(KafkaShareConsumer<string, string>)
            .GetField("_ackTracker", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(consumer)!;
        tracker.TrackDeliveredRecords(topicPartition, offset, offset);
    }

    // Inline acknowledgements need an established share session: the request that opens
    // one cannot carry them.
    private static void EstablishSessions(
        KafkaShareConsumer<string, string> consumer,
        params int[] brokerIds)
    {
        foreach (int brokerId in brokerIds)
        {
            SetSessionEpoch(consumer, brokerId, epoch: 1);
        }
    }

    private static int GetSessionEpoch(
        KafkaShareConsumer<string, string> consumer,
        int brokerId)
    {
        var sessionManager = (ShareSessionManager)typeof(KafkaShareConsumer<string, string>)
            .GetField("_sessionManager", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(consumer)!;
        return sessionManager.GetSessionEpoch(brokerId);
    }

    private static object? InvokePrivate(
        KafkaShareConsumer<string, string> consumer,
        string methodName,
        params object?[] arguments)
    {
        return typeof(KafkaShareConsumer<string, string>)
            .GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(consumer, arguments);
    }

    private static void SetMemberId(
        KafkaShareConsumer<string, string> consumer,
        string memberId)
    {
        object coordinator = typeof(KafkaShareConsumer<string, string>)
            .GetField("_coordinator", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(consumer)!;
        typeof(ShareConsumerCoordinator)
            .GetField("_memberId", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(coordinator, memberId);
    }

    private static void PrepareForPoll(
        KafkaShareConsumer<string, string> consumer,
        params TopicPartition[] assignedPartitions)
    {
        typeof(KafkaShareConsumer<string, string>)
            .GetField("_initialized", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(consumer, true);
        object coordinator = typeof(KafkaShareConsumer<string, string>)
            .GetField("_coordinator", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(consumer)!;
        if (assignedPartitions.Length == 0)
        {
            assignedPartitions = [new TopicPartition("topic", 0)];
        }

        typeof(ShareConsumerCoordinator)
            .GetField("_assignedPartitions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(coordinator, assignedPartitions.ToHashSet());
        typeof(ShareConsumerCoordinator)
            .GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(coordinator, CoordinatorState.Stable);
    }

    private sealed class Fixture(
        KafkaShareConsumer<string, string> consumer,
        MetadataManager metadataManager) : IAsyncDisposable
    {
        internal KafkaShareConsumer<string, string> Consumer
        {
            get;
        } = consumer;
        internal MetadataManager MetadataManager
        {
            get;
        } = metadataManager;

        public async ValueTask DisposeAsync()
        {
            await Consumer.DisposeAsync();
            await MetadataManager.DisposeAsync();
        }
    }

    private sealed class CapturingConnection(
        ApiKey apiKey,
        short maximumVersion,
        int brokerId = 1,
        bool includeShareAcknowledge = false,
        bool supportShareFetch = false,
        bool supportShareGroup = false) :
        IKafkaConnection,
        IKafkaCapabilityProvider,
        IKafkaRequestCancellationConnection,
        IKafkaRequestWriteObserverConnection
    {
        public int BrokerId => brokerId;
        public string Host => "localhost";
        public int Port => 9092;
        public bool IsConnected => true;
        public KafkaConnectionCapabilities Capabilities
        {
            get;
        } =
            KafkaConnectionCapabilities.Create(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys =
                [
                    new ApiVersion(apiKey, 0, maximumVersion),
                    .. supportShareFetch ? new[] { new ApiVersion(ApiKey.ShareFetch, 0, 2) } : [],
                    .. includeShareAcknowledge ? new[] { new ApiVersion(ApiKey.ShareAcknowledge, 0, maximumVersion) } : [],
                    .. supportShareGroup
                        ? new[]
                        {
                            new ApiVersion(ApiKey.FindCoordinator,
                                FindCoordinatorRequest.LowestSupportedVersion, FindCoordinatorRequest.HighestSupportedVersion),
                            new ApiVersion(ApiKey.ShareGroupHeartbeat,
                                ShareGroupHeartbeatRequest.LowestSupportedVersion, ShareGroupHeartbeatRequest.HighestSupportedVersion)
                        }
                        : [],
                    new ApiVersion(
                        ApiKey.Metadata,
                        MetadataRequest.LowestSupportedVersion,
                        MetadataRequest.HighestSupportedVersion)
                ]
            });
        internal bool SupportsShareGroup => supportShareGroup;
        internal List<ShareGroupHeartbeatRequest> ShareGroupHeartbeatRequests
        {
            get;
        } = [];
        internal int SendCount
        {
            get; private set;
        }
        internal short LastApiVersion
        {
            get; private set;
        }
        internal ShareFetchRequest? ShareFetchRequest
        {
            get; private set;
        }
        internal List<ShareFetchRequest> ShareFetchRequests
        {
            get;
        } = [];
        internal ShareAcknowledgeRequest? ShareAcknowledgeRequest
        {
            get; private set;
        }
        internal List<MetadataRequest> MetadataRequests
        {
            get;
        } = [];
        internal MetadataResponse? MetadataResponse
        {
            get; init;
        }
        internal Func<CancellationToken, ValueTask<MetadataResponse>>? MetadataHandler
        {
            get; init;
        }
        internal ShareFetchResponse? ShareFetchResponse
        {
            get; init;
        }
        internal Queue<ShareFetchResponse>? ShareFetchResponses
        {
            get; init;
        }
        internal Task? FirstShareFetchPause
        {
            get; init;
        }
        internal ShareAcknowledgeResponse? ShareAcknowledgeResponse
        {
            get; init;
        }
        internal Queue<ShareAcknowledgeResponse>? ShareAcknowledgeResponses
        {
            get; init;
        }
        internal List<ShareAcknowledgeRequest> ShareAcknowledgeRequests
        {
            get;
        } = [];
        internal Exception? ShareFetchException
        {
            get; init;
        }
        internal Action? OnSend
        {
            get; init;
        }
        internal TaskCompletionSource<ShareAcknowledgeResponse>? DelayedFinalAcknowledgement
        {
            get; init;
        }
        internal Func<CancellationToken, ValueTask>? BeforeWrite
        {
            get; init;
        }
        internal Func<ShareFetchRequest, CancellationToken, ValueTask<ShareFetchResponse>>? ShareFetchHandler
        {
            get; init;
        }
        internal Func<ShareAcknowledgeRequest, CancellationToken, ValueTask<ShareAcknowledgeResponse>>? ShareAcknowledgeHandler
        {
            get; init;
        }

        public async ValueTask<TResponse> SendWithResponseCancellationAsync<TRequest, TResponse>(
            TRequest request, short apiVersion, KafkaRequestWriteContext context,
            CancellationToken cancellationToken)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            if (BeforeWrite is not null)
            {
                await BeforeWrite(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            context.MarkWriteStarted();
            return await SendCoreAsync<TRequest, TResponse>(request, apiVersion, context.ResponseCancellationToken);
        }

        public ValueTask<TResponse> SendAsync<TRequest, TResponse>(
            TRequest request, short apiVersion, CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            return BeforeWrite is null
                ? SendCoreAsync<TRequest, TResponse>(request, apiVersion, cancellationToken)
                : SendAfterWriteWaitAsync<TRequest, TResponse>(request, apiVersion, null, cancellationToken);
        }

        public ValueTask<TResponse> SendWithWriteObservationAsync<TRequest, TResponse>(
            TRequest request, short apiVersion, Action requestWriteStarted,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            if (BeforeWrite is not null)
            {
                return SendAfterWriteWaitAsync<TRequest, TResponse>(request, apiVersion, requestWriteStarted, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            requestWriteStarted();
            return SendCoreAsync<TRequest, TResponse>(request, apiVersion, cancellationToken);
        }

        public ValueTask<PipelinedResponse<TResponse>> SendPipelinedWithWriteObservationAfterWriteAsync<TRequest, TResponse>(
            TRequest request, short apiVersion, Action requestWriteStarted,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        private async ValueTask<TResponse> SendAfterWriteWaitAsync<TRequest, TResponse>(
            TRequest request, short apiVersion, Action? requestWriteStarted, CancellationToken cancellationToken)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            await BeforeWrite!(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            requestWriteStarted?.Invoke();
            return await SendCoreAsync<TRequest, TResponse>(request, apiVersion, cancellationToken);
        }

        private ValueTask<TResponse> SendCoreAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            SendCount++;
            LastApiVersion = apiVersion;
            if (request is MetadataRequest metadataRequest)
            {
                MetadataRequests.Add(metadataRequest);
            }

            if (request is MetadataRequest && MetadataHandler is not null)
            {
                OnSend?.Invoke();
                return AwaitMetadataAsync<TResponse>(MetadataHandler(cancellationToken));
            }

            if (request is ShareFetchRequest fetchRequest && ShareFetchHandler is not null)
            {
                ShareFetchRequest = fetchRequest;
                ShareFetchRequests.Add(fetchRequest);
                OnSend?.Invoke();
                return AwaitFetchAsync<TResponse>(ShareFetchHandler(fetchRequest, cancellationToken));
            }

            if (request is ShareAcknowledgeRequest acknowledgeRequest && ShareAcknowledgeHandler is not null)
            {
                ShareAcknowledgeRequest = acknowledgeRequest;
                ShareAcknowledgeRequests.Add(acknowledgeRequest);
                OnSend?.Invoke();
                return AwaitAcknowledgementAsync<TResponse>(ShareAcknowledgeHandler(acknowledgeRequest, cancellationToken));
            }

            IKafkaResponse response = request switch
            {
                ShareFetchRequest fetch => Capture(
                    fetch,
                    ShareFetchResponses is { Count: > 0 }
                        ? ShareFetchResponses.Dequeue()
                        : ShareFetchResponse ?? new ShareFetchResponse
                        {
                            ErrorCode = ErrorCode.None,
                            Responses = [],
                            NodeEndpoints = []
                        }),
                ShareAcknowledgeRequest acknowledge => Capture(
                    acknowledge,
                    ShareAcknowledgeResponses is { Count: > 0 }
                        ? ShareAcknowledgeResponses.Dequeue()
                        : ShareAcknowledgeResponse ?? new ShareAcknowledgeResponse
                        {
                            ErrorCode = ErrorCode.None,
                            Responses = [],
                            NodeEndpoints = []
                        }),
                // The coordinator answers joins with partition 0 of "topic" and leaves with epoch -1.
                FindCoordinatorRequest => new FindCoordinatorResponse
                {
                    Coordinators = [new Coordinator { Key = "share-group", NodeId = brokerId, Host = Host, Port = Port }]
                },
                ShareGroupHeartbeatRequest heartbeat => CaptureHeartbeat(heartbeat),
                MetadataRequest => MetadataResponse ?? new MetadataResponse
                {
                    Brokers = [new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }],
                    Topics =
                    [
                        new TopicMetadata
                        {
                            ErrorCode = ErrorCode.None,
                            Name = "topic",
                            TopicId = s_topicId,
                            Partitions =
                            [
                                new PartitionMetadata
                                {
                                    ErrorCode = ErrorCode.None,
                                    PartitionIndex = 0,
                                    LeaderId = 1,
                                    ReplicaNodes = [1],
                                    IsrNodes = [1]
                                },
                                new PartitionMetadata
                                {
                                    ErrorCode = ErrorCode.None,
                                    PartitionIndex = 1,
                                    LeaderId = 1,
                                    ReplicaNodes = [1],
                                    IsrNodes = [1]
                                }
                            ]
                        }
                    ]
                },
                _ => throw new NotSupportedException(typeof(TRequest).Name)
            };
            OnSend?.Invoke();
            if (request is ShareFetchRequest && ShareFetchException is not null)
            {
                throw ShareFetchException;
            }

            if (request is ShareAcknowledgeRequest { ShareSessionEpoch: ShareSessionManager.CloseEpoch }
                && DelayedFinalAcknowledgement is { } delayed)
            {
                return new ValueTask<TResponse>(AwaitResponseAsync(delayed.Task));
            }

            if (request is ShareFetchRequest && ShareFetchRequests.Count == 1 && FirstShareFetchPause is { } pause)
            {
                return new ValueTask<TResponse>(CompletePausedFetchAsync(pause, (TResponse)response, cancellationToken));
            }

            return new ValueTask<TResponse>((TResponse)response);

            static async Task<TResponse> AwaitResponseAsync(Task<ShareAcknowledgeResponse> pending)
            {
                return (TResponse)(IKafkaResponse)await pending;
            }
        }

        private ShareGroupHeartbeatResponse CaptureHeartbeat(ShareGroupHeartbeatRequest request)
        {
            ShareGroupHeartbeatRequests.Add(request);
            return new ShareGroupHeartbeatResponse
            {
                ErrorCode = ErrorCode.None,
                MemberId = request.MemberId,
                MemberEpoch = request.MemberEpoch < 0 ? -1 : request.MemberEpoch + 1,
                Assignment = request.MemberEpoch == 0
                    ? new ShareGroupHeartbeatAssignment
                    {
                        TopicPartitions = [new ShareGroupHeartbeatTopicPartitions { TopicId = s_topicId, Partitions = [0] }]
                    }
                    : null
            };
        }

        private static async ValueTask<TResponse> AwaitFetchAsync<TResponse>(ValueTask<ShareFetchResponse> response)
            where TResponse : IKafkaResponse
        {
            return (TResponse)(IKafkaResponse)await response;
        }

        private static async ValueTask<TResponse> AwaitAcknowledgementAsync<TResponse>(ValueTask<ShareAcknowledgeResponse> response)
            where TResponse : IKafkaResponse
        {
            return (TResponse)(IKafkaResponse)await response;
        }

        private static async ValueTask<TResponse> AwaitMetadataAsync<TResponse>(ValueTask<MetadataResponse> pending)
            where TResponse : IKafkaResponse
        {
            return (TResponse)(IKafkaResponse)await pending;
        }

        private static async Task<TResponse> CompletePausedFetchAsync<TResponse>(Task pause, TResponse response,
            CancellationToken cancellationToken)
        {
            await pause.WaitAsync(cancellationToken);
            return response;
        }

        private ShareFetchResponse Capture(
            ShareFetchRequest request,
            ShareFetchResponse response)
        {
            ShareFetchRequest = request;
            ShareFetchRequests.Add(request);
            return response;
        }

        private ShareAcknowledgeResponse Capture(
            ShareAcknowledgeRequest request,
            ShareAcknowledgeResponse response)
        {
            ShareAcknowledgeRequest = request;
            ShareAcknowledgeRequests.Add(request);
            return response;
        }

        public ValueTask SendFireAndForgetAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        public Task<TResponse> SendPipelinedAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        public ValueTask SendFireAndForgetWithCallerTimeoutAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        public Task<TResponse> SendPipelinedWithCallerTimeoutAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        public ValueTask ConnectAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }
}
