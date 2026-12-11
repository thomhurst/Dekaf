using System.Reflection;
using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;

namespace Dekaf.Tests.Unit.ShareConsumer;

public sealed partial class ShareConsumerRenewalTests
{
    private static IEnumerable<byte> ExpandAcknowledgementTypes(long firstOffset, long lastOffset, IReadOnlyList<byte> types)
    {
        return types.Count == 1 ? Enumerable.Repeat(types[0], checked((int)(lastOffset - firstOffset + 1))) : types;
    }

    [Test]
    [Arguments(false, false, false)]
    [Arguments(true, false, false)]
    [Arguments(false, true, false)]
    [Arguments(true, true, false)]
    [Arguments(false, true, true)]
    [Arguments(true, true, true)]
    public async Task Poll_ParseFailure_ReleasesAcquisitionsAfterAssignmentChange(
        bool prepared, bool revoke, bool failFirstCommit)
    {
        int nextPartition = revoke ? 1 : 0;
        int attempts = 0;
        bool failReleaseCommit = false;
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2, includeShareAcknowledge: true)
        {
            ShareFetchResponses = new([CreateFetchResponse(0, 100, 3), CreateFetchResponse(nextPartition, 200)]),
            ShareAcknowledgeHandler = (_, _) => new(CreateAcknowledgeResponse((0,
                ++attempts == 1 && failReleaseCommit ? ErrorCode.TopicAuthorizationFailed : ErrorCode.None)))
        };
        WindowCountingDeserializer deserializer = prepared
            ? new PreparedWindowCountingDeserializer(2, new OperationCanceledException()) : new WindowCountingDeserializer(2, new OperationCanceledException());
        await using Fixture fixture = CreateFixture(connection, ShareAcknowledgementMode.Implicit,
            maxPollRecords: 1, valueDeserializer: deserializer);
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using (IAsyncEnumerator<ShareConsumeResult<string, string>> first = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator())
        {
            await Assert.That(await first.MoveNextAsync()).IsTrue();
            await Assert.That(first.Current.Offset).IsEqualTo(100);
        }

        await using (IAsyncEnumerator<ShareConsumeResult<string, string>> failedParse = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator())
        {
            await Assert.That(async () => await failedParse.MoveNextAsync()).Throws<OperationCanceledException>();
        }

        attempts = 0;
        connection.ShareAcknowledgeRequests.Clear();
        failReleaseCommit = failFirstCommit;
        PrepareForPoll(fixture.Consumer, new TopicPartition("topic", nextPartition));
        if (failFirstCommit)
        {
            await using IAsyncEnumerator<ShareConsumeResult<string, string>> failedCommit = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator();
            await Assert.That(async () => await failedCommit.MoveNextAsync()).Throws<KafkaException>();
            await Assert.That(connection.ShareFetchRequests).HasSingleItem();
        }

