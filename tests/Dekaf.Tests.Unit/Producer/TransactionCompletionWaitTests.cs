using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Reflection;
using Dekaf.Errors;
using Dekaf.Internal;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// Under transaction version 2 the coordinator answers EndTxn before it has written the
/// transaction's markers, and a partition leader that enrolls the next transaction's partition
/// in that window waits out the broker's 20 ms retry. The producer therefore holds the next
/// transaction's first produce until the coordinator reports the previous one complete (#5072).
/// </summary>
public sealed class TransactionCompletionWaitTests
{
    [Test]
    [Arguments(0, 0)]
    [Arguments(1, 0)]
    [Arguments(2, 1)]
    [Arguments(3, 2)]
    [Arguments(4, 4)]
    [Arguments(5, 8)]
    [Arguments(6, 8)]
    [Arguments(100, 8)]
    public async Task PollDelay_PollsTwiceAtOnceThenBacksOffBelowTheBrokerRetryInterval(int attempt, int expectedDelayMs)
    {
        await Assert.That(KafkaProducer<string, string>.PreviousTransactionCompletionPollDelayMs(attempt))
            .IsEqualTo(expectedDelayMs);
    }

    [Test]
    [Arguments("PrepareCommit", true)]
    [Arguments("PrepareAbort", true)]
    [Arguments("CompleteCommit", false)]
    [Arguments("CompleteAbort", false)]
    [Arguments("Empty", false)]
    [Arguments("Ongoing", false)]
    [Arguments("PrepareEpochFence", false)]
    public async Task CompletingStates_AreOnlyThePrepareStatesEndTxnLeaves(string state, bool completing)
    {
        await Assert.That(KafkaProducer<string, string>.IsCompletingTransactionState(state)).IsEqualTo(completing);
    }

    [Test]
    [Timeout(30_000)]
    public async Task ImplicitEnrollment_WaitsUntilCoordinatorReportsPreviousTransactionComplete(
        CancellationToken cancellationToken)
    {
        var polls = new ScriptedCompletionPolls(cancellationToken);
        polls.Enqueue(false);
        TaskCompletionSource<bool> completed = polls.EnqueuePending();
        await using TestProducer test = await TestProducer.CreateAsync(polls.PollAsync);
        KafkaProducer<string, string> producer = test.Producer;
        producer._transactionHasNoBrokerState = true;

        producer.StartPreviousTransactionCompletionWait();
        await polls.WaitForCallsAsync(2);

        ReadyBatch batch = CreateBatch("orders", 0);
        var pendingPartitions = new HashSet<TopicPartition>();
        var waiterNotified = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        TransactionPartitionEnrollmentResult held = producer.TryEnsurePartitionsInTransaction(
            [batch],
            1,
            waiterNotified.SetResult,
            pendingPartitions,
            []);

        await Assert.That(held.IsEnrolled).IsFalse();
        await Assert.That(held.Error).IsNull();
        await Assert.That(pendingPartitions).IsEquivalentTo([batch.TopicPartition]);
        await Assert.That(waiterNotified.Task.IsCompleted).IsFalse();
        // Nothing was written, so an abort now still has no broker state to end.
        await Assert.That(producer._transactionHasNoBrokerState).IsTrue();
        await Assert.That(producer._partitionsInTransaction).DoesNotContain(batch.TopicPartition);

        completed.SetResult(true);

        await Assert.That(await waiterNotified.Task.WaitAsync(cancellationToken)).IsNull();
        TransactionPartitionEnrollmentResult enrolled = producer.TryEnsurePartitionsInTransaction(
            [batch],
            1,
            static _ =>
            {
            },
            [],
            []);
        await Assert.That(enrolled.IsEnrolled).IsTrue();
        await Assert.That(producer._transactionHasNoBrokerState).IsFalse();
        await Assert.That(producer._partitionsInTransaction).Contains(batch.TopicPartition);
    }

    [Test]
    [Timeout(30_000)]
    public async Task ExplicitEnrollment_IsNotHeldByTheImplicitEnrollmentWait(CancellationToken cancellationToken)
    {
        var polls = new ScriptedCompletionPolls(cancellationToken);
        TaskCompletionSource<bool> completed = polls.EnqueuePending();
        int addPartitionsRequests = 0;
        await using TestProducer test = await TestProducer.CreateAsync(
            polls.PollAsync,
            addPartitionsToTransaction: (_, _) =>
            {
                Interlocked.Increment(ref addPartitionsRequests);
                return ValueTask.CompletedTask;
            });
        KafkaProducer<string, string> producer = test.Producer;

        producer.StartPreviousTransactionCompletionWait();
        await polls.WaitForCallsAsync(1);
        producer._currentTransactionUsesTV2 = false;

        // AddPartitionsToTxn retries CONCURRENT_TRANSACTIONS on the client, so it needs no wait.
        var enrollmentCompleted = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        TransactionPartitionEnrollmentResult result = producer.TryEnsurePartitionsInTransaction(
            [CreateBatch("orders", 0)],
            1,
            enrollmentCompleted.SetResult,
            [],
            []);

        await Assert.That(result.IsEnrolled).IsFalse();
        await Assert.That(await enrollmentCompleted.Task.WaitAsync(cancellationToken)).IsNull();
        await Assert.That(addPartitionsRequests).IsEqualTo(1);
        completed.SetResult(true);
    }

