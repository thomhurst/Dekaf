using System.Net.Sockets;
using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Internal;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Producer;

public sealed class TransactionOffsetCommitTests
{
    private static readonly Guid s_topicId = new("00112233-4455-6677-8899-aabbccddeeff");

    [Test]
    public async Task TV2_WithV6_UsesTopicIdAndConsumerMembership()
    {
        await using Harness harness = CreateHarness(
            transactionVersion: 2,
            txnOffsetCommitMaxVersion: 6,
            topicId: s_topicId);
        var groupMetadata = new ConsumerGroupMetadata
        {
            GroupId = "group-1",
            GenerationId = 7,
            MemberId = "member-1",
            GroupInstanceId = "instance-1"
        };

        await harness.Producer.SendOffsetsToTransactionInternalAsync(
            [new TopicPartitionOffset("orders", 0, 42, leaderEpoch: 3) { Metadata = "metadata-1" }],
            groupMetadata,
            CancellationToken.None);

        TxnOffsetCommitRequest request = harness.Connection.CommitRequests.Single();
        await Assert.That(request.GenerationIdOrMemberEpoch).IsEqualTo(7);
        await Assert.That(request.MemberId).IsEqualTo("member-1");
        await Assert.That(request.GroupInstanceId).IsEqualTo("instance-1");
        await Assert.That(request.Topics.Single().TopicId).IsEqualTo(s_topicId);
        await Assert.That(request.Topics.Single().Partitions.Single().CommittedLeaderEpoch).IsEqualTo(3);
        await Assert.That(request.Topics.Single().Partitions.Single().CommittedMetadata).IsEqualTo("metadata-1");
        await Assert.That(harness.Connection.Requests
                .Select(static recorded => (recorded.ApiKey, recorded.ApiVersion))
                .SequenceEqual(
            [
                (ApiKey.FindCoordinator, (short)5),
                (ApiKey.TxnOffsetCommit, (short)6)
            ]))
            .IsTrue();
    }

    [Test]
    public async Task TV2_WithV6ButUnavailableTopicId_FallsBackToV5()
    {
        await using Harness harness = CreateHarness(transactionVersion: 2, txnOffsetCommitMaxVersion: 6);

        await harness.Producer.SendOffsetsToTransactionInternalAsync(
            [new TopicPartitionOffset("orders", 0, 42)],
            "group-1",
            CancellationToken.None);

        TxnOffsetCommitRequest request = harness.Connection.CommitRequests.Single();
        await Assert.That(request.Topics.Single().Name).IsEqualTo("orders");
        await Assert.That(request.Topics.Single().TopicId).IsEqualTo(Guid.Empty);
        await Assert.That(harness.Connection.Requests
                .Select(static recorded => (recorded.ApiKey, recorded.ApiVersion))
                .SequenceEqual(
            [
                (ApiKey.FindCoordinator, (short)5),
                (ApiKey.Metadata, (short)13),
                (ApiKey.TxnOffsetCommit, (short)5)
            ]))
            .IsTrue();
    }

    [Test]
    public async Task TV2_V6UnknownTopicId_RefreshesMetadataAndRetries()
    {
        var outcomes = new Queue<object>([ErrorCode.UnknownTopicId, ErrorCode.None]);
        await using Harness harness = CreateHarness(
            transactionVersion: 2,
            txnOffsetCommitMaxVersion: 6,
            commitOutcomes: outcomes,
            topicId: s_topicId);

        await harness.Producer.SendOffsetsToTransactionInternalAsync(
            [new TopicPartitionOffset("orders", 0, 42)],
            "group-1",
            CancellationToken.None);

        await Assert.That(harness.Connection.CommitRequests).Count().IsEqualTo(2);
        await Assert.That(harness.Connection.Requests.Count(static request =>
            request.ApiKey == ApiKey.Metadata)).IsEqualTo(1);
    }