        await using IAsyncEnumerator<ShareConsumeResult<string, string>> next = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator();
        await Assert.That(await next.MoveNextAsync()).IsTrue();
        await Assert.That(next.Current.Offset).IsEqualTo(200);
        await Assert.That(attempts).IsEqualTo(revoke ? (failFirstCommit ? 2 : 1) : 0);
        ShareAcknowledgeBatch? released = revoke
            ? connection.ShareAcknowledgeRequests[^1].Topics[0].Partitions[0].AcknowledgementBatches[0]
            : null;
        ShareFetchAcknowledgementBatch? inline = revoke ? null
            : connection.ShareFetchRequests[^1].Topics[0].Partitions[0].AcknowledgementBatches?[0]
                ?? throw new InvalidOperationException("Expected inline acknowledgements for the retained partition.");
        // The first window committed offset 100 before parsing the remaining buffer.
        await Assert.That(released?.FirstOffset ?? inline!.FirstOffset).IsEqualTo(101);
        await Assert.That(released?.LastOffset ?? inline!.LastOffset).IsEqualTo(102);
        await Assert.That(ExpandAcknowledgementTypes(released?.FirstOffset ?? inline!.FirstOffset,
            released?.LastOffset ?? inline!.LastOffset, released?.AcknowledgeTypes ?? inline!.AcknowledgeTypes))
            .IsEquivalentTo([(byte)AcknowledgeType.Release, (byte)AcknowledgeType.Release]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Poll_LaterPartitionFailure_PreservesEarlierDeliveredDisposition(bool prepared)
    {
        ShareFetchResponse response = TwoPartitionResponse(2, 2);
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2, includeShareAcknowledge: true)
        {
            ShareFetchResponses = new([response])
        };
        WindowCountingDeserializer deserializer = prepared
            ? new PreparedWindowCountingDeserializer(3, new OperationCanceledException()) : new WindowCountingDeserializer(3, new OperationCanceledException());
        await using Fixture fixture = CreateFixture(connection, ShareAcknowledgementMode.Implicit,
            maxPollRecords: 4, valueDeserializer: deserializer);
        PrepareForPoll(fixture.Consumer, new("topic", 0), new("topic", 1));
        fixture.Consumer.Subscribe("topic");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using IAsyncEnumerator<ShareConsumeResult<string, string>> poll = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator();
        for (long offset = 100L; offset < 102; offset++)
        {
            await Assert.That(await poll.MoveNextAsync()).IsTrue();
            await Assert.That(poll.Current.Offset).IsEqualTo(offset);
        }

        await Assert.That(async () => await poll.MoveNextAsync()).Throws<OperationCanceledException>();
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> outcomes = FlushPendingAcknowledgements(fixture.Consumer);
        AcknowledgementBatchData delivered = outcomes[new("topic", 0)][0];
        await Assert.That(ExpandAcknowledgementTypes(delivered.FirstOffset, delivered.LastOffset, delivered.AcknowledgeTypes))
            .IsEquivalentTo([(byte)AcknowledgeType.Accept, (byte)AcknowledgeType.Accept]);
        AcknowledgementBatchData undisclosed = outcomes[new("topic", 1)][0];
        await Assert.That(ExpandAcknowledgementTypes(undisclosed.FirstOffset, undisclosed.LastOffset, undisclosed.AcknowledgeTypes))
            .IsEquivalentTo([(byte)AcknowledgeType.Release, (byte)AcknowledgeType.Release]);
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task Poll_RevokedAcquisition_ReleasesParsedAndUnparsedRemainder(int maxPollRecords)
    {
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2, includeShareAcknowledge: true)
        {
            ShareFetchResponses = new([TwoPartitionResponse(3, 2)]),
            ShareAcknowledgeResponse = CreateAcknowledgeResponse((0, ErrorCode.None))
        };
        await using Fixture fixture = CreateFixture(connection, ShareAcknowledgementMode.Implicit,
            maxPollRecords: maxPollRecords, valueDeserializer: Serializers.String);
        PrepareForPoll(fixture.Consumer, new("topic", 0), new("topic", 1));
        fixture.Consumer.Subscribe("topic");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using (IAsyncEnumerator<ShareConsumeResult<string, string>> first = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator())
        {
            await Assert.That(await first.MoveNextAsync()).IsTrue();
            await Assert.That(first.Current.Offset).IsEqualTo(100);
        }

        PrepareForPoll(fixture.Consumer, new TopicPartition("topic", 1));
        await using IAsyncEnumerator<ShareConsumeResult<string, string>> next = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator();
        await Assert.That(await next.MoveNextAsync()).IsTrue();
        await Assert.That(next.Current.Offset).IsEqualTo(200);
        await Assert.That(connection.ShareAcknowledgeRequests).HasSingleItem();
        ShareAcknowledgePartition released = connection.ShareAcknowledgeRequests[0].Topics[0].Partitions[0];
        await Assert.That(released.PartitionIndex).IsEqualTo(0);
        await Assert.That(released.AcknowledgementBatches).HasSingleItem();
        await Assert.That(released.AcknowledgementBatches[0].FirstOffset).IsEqualTo(100);
        await Assert.That(released.AcknowledgementBatches[0].LastOffset).IsEqualTo(102);
        await Assert.That(released.AcknowledgementBatches[0].AcknowledgeTypes)
            .IsEquivalentTo([(byte)AcknowledgeType.Accept, (byte)AcknowledgeType.Release, (byte)AcknowledgeType.Release]);
        await Assert.That(connection.ShareFetchRequests).HasSingleItem();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Poll_RevokedAcquisition_RetriesReleaseAfterCommitFailure(bool emptyAssignment)
    {
        var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2, includeShareAcknowledge: true)
        {
            ShareFetchResponses = new([CreateFetchResponse(0, 100, 3), CreateFetchResponse(1, 200)]),
            ShareAcknowledgeHandler = (_, _) =>
            {
                if (++attempts == 1)
                {
                    return new(CreateAcknowledgeResponse((0, ErrorCode.TopicAuthorizationFailed)));
                }

                acknowledged.TrySetResult();
                return new(CreateAcknowledgeResponse((0, ErrorCode.None)));
            }
        };
        await using Fixture fixture = CreateFixture(connection, ShareAcknowledgementMode.Implicit,
            maxPollRecords: 4, valueDeserializer: Serializers.String);
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using (IAsyncEnumerator<ShareConsumeResult<string, string>> first = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator())
        {
            await Assert.That(await first.MoveNextAsync()).IsTrue();
        }

        PrepareForPoll(fixture.Consumer, new TopicPartition("topic", 1));
        if (emptyAssignment)
        {
            object coordinator = typeof(KafkaShareConsumer<string, string>)
                .GetField("_coordinator", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(fixture.Consumer)!;
            typeof(ShareConsumerCoordinator).GetField("_assignedPartitions", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(coordinator, new HashSet<TopicPartition>());
        }

        await using (IAsyncEnumerator<ShareConsumeResult<string, string>> failed = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator())
        {
            await Assert.That(async () => await failed.MoveNextAsync()).Throws<KafkaException>();
        }

        await using IAsyncEnumerator<ShareConsumeResult<string, string>> retry = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator();
        Task<bool> pending = retry.MoveNextAsync().AsTask();
        await acknowledged.Task.WaitAsync(stop.Token);
        if (emptyAssignment)
        {
            stop.Cancel();
            await Assert.That(async () => await pending).Throws<OperationCanceledException>();
        }
        else
        {
            await Assert.That(await pending).IsTrue();
            await Assert.That(retry.Current.Offset).IsEqualTo(200);
        }

        await Assert.That(attempts).IsEqualTo(2);
        ShareAcknowledgeBatch released = connection.ShareAcknowledgeRequests[1].Topics[0].Partitions[0].AcknowledgementBatches[0];
        await Assert.That(released.AcknowledgeTypes)
            .IsEquivalentTo([(byte)AcknowledgeType.Accept, (byte)AcknowledgeType.Release, (byte)AcknowledgeType.Release]);
    }

    [Test]
    [Arguments(ErrorCode.UnknownTopicId)]
    [Arguments(ErrorCode.UnknownTopicOrPartition)]
    public async Task Poll_RevokedPartitionOfDeletedTopic_ReportsLostAcknowledgementsAndKeepsDelivering(ErrorCode errorCode)
    {
        // Deleting a topic revokes its partition while the poll still holds its acknowledgements.
        // The broker can never accept them, so the poll reports the loss and keeps delivering.
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2, includeShareAcknowledge: true)
        {
            ShareFetchResponses = new([CreateFetchResponse(0, 100, 3), CreateFetchResponse(1, 200)]),
            ShareAcknowledgeHandler = (_, _) => new(CreateAcknowledgeResponse((0, errorCode)))
        };
        var outcomes = new List<ShareAcknowledgementCommitResult>();
        await using Fixture fixture = CreateFixture(connection, ShareAcknowledgementMode.Implicit,
            maxPollRecords: 4, acknowledgementCommitCallback: results => outcomes.AddRange(results.ToArray()),
            valueDeserializer: Serializers.String);
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using (IAsyncEnumerator<ShareConsumeResult<string, string>> first = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator())
        {
            await Assert.That(await first.MoveNextAsync()).IsTrue();
        }

        PrepareForPoll(fixture.Consumer, new TopicPartition("topic", 1));
        await using IAsyncEnumerator<ShareConsumeResult<string, string>> next = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator();

        await Assert.That(await next.MoveNextAsync()).IsTrue();
        await Assert.That(next.Current.Offset).IsEqualTo(200);
        await Assert.That(connection.ShareAcknowledgeRequests).HasSingleItem();
        ShareAcknowledgementCommitResult lost = outcomes.Single(static outcome => outcome.TopicPartition.Partition == 0);
        await Assert.That(((KafkaException)lost.Exception!).ErrorCode).IsEqualTo(errorCode);
    }

    [Test]
    [Arguments(1, false)]
    [Arguments(2, false)]
    [Arguments(1, true)]
    [Arguments(2, true)]
    public async Task Poll_Resubscribe_CommitsPreviousAcquisitionsBeforeNewFetch(
        int maxPollRecords, bool failFirstCommit)
    {
        int attempts = 0;
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2, includeShareAcknowledge: true)
        {
            ShareFetchResponses = new([CreateFetchResponse(0, 100, 3), CreateFetchResponse(1, 200)]),
            ShareAcknowledgeHandler = (_, _) => new(CreateAcknowledgeResponse((0,
                ++attempts == 1 && failFirstCommit ? ErrorCode.TopicAuthorizationFailed : ErrorCode.None)))
        };
        await using Fixture fixture = CreateFixture(connection, ShareAcknowledgementMode.Implicit,
            maxPollRecords: maxPollRecords, valueDeserializer: Serializers.String);
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using (IAsyncEnumerator<ShareConsumeResult<string, string>> first = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator())
        {
            await Assert.That(await first.MoveNextAsync()).IsTrue();
            await Assert.That(first.Current.Offset).IsEqualTo(100);
        }

        // Subscribe discards the old windows before the replacement assignment arrives.
        // Inline acknowledgements in its next ShareFetch cannot include partition zero.
        fixture.Consumer.Subscribe("topic", "additional-topic");
        PrepareForPoll(fixture.Consumer, new TopicPartition("topic", 1));
        if (failFirstCommit)
        {
            await using IAsyncEnumerator<ShareConsumeResult<string, string>> failed = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator();
            await Assert.That(async () => await failed.MoveNextAsync()).Throws<KafkaException>();
            await Assert.That(connection.ShareFetchRequests).HasSingleItem();
        }

        await using IAsyncEnumerator<ShareConsumeResult<string, string>> next = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator();
        await Assert.That(await next.MoveNextAsync()).IsTrue();
        await Assert.That(next.Current.Offset).IsEqualTo(200);
        await Assert.That(attempts).IsEqualTo(failFirstCommit ? 2 : 1);
        await Assert.That(connection.ShareFetchRequests.Count).IsEqualTo(2);
        ShareAcknowledgePartition released = connection.ShareAcknowledgeRequests[^1].Topics[0].Partitions[0];
        await Assert.That(released.PartitionIndex).IsEqualTo(0);
        await Assert.That(released.AcknowledgementBatches[0].FirstOffset).IsEqualTo(100);
        await Assert.That(released.AcknowledgementBatches[0].LastOffset).IsEqualTo(102);
        await Assert.That(released.AcknowledgementBatches[0].AcknowledgeTypes)
            .IsEquivalentTo([(byte)AcknowledgeType.Accept, (byte)AcknowledgeType.Release, (byte)AcknowledgeType.Release]);
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task Poll_Resubscribe_RetainedAssignmentKeepsAcknowledgementsInline(int maxPollRecords)
    {
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2, includeShareAcknowledge: true)
        {
            ShareFetchResponses = new([CreateFetchResponse(0, 100, 3), CreateFetchResponse(0, 200)])
        };
        await using Fixture fixture = CreateFixture(connection, ShareAcknowledgementMode.Implicit,
            maxPollRecords: maxPollRecords, valueDeserializer: Serializers.String);
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using (IAsyncEnumerator<ShareConsumeResult<string, string>> first = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator())
        {
            await Assert.That(await first.MoveNextAsync()).IsTrue();
        }

        fixture.Consumer.Subscribe("topic", "additional-topic");
        await using IAsyncEnumerator<ShareConsumeResult<string, string>> next = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator();
        await Assert.That(await next.MoveNextAsync()).IsTrue();
        await Assert.That(next.Current.Offset).IsEqualTo(200);
        await Assert.That(connection.ShareAcknowledgeRequests).IsEmpty();
        IReadOnlyList<ShareFetchAcknowledgementBatch> inline = connection.ShareFetchRequests[1].Topics[0].Partitions[0].AcknowledgementBatches
            ?? throw new InvalidOperationException("Expected inline acknowledgements for the retained partition.");
        await Assert.That(inline).HasSingleItem();
        await Assert.That(inline[0].AcknowledgeTypes)
            .IsEquivalentTo([(byte)AcknowledgeType.Accept, (byte)AcknowledgeType.Release, (byte)AcknowledgeType.Release]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Poll_Resubscribe_RetriesFailedInlineReleaseAfterAssignmentChange(bool transportFailure)
    {
        var failedFetch = new TaskCompletionSource<ShareFetchResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        int fetches = 0;
        var connection = new CapturingConnection(ApiKey.ShareFetch, 2, includeShareAcknowledge: true)
        {
            ShareFetchHandler = (request, _) => ++fetches switch
            {
                1 => new(CreateFetchResponse(0, 100, 3)),
                2 => new(failedFetch.Task),
                _ when request.Topics[0].Partitions[0].PartitionIndex == 0 =>
                    ValueTask.FromException<ShareFetchResponse>(new IOException("inline release retry failed")),
                _ => new(CreateFetchResponse(1, 200))
            },
            ShareAcknowledgeResponse = CreateAcknowledgeResponse((0, ErrorCode.None))
        };
        await using Fixture fixture = CreateFixture(connection, ShareAcknowledgementMode.Implicit,
            maxPollRecords: 1, valueDeserializer: Serializers.String);
        PrepareForPoll(fixture.Consumer);
        fixture.Consumer.Subscribe("topic");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using (IAsyncEnumerator<ShareConsumeResult<string, string>> first = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator())
        {
            await Assert.That(await first.MoveNextAsync()).IsTrue();
        }

        fixture.Consumer.Subscribe("topic", "additional-topic");
        await using IAsyncEnumerator<ShareConsumeResult<string, string>> next = fixture.Consumer.PollAsync(stop.Token).GetAsyncEnumerator();
        Task<bool> pending = next.MoveNextAsync().AsTask();
        await Assert.That(pending.IsCompleted).IsFalse();
        await Assert.That(connection.ShareFetchRequests[1].Topics[0].Partitions[0].AcknowledgementBatches)
            .IsNotNull();
        // The old assignment still allowed inline release when the request started.
        // Its failure arrives only after partition zero has been revoked.
        PrepareForPoll(fixture.Consumer, new TopicPartition("topic", 1));
        if (transportFailure)
        {
            failedFetch.SetException(new IOException("inline release failed"));
        }
        else
        {
            failedFetch.SetResult(new ShareFetchResponse
            {
                ErrorCode = ErrorCode.TopicAuthorizationFailed,
                Responses = [],
                NodeEndpoints = []
            });
        }

        await Assert.That(await pending).IsTrue();
        await Assert.That(next.Current.Offset).IsEqualTo(200);

        if (transportFailure)
        {
            // The transport failure closed the share session, and a ShareAcknowledge cannot open
            // one. The release waits for the fetch that reopened it and goes out on the next poll.
            await Assert.That(connection.ShareAcknowledgeRequests).IsEmpty();
            await Assert.That(await next.MoveNextAsync()).IsTrue();
        }

        await Assert.That(connection.ShareAcknowledgeRequests).HasSingleItem();
        await Assert.That(connection.ShareAcknowledgeRequests[0].ShareSessionEpoch).IsNotEqualTo(0);
        ShareAcknowledgePartition released = connection.ShareAcknowledgeRequests[0].Topics[0].Partitions[0];
        await Assert.That(released.PartitionIndex).IsEqualTo(0);
        await Assert.That(released.AcknowledgementBatches[0].FirstOffset).IsEqualTo(100);
        await Assert.That(released.AcknowledgementBatches[0].LastOffset).IsEqualTo(102);
        await Assert.That(released.AcknowledgementBatches[0].AcknowledgeTypes)
            .IsEquivalentTo([(byte)AcknowledgeType.Accept, (byte)AcknowledgeType.Release, (byte)AcknowledgeType.Release]);
    }

    private static ShareFetchResponse TwoPartitionResponse(int firstCount, int secondCount)
    {
        return new()
        {
            ErrorCode = ErrorCode.None,
            NodeEndpoints = [],
            Responses = [new ShareFetchResponseTopic
            {
                TopicId = s_topicId,
                Partitions =
                [
                    CreateFetchResponse(0, 100, firstCount).Responses[0].Partitions[0],
                    CreateFetchResponse(1, 200, secondCount).Responses[0].Partitions[0]
                ]
            }]
        };
    }
}