    [Test]
    [Timeout(30_000)]
    public async Task PollFailure_ReleasesHeldEnrollmentAndKeepsPollingLaterTransactions(
        CancellationToken cancellationToken)
    {
        var polls = new ScriptedCompletionPolls(cancellationToken);
        TaskCompletionSource<bool> failed = polls.EnqueuePending();
        await using TestProducer test = await TestProducer.CreateAsync(polls.PollAsync);
        KafkaProducer<string, string> producer = test.Producer;

        producer.StartPreviousTransactionCompletionWait();
        await polls.WaitForCallsAsync(1);
        var waiterNotified = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        TransactionPartitionEnrollmentResult held = producer.TryEnsurePartitionsInTransaction(
            [CreateBatch("orders", 0)],
            1,
            waiterNotified.SetResult,
            [],
            []);
        await Assert.That(held.IsEnrolled).IsFalse();

        // A transport failure only loses the shortcut: the produce still gets the broker's retry.
        failed.SetException(new SocketException((int)SocketError.ConnectionReset));

        await Assert.That(await waiterNotified.Task.WaitAsync(cancellationToken)).IsNull();
        await Assert.That(producer.TryEnsurePartitionsInTransaction(
            [CreateBatch("orders", 1)],
            1,
            static _ =>
            {
            },
            [],
            []).IsEnrolled).IsTrue();

        polls.Enqueue(true);
        producer.StartPreviousTransactionCompletionWait();
        await polls.WaitForCallsAsync(2);
    }

    [Test]
    [Timeout(30_000)]
    public async Task UnansweredPoll_ReleasesHeldEnrollmentAfterTheRequestTimeout(CancellationToken cancellationToken)
    {
        var polls = new ScriptedCompletionPolls(cancellationToken);
        _ = polls.EnqueuePending();
        await using TestProducer test = await TestProducer.CreateAsync(polls.PollAsync, requestTimeoutMs: 200);
        KafkaProducer<string, string> producer = test.Producer;

        producer.StartPreviousTransactionCompletionWait();
        await polls.WaitForCallsAsync(1);
        var waiterNotified = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        TransactionPartitionEnrollmentResult held = producer.TryEnsurePartitionsInTransaction(
            [CreateBatch("orders", 0)],
            1,
            waiterNotified.SetResult,
            [],
            []);
        await Assert.That(held.IsEnrolled).IsFalse();

        // The coordinator never answers; the wait's budget covers the poll in flight, so the hold
        // ends after the request timeout rather than when the poll's own timeout fires.
        await Assert.That(await waiterNotified.Task.WaitAsync(cancellationToken)).IsNull();
        await Assert.That(polls.Calls).IsEqualTo(1);
        await Assert.That(producer.TryEnsurePartitionsInTransaction(
            [CreateBatch("orders", 1)],
            1,
            static _ =>
            {
            },
            [],
            []).IsEnrolled).IsTrue();
    }

    [Test]
    [Timeout(30_000)]
    public async Task UnsupportedDescribeTransactions_StopsWaitingForLaterTransactions(
        CancellationToken cancellationToken)
    {
        var polls = new ScriptedCompletionPolls(cancellationToken);
        TaskCompletionSource<bool> unsupported = polls.EnqueuePending();
        await using TestProducer test = await TestProducer.CreateAsync(polls.PollAsync);
        KafkaProducer<string, string> producer = test.Producer;

        producer.StartPreviousTransactionCompletionWait();
        await polls.WaitForCallsAsync(1);
        var waiterNotified = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = producer.TryEnsurePartitionsInTransaction(
            [CreateBatch("orders", 0)],
            1,
            waiterNotified.SetResult,
            [],
            []);
        unsupported.SetException(new BrokerVersionException("DescribeTransactions is not supported."));
        await Assert.That(await waiterNotified.Task.WaitAsync(cancellationToken)).IsNull();

        producer.StartPreviousTransactionCompletionWait();

        await Assert.That(producer.TryEnsurePartitionsInTransaction(
            [CreateBatch("orders", 1)],
            1,
            static _ =>
            {
            },
            [],
            []).IsEnrolled).IsTrue();
        await Assert.That(polls.Calls).IsEqualTo(1);
    }