    [Test]
    [Arguments(ErrorCode.GroupIdNotFound)]
    [Arguments(ErrorCode.StaleMemberEpoch)]
    public async Task TV2_V6MembershipError_IsAbortable(ErrorCode errorCode)
    {
        var outcomes = new Queue<object>([errorCode]);
        await using Harness harness = CreateHarness(
            transactionVersion: 2,
            txnOffsetCommitMaxVersion: 6,
            commitOutcomes: outcomes,
            topicId: s_topicId);

        AbortableTransactionException? exception = await Assert.That(() => harness.Producer.SendOffsetsToTransactionInternalAsync(
                [new TopicPartitionOffset("orders", 0, 42)],
                "group-1",
                CancellationToken.None).AsTask())
            .Throws<AbortableTransactionException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(errorCode);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.AbortableError);
    }

    [Test]
    [Arguments((short)1, (short)4, ErrorCode.IllegalGeneration)]
    [Arguments((short)2, (short)4, ErrorCode.IllegalGeneration)]
    [Arguments((short)2, (short)5, ErrorCode.IllegalGeneration)]
    [Arguments((short)2, (short)5, ErrorCode.UnknownMemberId)]
    [Arguments((short)2, (short)5, ErrorCode.FencedInstanceId)]
    public async Task GroupMismatch_AbortsTransaction_AndProducerCompletesANewOne(
        short transactionVersion,
        short txnOffsetCommitMaxVersion,
        ErrorCode errorCode)
    {
        var outcomes = new Queue<object>([errorCode]);
        await using Harness harness = CreateHarness(
            transactionVersion,
            txnOffsetCommitMaxVersion,
            commitOutcomes: outcomes);
        harness.Producer._transactionState = TransactionState.Ready;
        var groupMetadata = new ConsumerGroupMetadata
        {
            GroupId = "group-1",
            GenerationId = 7,
            MemberId = "member-1",
            GroupInstanceId = "instance-1"
        };
        TopicPartitionOffset[] offsets = [new TopicPartitionOffset("orders", 0, 42)];

        ITransaction<string, string> failed = harness.Producer.BeginTransaction();
        AbortableTransactionException? exception = await Assert.That(() => failed.SendOffsetsToTransactionAsync(offsets, groupMetadata).AsTask())
            .Throws<AbortableTransactionException>();
        await Assert.That(exception!.ErrorCode).IsEqualTo(errorCode);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.AbortableError);
        await Assert.That(harness.Connection.CommitRequests.Single().GenerationIdOrMemberEpoch).IsEqualTo(7);

        await failed.AbortAsync();
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.Ready);

        ITransaction<string, string> next = harness.Producer.BeginTransaction();
        await next.SendOffsetsToTransactionAsync(offsets, groupMetadata);
        await next.CommitAsync();

        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.Ready);
        await Assert.That(harness.Connection.CommitRequests).Count().IsEqualTo(2);
        await Assert.That(harness.Connection.EndTxnRequests
                .Select(static request => request.Committed)
                .SequenceEqual([false, true]))
            .IsTrue();
    }

    [Test]
    [Arguments(ErrorCode.UnknownTopicOrPartition, ErrorCode.StaleMemberEpoch)]
    [Arguments(ErrorCode.StaleMemberEpoch, ErrorCode.UnknownTopicOrPartition)]
    public async Task MixedPartitionErrors_ActOnTheMostSevere_WithoutRetrying(
        ErrorCode firstPartitionError,
        ErrorCode secondPartitionError)
    {
        var outcomes = new Queue<object>([new[] { firstPartitionError, secondPartitionError }]);
        await using Harness harness = CreateHarness(
            transactionVersion: 2,
            txnOffsetCommitMaxVersion: 5,
            commitOutcomes: outcomes);

        AbortableTransactionException? exception = await Assert.That(() => harness.Producer.SendOffsetsToTransactionInternalAsync(
                [new TopicPartitionOffset("orders", 0, 42), new TopicPartitionOffset("orders", 1, 43)],
                "group-1",
                CancellationToken.None).AsTask())
            .Throws<AbortableTransactionException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.StaleMemberEpoch);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.AbortableError);
        await Assert.That(harness.Connection.CommitRequests).Count().IsEqualTo(1);
    }

    [Test]
    public async Task MixedPartitionErrors_FatalOutranksAbortable()
    {
        var outcomes = new Queue<object>([new[] { ErrorCode.IllegalGeneration, ErrorCode.ProducerFenced }]);
        await using Harness harness = CreateHarness(
            transactionVersion: 2,
            txnOffsetCommitMaxVersion: 5,
            commitOutcomes: outcomes);

        FatalTransactionException? exception = await Assert.That(() => harness.Producer.SendOffsetsToTransactionInternalAsync(
                [new TopicPartitionOffset("orders", 0, 42), new TopicPartitionOffset("orders", 1, 43)],
                "group-1",
                CancellationToken.None).AsTask())
            .Throws<FatalTransactionException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.ProducerFenced);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.FatalError);
    }

    [Test]
    [Arguments(ErrorCode.ProducerFenced, true)]
    [Arguments(ErrorCode.ProducerFenced, false)]
    [Arguments(ErrorCode.StaleMemberEpoch, true)]
    [Arguments(ErrorCode.StaleMemberEpoch, false)]
    public async Task TV2_V6TopicMismatch_DoesNotHideTerminalPartitionError(
        ErrorCode partitionError,
        bool mismatchFirst)
    {
        // A topic whose ID no longer maps is retriable on its own, but it must not discard a
        // fatal or abortable error that another topic in the same response reports.
        var outcomes = new Queue<object>([new UnrequestedTopicOutcome(partitionError, mismatchFirst)]);
        await using Harness harness = CreateHarness(
            transactionVersion: 2,
            txnOffsetCommitMaxVersion: 6,
            commitOutcomes: outcomes,
            topicId: s_topicId);

        TransactionException? exception = await Assert.That(() => harness.Producer.SendOffsetsToTransactionInternalAsync(
                [new TopicPartitionOffset("orders", 0, 42)],
                "group-1",
                CancellationToken.None).AsTask())
            .Throws<TransactionException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(partitionError);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(
            partitionError == ErrorCode.ProducerFenced
                ? TransactionState.FatalError
                : TransactionState.AbortableError);
        await Assert.That(harness.Connection.CommitRequests).Count().IsEqualTo(1);
    }

    [Test]
    public async Task TV2_V6TopicMismatch_WithoutTerminalError_RefreshesMetadataAndRetries()
    {
        var outcomes = new Queue<object>([new UnrequestedTopicOutcome(ErrorCode.None, MismatchFirst: false)]);
        await using Harness harness = CreateHarness(
            transactionVersion: 2,
            txnOffsetCommitMaxVersion: 6,
            commitOutcomes: outcomes,
            topicId: s_topicId);

        await harness.Producer.SendOffsetsToTransactionInternalAsync(
            [new TopicPartitionOffset("orders", 0, 42)],
            "group-1",
            CancellationToken.None);

        await Assert.That(harness.Connection.CommitRequests).Count().IsEqualTo(2);
        await Assert.That(harness.Connection.Requests.Count(static request =>
            request.ApiKey == ApiKey.Metadata)).IsEqualTo(1);
    }

    [Test]
    public async Task TV2_WithV5_SkipsAddOffsetsAndUsesV5()
    {
        await using Harness harness = CreateHarness(transactionVersion: 2, txnOffsetCommitMaxVersion: 5);

        await harness.Producer.SendOffsetsToTransactionInternalAsync(
            [new TopicPartitionOffset("orders", 0, 42)],
            "group-1",
            CancellationToken.None);

        await Assert.That(harness.Connection.Requests
                .Select(static request => (request.ApiKey, request.ApiVersion))
                .SequenceEqual(
                [
                    (ApiKey.FindCoordinator, (short)5),
                    (ApiKey.TxnOffsetCommit, (short)5)
                ]))
            .IsTrue();
    }

    [Test]
    public async Task TV1_WithV5Capability_RetainsAddOffsetsAndCapsAtV4()
    {
        await using Harness harness = CreateHarness(transactionVersion: 1, txnOffsetCommitMaxVersion: 5);

        await harness.Producer.SendOffsetsToTransactionInternalAsync(
            [new TopicPartitionOffset("orders", 0, 42)],
            "group-1",
            CancellationToken.None);

        await Assert.That(harness.Connection.Requests
                .Select(static request => (request.ApiKey, request.ApiVersion))
                .SequenceEqual(
                [
                    (ApiKey.AddOffsetsToTxn, (short)4),
                    (ApiKey.FindCoordinator, (short)5),
                    (ApiKey.TxnOffsetCommit, (short)4)
                ]))
            .IsTrue();
    }

    [Test]
    public async Task TV2_WithoutV5_FallsBackToAddOffsetsAndV4()
    {
        await using Harness harness = CreateHarness(transactionVersion: 2, txnOffsetCommitMaxVersion: 4);

        await harness.Producer.SendOffsetsToTransactionInternalAsync(
            [new TopicPartitionOffset("orders", 0, 42)],
            "group-1",
            CancellationToken.None);

        await Assert.That(harness.Connection.Requests
                .Select(static request => (request.ApiKey, request.ApiVersion))
                .SequenceEqual(
                [
                    (ApiKey.FindCoordinator, (short)5),
                    (ApiKey.AddOffsetsToTxn, (short)4),
                    (ApiKey.TxnOffsetCommit, (short)4)
                ]))
            .IsTrue();
    }

    [Test]
    public async Task TV2_LostCommitResponse_RetriesV5WithoutReenumeratingOffsets()
    {
        var outcomes = new Queue<object>([new IOException("response lost"), ErrorCode.None]);
        await using Harness harness = CreateHarness(
            transactionVersion: 2,
            txnOffsetCommitMaxVersion: 5,
            commitOutcomes: outcomes);
        int enumerationCount = 0;

        IEnumerable<TopicPartitionOffset> SingleUseOffsets()
        {
            enumerationCount++;
            if (enumerationCount > 1)
            {
                throw new InvalidOperationException("Offsets were re-enumerated");
            }

            yield return new TopicPartitionOffset("orders", 0, 42);
        }

        await harness.Producer.SendOffsetsToTransactionInternalAsync(
            SingleUseOffsets(),
            "group-1",
            CancellationToken.None);

        await Assert.That(enumerationCount).IsEqualTo(1);
        await Assert.That(harness.Connection.Requests
                .Select(static request => (request.ApiKey, request.ApiVersion))
                .SequenceEqual(
            [
                (ApiKey.FindCoordinator, (short)5),
                (ApiKey.TxnOffsetCommit, (short)5),
                (ApiKey.FindCoordinator, (short)5),
                (ApiKey.TxnOffsetCommit, (short)5)
            ]))
            .IsTrue();
    }

    [Test]
    public async Task TV2_NotCoordinator_RefreshesOnlyGroupCoordinator()
    {
        var outcomes = new Queue<object>([ErrorCode.NotCoordinator, ErrorCode.None]);
        await using Harness harness = CreateHarness(
            transactionVersion: 2,
            txnOffsetCommitMaxVersion: 5,
            commitOutcomes: outcomes);

        await harness.Producer.SendOffsetsToTransactionInternalAsync(
            [new TopicPartitionOffset("orders", 0, 42)],
            "group-1",
            CancellationToken.None);

        string[] coordinatorKeys = harness.Connection.Requests
            .Where(static request => request.ApiKey == ApiKey.FindCoordinator)
            .Select(static request => request.CoordinatorKey!)
            .ToArray();
        await Assert.That(coordinatorKeys).IsEquivalentTo(["group-1", "group-1"]);
    }

    [Test]
    public async Task TV2_RetriableCommitError_RetriesBeyondPreviousAttemptLimit()
    {
        var outcomes = new Queue<object>(
        [
            ErrorCode.CoordinatorLoadInProgress,
            ErrorCode.CoordinatorLoadInProgress,
            ErrorCode.CoordinatorLoadInProgress,
            ErrorCode.CoordinatorLoadInProgress,
            ErrorCode.CoordinatorLoadInProgress,
            ErrorCode.None
        ]);
        await using Harness harness = CreateHarness(
            transactionVersion: 2,
            txnOffsetCommitMaxVersion: 5,
            commitOutcomes: outcomes);

        await harness.Producer.SendOffsetsToTransactionInternalAsync(
            [new TopicPartitionOffset("orders", 0, 42)],
            "group-1",
            CancellationToken.None);

        await Assert.That(harness.Connection.CommitRequests).Count().IsEqualTo(6);
    }

    [Test]
    public async Task TV2_TransportFailuresUntilDeadline_ArePreservedAsTimeoutCause()
    {
        var transactionClock = new FakeTransactionClock();
        var outcomes = new Queue<object>(
        [
            new IOException("coordinator connection lost"),
            new IOException("coordinator connection lost")
        ]);
        await using Harness harness = CreateHarness(
            transactionVersion: 2,
            txnOffsetCommitMaxVersion: 5,
            commitOutcomes: outcomes,
            maxBlockMs: 60_000,
            transactionClock: transactionClock,
            commitFailureAdvanceMs: 30_000);

        KafkaTimeoutException? exception = await Assert.That(() => harness.Producer.SendOffsetsToTransactionInternalAsync(
                [new TopicPartitionOffset("orders", 0, 42)],
                "group-1",
                CancellationToken.None).AsTask())
            .Throws<KafkaTimeoutException>();

        await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Transaction);
        await Assert.That(exception.InnerException).IsTypeOf<IOException>();
        await Assert.That(exception.InnerException!.Message).IsEqualTo("coordinator connection lost");
        await Assert.That(harness.Connection.CommitRequests).Count().IsEqualTo(2);
    }

    [Test]
    public async Task TV2_GroupCoordinatorLookupTransportFailure_RetriesWithinDeadline()
    {
        await using Harness harness = CreateHarness(
            transactionVersion: 2,
            txnOffsetCommitMaxVersion: 5,
            findCoordinatorFailures: new Queue<Exception>([new IOException("group coordinator connection lost")]));

        await harness.Producer.SendOffsetsToTransactionInternalAsync(
            [new TopicPartitionOffset("orders", 0, 42)],
            "group-1",
            CancellationToken.None);

        await Assert.That(harness.Connection.Requests.Count(static request =>
            request.ApiKey == ApiKey.FindCoordinator)).IsEqualTo(2);
        await Assert.That(harness.Connection.CommitRequests).Count().IsEqualTo(1);
    }

    [Test]
    public async Task TV2_PersistentGroupCoordinatorLookupTransportFailure_IsPreservedAsTimeoutCause()
    {
        var transactionClock = new FakeTransactionClock();
        await using Harness harness = CreateHarness(
            transactionVersion: 2,
            txnOffsetCommitMaxVersion: 5,
            findCoordinatorFailures: new Queue<Exception>(
            [
                new IOException("group coordinator connection lost"),
                new IOException("group coordinator connection lost"),
                new IOException("group coordinator connection lost")
            ]),
            maxBlockMs: 60_000,
            transactionClock: transactionClock,
            transportFailureAdvanceMs: 30_000);

        KafkaTimeoutException? exception = await Assert.That(() => harness.Producer.SendOffsetsToTransactionInternalAsync(
                [new TopicPartitionOffset("orders", 0, 42)],
                "group-1",
                CancellationToken.None).AsTask())
            .Throws<KafkaTimeoutException>();

        await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Transaction);
        await Assert.That(exception.InnerException).IsTypeOf<IOException>();
        await Assert.That(harness.Connection.Requests.Count(static request =>
            request.ApiKey == ApiKey.FindCoordinator)).IsEqualTo(2);
        await Assert.That(harness.Connection.CommitRequests).Count().IsEqualTo(0);
    }

    [Test]
    public async Task TV1_AddOffsetsTransportFailure_RediscoversTransactionCoordinatorAndRetries()
    {
        await using Harness harness = CreateHarness(
            transactionVersion: 1,
            txnOffsetCommitMaxVersion: 4,
            addOffsetsFailures: new Queue<Exception>([new SocketException((int)SocketError.ConnectionReset)]));

        await harness.Producer.SendOffsetsToTransactionInternalAsync(
            [new TopicPartitionOffset("orders", 0, 42)],
            "group-1",
            CancellationToken.None);

        await Assert.That(harness.Connection.Requests
                .Select(static recorded => (recorded.ApiKey, recorded.CoordinatorKey))
                .SequenceEqual(
            [
                (ApiKey.AddOffsetsToTxn, null),
                (ApiKey.FindCoordinator, "transaction-1"),
                (ApiKey.AddOffsetsToTxn, null),
                (ApiKey.FindCoordinator, "group-1"),
                (ApiKey.TxnOffsetCommit, null)
            ]))
            .IsTrue();
        await Assert.That(harness.Connection.CommitRequests).Count().IsEqualTo(1);
    }

    [Test]
    public async Task TV2_GroupCoordinatorErrorResponse_RetriesWithoutRegisteringTheErrorNode()
    {
        // An error response names node -1 with an empty host; registering it would leave the
        // pool with a broker it can never connect to.
        await using Harness harness = CreateHarness(
            transactionVersion: 2,
            txnOffsetCommitMaxVersion: 5,
            coordinatorErrorResponsesBeforeSuccess: 1);

        await harness.Producer.SendOffsetsToTransactionInternalAsync(
            [new TopicPartitionOffset("orders", 0, 42)],
            "group-1",
            CancellationToken.None);

        await Assert.That(harness.Connection.CommitRequests).Count().IsEqualTo(1);
        await Assert.That(harness.IsBrokerRegistered(-1)).IsFalse();
        await Assert.That(harness.IsBrokerRegistered(1)).IsTrue();
    }

    [Test]
    public async Task TV2_MetadataRefreshFailureBetweenCommitRetries_IsBestEffort()
    {
        // The refresh between retries only helps the next attempt find the topic. When it fails
        // for a reason no filter classifies, the commit's own typed outcome must stay the result.
        var outcomes = new Queue<object>([ErrorCode.UnknownTopicOrPartition, ErrorCode.None]);
        await using Harness harness = CreateHarness(
            transactionVersion: 2,
            txnOffsetCommitMaxVersion: 5,
            commitOutcomes: outcomes,
            failMetadataRefresh: true);

        await harness.Producer.SendOffsetsToTransactionInternalAsync(
            [new TopicPartitionOffset("orders", 0, 42)],
            "group-1",
            CancellationToken.None);

        await Assert.That(harness.Connection.CommitRequests).Count().IsEqualTo(2);
        await Assert.That(harness.Connection.Requests.Count(static request =>
            request.ApiKey == ApiKey.Metadata)).IsGreaterThanOrEqualTo(1);
    }

    [Test]
    public async Task TV2_EmptyCoordinatorResponse_RetriesWithinDeadline()
    {
        await using Harness harness = CreateHarness(
            transactionVersion: 2,
            txnOffsetCommitMaxVersion: 5,
            emptyCoordinatorResponsesBeforeSuccess: 1);

        await harness.Producer.SendOffsetsToTransactionInternalAsync(
            [new TopicPartitionOffset("orders", 0, 42)],
            "group-1",
            CancellationToken.None);

        await Assert.That(harness.Connection.Requests.Count(static request =>
            request.ApiKey == ApiKey.FindCoordinator)).IsEqualTo(2);
        await Assert.That(harness.Connection.CommitRequests).Count().IsEqualTo(1);
    }

    [Test]
    public async Task TV2_EmptyBrokerMetadata_RefreshesAndRetriesWithinDeadline()
    {
        await using Harness harness = CreateHarness(
            transactionVersion: 2,
            txnOffsetCommitMaxVersion: 5,
            startWithEmptyBrokerMetadata: true);

        await harness.Producer.SendOffsetsToTransactionInternalAsync(
            [new TopicPartitionOffset("orders", 0, 42)],
            "group-1",
            CancellationToken.None);

        await Assert.That(harness.Connection.Requests.Any(static request =>
            request.ApiKey == ApiKey.Metadata)).IsTrue();
        await Assert.That(harness.Connection.CommitRequests).Count().IsEqualTo(1);
    }

    [Test]
    public async Task TV2_TransactionAbortable_UsesKip890Classification()
    {
        var outcomes = new Queue<object>([ErrorCode.TransactionAbortable]);
        await using Harness harness = CreateHarness(
            transactionVersion: 2,
            txnOffsetCommitMaxVersion: 5,
            commitOutcomes: outcomes);

        AbortableTransactionException? exception = await Assert.That(() => harness.Producer.SendOffsetsToTransactionInternalAsync(
                [new TopicPartitionOffset("orders", 0, 42)],
                "group-1",
                CancellationToken.None).AsTask())
            .Throws<AbortableTransactionException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.TransactionAbortable);
        await Assert.That(harness.Producer._transactionState).IsEqualTo(TransactionState.AbortableError);
    }

    [Test]
    public async Task TV2_SharedConnection_ReusesTheCompletionPollAcrossTransactions()
    {
        await using Harness harness = CreateHarness(transactionVersion: 2, txnOffsetCommitMaxVersion: 6);
        harness.Producer.StartPreviousTransactionCompletionWait();
        harness.Producer.StartPreviousTransactionCompletionWait();

        List<DescribeTransactionsRequest> polls = harness.Connection.CompletionPolls;
        await Assert.That(polls).Count().IsEqualTo(2);
        await Assert.That(polls[1]).IsSameReferenceAs(polls[0]);
        await Assert.That(polls[0].TransactionalIds).IsEquivalentTo(["transaction-1"]);
    }

    private static Harness CreateHarness(
        short transactionVersion,
        short txnOffsetCommitMaxVersion,
        Queue<object>? commitOutcomes = null,
        Guid topicId = default,
        int findCoordinatorDelayMs = 0,
        int emptyCoordinatorResponsesBeforeSuccess = 0,
        bool startWithEmptyBrokerMetadata = false,
        int retryBackoffMs = 0,
        // Far beyond any scheduling delay: the budget's cancellation token runs on real time, so
        // deadline tests spend it on the fake clock instead of waiting it out.
        int maxBlockMs = 60_000,
        FakeTransactionClock? transactionClock = null,
        int commitFailureAdvanceMs = 0,
        Queue<Exception>? findCoordinatorFailures = null,
        Queue<Exception>? addOffsetsFailures = null,
        int transportFailureAdvanceMs = 0,
        int coordinatorErrorResponsesBeforeSuccess = 0,
        bool failMetadataRefresh = false)
    {
        var connection = new RecordingConnection(
            txnOffsetCommitMaxVersion,
            commitOutcomes,
            topicId,
            findCoordinatorDelayMs,
            emptyCoordinatorResponsesBeforeSuccess,
            transactionClock,
            commitFailureAdvanceMs,
            findCoordinatorFailures,
            addOffsetsFailures,
            transportFailureAdvanceMs,
            coordinatorErrorResponsesBeforeSuccess,
            failMetadataRefresh);
        var connectionPool = new ConnectionPool(
            "transaction-offset-tests",
            connectionOptions: null,
            connectionsPerBroker: 1,
            connectionFactory: (_, _, _, _, _) => ValueTask.FromResult<IKafkaConnection>(connection));
        connectionPool.RegisterBroker(1, "localhost", 9092);

        var metadataManager = new MetadataManager(connectionPool, ["localhost:9092"]);
        metadataManager.Metadata.Update(startWithEmptyBrokerMetadata
            ? new MetadataResponse { Brokers = [], Topics = [] }
            : CreateMetadataResponse(topicId));
        metadataManager.ObserveClusterCapabilities(
            "cluster-a",
            KafkaConnectionCapabilities.Create(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys = [],
                FinalizedFeaturesEpoch = 1,
                FinalizedFeatures =
                [
                    new FinalizedFeature(
                        "transaction.version",
                        transactionVersion,
                        transactionVersion)
                ]
            }));

        var producer = new KafkaProducer<string, string>(
            new ProducerOptions
            {
                BootstrapServers = ["localhost:9092"],
                TransactionalId = "transaction-1",
                RetryBackoffMs = retryBackoffMs,
                RetryBackoffMaxMs = retryBackoffMs,
                CloseTimeoutMs = 100,
                MaxBlockMs = maxBlockMs
            },
            Serializers.String,
            Serializers.String,
            connectionPool,
            metadataManager,
            DekafMemoryBudget.Global,
            transactionTimestampProvider: transactionClock is null ? null : transactionClock.GetMilliseconds);
        SetField(producer, "_initialized", true);
        SetField(producer, "_producerId", 42L);
        SetField(producer, "_producerEpoch", (short)3);
        SetField(producer, "_transactionCoordinatorId", 1);
        SetField(producer, "_currentTransactionFeatureVersion", transactionVersion);
        producer._currentTransactionUsesTV2 = transactionVersion >= 2;
        producer._transactionState = TransactionState.InTransaction;

        return new Harness(producer, connectionPool, metadataManager, connection);
    }

    private static void SetField<T>(object target, string name, T value)
    {
        target.GetType()
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(target, value);
    }

    private sealed class Harness(
        KafkaProducer<string, string> producer,
        ConnectionPool connectionPool,
        MetadataManager metadataManager,
        RecordingConnection connection) : IAsyncDisposable
    {
        internal KafkaProducer<string, string> Producer
        {
            get;
        } = producer;
        internal RecordingConnection Connection
        {
            get;
        } = connection;

        internal bool IsBrokerRegistered(int brokerId)
        {
            var brokers = (System.Collections.IDictionary)typeof(ConnectionPool)
                .GetField("_brokers", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(connectionPool)!;
            return brokers.Contains(brokerId);
        }

        public async ValueTask DisposeAsync()
        {
            Producer._transactionState = TransactionState.Ready;
            await Producer.DisposeAsync().ConfigureAwait(false);
            await metadataManager.DisposeAsync().ConfigureAwait(false);
            await connectionPool.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class FakeTransactionClock
    {
        private long _milliseconds;

        internal long GetMilliseconds()
        {
            return Volatile.Read(ref _milliseconds);
        }

        internal void Advance(int milliseconds)
        {
            Interlocked.Add(ref _milliseconds, milliseconds);
        }
    }

    private sealed class RecordingConnection(
        short txnOffsetCommitMaxVersion,
        Queue<object>? commitOutcomes,
        Guid topicId,
        int findCoordinatorDelayMs,
        int emptyCoordinatorResponsesBeforeSuccess,
        FakeTransactionClock? transactionClock,
        int commitFailureAdvanceMs,
        Queue<Exception>? findCoordinatorFailures,
        Queue<Exception>? addOffsetsFailures,
        int transportFailureAdvanceMs,
        int coordinatorErrorResponsesBeforeSuccess,
        bool failMetadataRefresh) : IKafkaConnection, IKafkaCapabilityProvider, IKafkaRequestWriteObserverConnection
    {
        /// <summary>
        /// Dequeues the next scripted transport failure for the request kind, failing the request
        /// the way a dropped connection would; an empty queue lets the normal response builder run.
        /// </summary>
        private bool TryTakeTransportFailure(Queue<Exception>? failures, out Exception failure)
        {
            if (failures is { Count: > 0 })
            {
                transactionClock?.Advance(transportFailureAdvanceMs);
                failure = failures.Dequeue();
                return true;
            }

            failure = null!;
            return false;
        }

        private int _findCoordinatorRequests;
        public int BrokerId => 1;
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
                    new ApiVersion(ApiKey.AddOffsetsToTxn, 3, 4),
                    new ApiVersion(ApiKey.EndTxn, 3, 5),
                    new ApiVersion(ApiKey.DescribeTransactions, 0, 0),
                    new ApiVersion(ApiKey.InitProducerId, 3, 5),
                    new ApiVersion(ApiKey.FindCoordinator, 4, 5),
                    new ApiVersion(ApiKey.Metadata, 9, 13),
                    new ApiVersion(ApiKey.TxnOffsetCommit, 3, txnOffsetCommitMaxVersion)
                ]
            });
        internal List<RecordedRequest> Requests
        {
            get;
        } = [];
        internal List<TxnOffsetCommitRequest> CommitRequests
        {
            get;
        } = [];
        internal List<DescribeTransactionsRequest> CompletionPolls
        {
            get;
        } = [];
        internal List<EndTxnRequest> EndTxnRequests
        {
            get;
        } = [];

        public ValueTask<TResponse> SendAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            Requests.Add(new RecordedRequest(
                KafkaMessageMetadata<TRequest, TResponse>.ApiKey,
                apiVersion,
                request is FindCoordinatorRequest coordinatorRequest ? coordinatorRequest.Key : null));

            if (request is FindCoordinatorRequest delayedFindCoordinatorRequest
                && findCoordinatorDelayMs > 0)
            {
                return CreateDelayedFindCoordinatorResponseAsync<TResponse>(
                    delayedFindCoordinatorRequest,
                    cancellationToken);
            }

            if (request is FindCoordinatorRequest && TryTakeTransportFailure(findCoordinatorFailures, out Exception findCoordinatorFailure))
            {
                return ValueTask.FromException<TResponse>(findCoordinatorFailure);
            }

            if (request is AddOffsetsToTxnRequest && TryTakeTransportFailure(addOffsetsFailures, out Exception addOffsetsFailure))
            {
                return ValueTask.FromException<TResponse>(addOffsetsFailure);
            }

            // Not a transport failure: the metadata manager wraps it in its own
            // InvalidOperationException, which no retry filter classifies as transient.
            if (request is MetadataRequest && failMetadataRefresh)
            {
                return ValueTask.FromException<TResponse>(new NotSupportedException("metadata refresh rejected"));
            }

            IKafkaResponse response = request switch
            {
                AddOffsetsToTxnRequest => new AddOffsetsToTxnResponse { ErrorCode = ErrorCode.None },
                DescribeTransactionsRequest poll => CreateCompletionResponse(poll),
                EndTxnRequest endTxn => CreateEndTxnResponse(endTxn),
                InitProducerIdRequest => new InitProducerIdResponse
                {
                    ErrorCode = ErrorCode.None,
                    ProducerId = 42,
                    ProducerEpoch = 4
                },
                FindCoordinatorRequest findRequest => CreateFindCoordinatorResponse(findRequest),
                MetadataRequest => CreateMetadataResponse(topicId),
                TxnOffsetCommitRequest txnOffsetCommit => CreateCommitResponse(txnOffsetCommit),
                _ => throw new NotSupportedException(typeof(TRequest).Name)
            };

            return ValueTask.FromResult((TResponse)response);
        }

        private async ValueTask<TResponse> CreateDelayedFindCoordinatorResponseAsync<TResponse>(
            FindCoordinatorRequest request,
            CancellationToken cancellationToken)
            where TResponse : IKafkaResponse
        {
            await Task.Delay(findCoordinatorDelayMs, cancellationToken).ConfigureAwait(false);
            return (TResponse)(IKafkaResponse)CreateFindCoordinatorResponse(request);
        }

        private FindCoordinatorResponse CreateFindCoordinatorResponse(FindCoordinatorRequest request)
        {
            int requestNumber = Interlocked.Increment(ref _findCoordinatorRequests);
            if (requestNumber <= coordinatorErrorResponsesBeforeSuccess)
            {
                // The shape a broker answers with when it cannot name a coordinator yet.
                return new FindCoordinatorResponse
                {
                    Coordinators =
                    [
                        new Coordinator
                        {
                            Key = request.Key,
                            NodeId = -1,
                            Host = string.Empty,
                            Port = -1,
                            ErrorCode = ErrorCode.CoordinatorNotAvailable
                        }
                    ]
                };
            }

            return new FindCoordinatorResponse
            {
                Coordinators = requestNumber <= emptyCoordinatorResponsesBeforeSuccess
                    ? []
                    :
                    [
                        new Coordinator
                        {
                            Key = request.Key,
                            NodeId = 1,
                            Host = "localhost",
                            Port = 9092,
                            ErrorCode = ErrorCode.None
                        }
                    ]
            };
        }

        private TxnOffsetCommitResponse CreateCommitResponse(TxnOffsetCommitRequest request)
        {
            CommitRequests.Add(request);
            object outcome = commitOutcomes is { Count: > 0 }
                ? commitOutcomes.Dequeue()
                : ErrorCode.None;
            if (outcome is Exception exception)
            {
                transactionClock?.Advance(commitFailureAdvanceMs);
                throw exception;
            }

            // One error code for every partition, or one per partition in request order.
            var partitionErrors = outcome as ErrorCode[];
            var unrequestedTopic = outcome as UnrequestedTopicOutcome?;
            int partitionNumber = 0;
            var topics = request.Topics.Select(topic => new TxnOffsetCommitResponseTopic
            {
                Name = topic.Name,
                TopicId = topic.TopicId,
                Partitions = topic.Partitions.Select(partition =>
                    new TxnOffsetCommitResponsePartition
                    {
                        PartitionIndex = partition.PartitionIndex,
                        ErrorCode = unrequestedTopic?.PartitionError
                            ?? partitionErrors?[partitionNumber++]
                            ?? (ErrorCode)outcome
                    }).ToArray()
            }).ToList();

            if (unrequestedTopic is { } extra)
            {
                // A topic ID the request never named, which the response map rejects.
                var mismatch = new TxnOffsetCommitResponseTopic
                {
                    Name = string.Empty,
                    TopicId = Guid.NewGuid(),
                    Partitions = [new TxnOffsetCommitResponsePartition { PartitionIndex = 0, ErrorCode = ErrorCode.None }]
                };
                topics.Insert(extra.MismatchFirst ? 0 : topics.Count, mismatch);
            }

            return new TxnOffsetCommitResponse { Topics = topics.ToArray() };
        }

        private DescribeTransactionsResponse CreateCompletionResponse(DescribeTransactionsRequest poll)
        {
            CompletionPolls.Add(poll);
            return new DescribeTransactionsResponse
            {
                TransactionStates =
                [
                    new DescribeTransactionsResponseState
                    {
                        TransactionalId = poll.TransactionalIds[0],
                        TransactionState = "CompleteCommit",
                        Topics = []
                    }
                ]
            };
        }

        private EndTxnResponse CreateEndTxnResponse(EndTxnRequest request)
        {
            EndTxnRequests.Add(request);
            // The bumped identity a TV2 broker returns.
            return new EndTxnResponse
            {
                ErrorCode = ErrorCode.None,
                ProducerId = request.ProducerId,
                ProducerEpoch = (short)(request.ProducerEpoch + 1)
            };
        }

        public ValueTask<TResponse> SendWithWriteObservationAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            Action requestWriteStarted,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            requestWriteStarted();
            return SendAsync<TRequest, TResponse>(request, apiVersion, cancellationToken);
        }

        public ValueTask<PipelinedResponse<TResponse>> SendPipelinedWithWriteObservationAfterWriteAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            Action requestWriteStarted,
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
    }

    /// <summary>
    /// A response that reports <paramref name="PartitionError"/> for every requested partition and
    /// adds an unrequested topic ID, before or after the requested topics.
    /// </summary>
    private readonly record struct UnrequestedTopicOutcome(ErrorCode PartitionError, bool MismatchFirst);

    private readonly record struct RecordedRequest(
        ApiKey ApiKey,
        short ApiVersion,
        string? CoordinatorKey);

    private static MetadataResponse CreateMetadataResponse(Guid topicId)
    {
        return new()
        {
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }],
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = "orders",
                    TopicId = topicId,
                    Partitions =
                    [
                        new PartitionMetadata
                        {
                            ErrorCode = ErrorCode.None,
                            PartitionIndex = 0,
                            LeaderId = 1,
                            ReplicaNodes = [1],
                            IsrNodes = [1]
                        }
                    ]
                }
            ]
        };
    }
}