    [Test]
    [Timeout(30_000)]
    public async Task SupersededWait_DoesNotReleaseTheNewerTransactionsWait(CancellationToken cancellationToken)
    {
        var polls = new ScriptedCompletionPolls(cancellationToken);
        TaskCompletionSource<bool> first = polls.EnqueuePending();
        TaskCompletionSource<bool> second = polls.EnqueuePending();
        await using TestProducer test = await TestProducer.CreateAsync(polls.PollAsync);
        KafkaProducer<string, string> producer = test.Producer;

        producer.StartPreviousTransactionCompletionWait();
        await polls.WaitForCallsAsync(1);
        producer.StartPreviousTransactionCompletionWait();
        await polls.WaitForCallsAsync(2);

        var waiterNotified = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = producer.TryEnsurePartitionsInTransaction(
            [CreateBatch("orders", 0)],
            1,
            waiterNotified.SetResult,
            [],
            []);

        first.SetResult(true);
        await WaitForTrackedWaitsAsync(producer, expected: 1, cancellationToken);
        await Assert.That(producer.TryEnsurePartitionsInTransaction(
            [CreateBatch("orders", 0)],
            1,
            static _ =>
            {
            },
            [],
            []).IsEnrolled).IsFalse();

        second.SetResult(true);

        await Assert.That(await waiterNotified.Task.WaitAsync(cancellationToken)).IsNull();
    }

    /// <summary>
    /// The producer tracks each wait until it returns, so the superseded wait has finished (without
    /// touching the shared state) once only the newer one is tracked.
    /// </summary>
    private static async Task WaitForTrackedWaitsAsync(
        KafkaProducer<string, string> producer,
        int expected,
        CancellationToken cancellationToken)
    {
        var tracked = (ConcurrentDictionary<Task, byte>)typeof(KafkaProducer<string, string>)
            .GetField("_partitionEnrollmentTasks", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(producer)!;
        while (tracked.Count != expected)
        {
            await Task.Delay(1, cancellationToken);
        }
    }

    internal static ReadyBatch CreateBatch(string topic, int partition)
    {
        var batch = new ReadyBatch();
        batch.Initialize(
            new TopicPartition(topic, partition),
            new RecordBatch(),
            completionSourcesArray: null,
            completionSourcesCount: 1,
            dataSize: 1,
            recordCount: 1);
        return batch;
    }

    /// <summary>The answers the fake coordinator gives, one per poll, in order.</summary>
    private sealed class ScriptedCompletionPolls(CancellationToken testCancellation)
    {
        private readonly Queue<Task<bool>> _answers = new();
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public void Enqueue(bool complete)
        {
            lock (_answers)
            {
                _answers.Enqueue(Task.FromResult(complete));
            }
        }

        public TaskCompletionSource<bool> EnqueuePending()
        {
            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_answers)
            {
                _answers.Enqueue(answer.Task);
            }

            return answer;
        }

        public async ValueTask<bool> PollAsync(CancellationToken cancellationToken)
        {
            Task<bool> answer;
            lock (_answers)
            {
                answer = _answers.Dequeue();
            }

            Interlocked.Increment(ref _calls);
            return await answer.WaitAsync(cancellationToken);
        }

        public async Task WaitForCallsAsync(int calls)
        {
            while (Calls < calls)
            {
                await Task.Delay(1, testCancellation);
            }
        }
    }

    internal sealed class TestProducer : IAsyncDisposable
    {
        private readonly ConnectionPool _connectionPool;
        private readonly MetadataManager _metadataManager;

        private TestProducer(
            ConnectionPool connectionPool,
            MetadataManager metadataManager,
            KafkaProducer<string, string> producer)
        {
            _connectionPool = connectionPool;
            _metadataManager = metadataManager;
            Producer = producer;
        }

        public KafkaProducer<string, string> Producer
        {
            get;
        }

        public static ValueTask<TestProducer> CreateAsync(
            Func<CancellationToken, ValueTask<bool>> isPreviousTransactionComplete,
            Func<IReadOnlyList<TopicPartition>, CancellationToken, ValueTask>? addPartitionsToTransaction = null,
            int requestTimeoutMs = 30_000)
        {
            var options = new ProducerOptions
            {
                BootstrapServers = ["localhost:9092"],
                TransactionalId = "test-txn-id",
                RequestTimeoutMs = requestTimeoutMs,
                CloseTimeoutMs = 100,
                RetryBackoffMs = 0,
                RetryBackoffMaxMs = 0
            };
            var connectionPool = new ConnectionPool(
                options.ClientId,
                connectionOptions: null,
                connectionsPerBroker: 1,
                connectionFactory: (_, _, _, _, _) =>
                    throw new InvalidOperationException("The completion wait tests use the injected callbacks."));
            var metadataManager = new MetadataManager(connectionPool, options.BootstrapServers);
            var producer = new KafkaProducer<string, string>(
                options,
                Serializers.String,
                Serializers.String,
                connectionPool,
                metadataManager,
                DekafMemoryBudget.Global,
                addPartitionsToTransaction: addPartitionsToTransaction,
                isPreviousTransactionComplete: isPreviousTransactionComplete);
            producer._currentTransactionUsesTV2 = true;
            return ValueTask.FromResult(new TestProducer(connectionPool, metadataManager, producer));
        }

        public async ValueTask DisposeAsync()
        {
            await Producer.DisposeAsync();
            await _metadataManager.DisposeAsync();
            await _connectionPool.DisposeAsync();
        }
    }
}
