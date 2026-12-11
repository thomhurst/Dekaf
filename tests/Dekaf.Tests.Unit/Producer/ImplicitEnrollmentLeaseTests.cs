using System.Reflection;
using Dekaf.Errors;
using Dekaf.Producer;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// Under transaction version 2 each partition leader enrolls its new partitions with the
/// coordinator itself, and the coordinator answers a second leader that arrives during the first
/// one's add with CONCURRENT_TRANSACTIONS, which the leader retries only after 20 ms. The producer
/// therefore lets one leader at a time send new partitions (#5075).
/// </summary>
public sealed class ImplicitEnrollmentLeaseTests
{
    private const int LeaderA = 1;
    private const int LeaderB = 2;

    [Test]
    [Timeout(30_000)]
    public async Task OtherLeader_HoldsNewPartitionsUntilTheEnrollingLeaderIsReleased(
        CancellationToken cancellationToken)
    {
        await using TransactionCompletionWaitTests.TestProducer test = await CreateProducerAsync();
        KafkaProducer<string, string> producer = test.Producer;
        ReadyBatch leaderBBatch = TransactionCompletionWaitTests.CreateBatch("orders", 1);

        await Assert.That(Enroll(producer, LeaderA, "orders", 0)).IsEqualTo(
            TransactionPartitionEnrollmentResult.EnrolledWithLease);

        var pendingPartitions = new HashSet<TopicPartition>();
        var waiterNotified = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        TransactionPartitionEnrollmentResult held = producer.TryEnsurePartitionsInTransaction(
            [leaderBBatch],
            1,
            waiterNotified.SetResult,
            pendingPartitions,
            [],
            LeaderB);

        await Assert.That(held).IsEqualTo(TransactionPartitionEnrollmentResult.Pending);
        await Assert.That(pendingPartitions).IsEquivalentTo([leaderBBatch.TopicPartition]);
        await Assert.That(producer._partitionsInTransaction).DoesNotContain(leaderBBatch.TopicPartition);

        // A release from a leader that does not hold the lease (a request of an earlier
        // transaction) leaves the hold in place.
        producer.ReleaseImplicitEnrollmentLease(LeaderB);
        await Assert.That(waiterNotified.Task.IsCompleted).IsFalse();

        producer.ReleaseImplicitEnrollmentLease(LeaderA);

        await Assert.That(await waiterNotified.Task.WaitAsync(cancellationToken)).IsNull();
        await Assert.That(Enroll(producer, LeaderB, "orders", 1)).IsEqualTo(
            TransactionPartitionEnrollmentResult.EnrolledWithLease);
        await Assert.That(Enroll(producer, LeaderA, "orders", 2)).IsEqualTo(
            TransactionPartitionEnrollmentResult.Pending);
    }

    [Test]
    public async Task LeaseHolder_KeepsEnrollingAndResendsWithoutTakingTheLeaseAgain()
    {
        await using TransactionCompletionWaitTests.TestProducer test = await CreateProducerAsync();
        KafkaProducer<string, string> producer = test.Producer;

        await Assert.That(Enroll(producer, LeaderA, "orders", 0)).IsEqualTo(
            TransactionPartitionEnrollmentResult.EnrolledWithLease);
        // The same leader's adds do not collide with each other at the coordinator.
        await Assert.That(Enroll(producer, LeaderA, "orders", 1)).IsEqualTo(
            TransactionPartitionEnrollmentResult.EnrolledWithLease);
        await Assert.That(Enroll(producer, LeaderA, "orders", 0)).IsEqualTo(
            TransactionPartitionEnrollmentResult.Enrolled);

        producer.ReleaseImplicitEnrollmentLease(LeaderA);

        // An enrolled partition needs no lease, whichever leader sends it.
        await Assert.That(Enroll(producer, LeaderB, "orders", 0)).IsEqualTo(
            TransactionPartitionEnrollmentResult.Enrolled);
    }

    [Test]
    public async Task OtherLeader_SendsItsEnrolledPartitionsAndHoldsOnlyTheNewOnes()
    {
        await using TransactionCompletionWaitTests.TestProducer test = await CreateProducerAsync();
        KafkaProducer<string, string> producer = test.Producer;
        await Assert.That(Enroll(producer, LeaderB, "orders", 2)).IsEqualTo(
            TransactionPartitionEnrollmentResult.EnrolledWithLease);
        producer.ReleaseImplicitEnrollmentLease(LeaderB);
        await Assert.That(Enroll(producer, LeaderA, "orders", 0)).IsEqualTo(
            TransactionPartitionEnrollmentResult.EnrolledWithLease);

        ReadyBatch enrolled = TransactionCompletionWaitTests.CreateBatch("orders", 2);
        ReadyBatch fresh = TransactionCompletionWaitTests.CreateBatch("orders", 3);
        var pendingPartitions = new HashSet<TopicPartition>();
        TransactionPartitionEnrollmentResult result = producer.TryEnsurePartitionsInTransaction(
            [enrolled, fresh],
            2,
            static _ =>
            {
            },
            pendingPartitions,
            [],
            LeaderB);

        await Assert.That(result).IsEqualTo(TransactionPartitionEnrollmentResult.Pending);
        await Assert.That(pendingPartitions).IsEquivalentTo([fresh.TopicPartition]);
    }

    [Test]
    [Timeout(30_000)]
    public async Task EnrollmentReset_ClearsTheLeaseAndFailsHeldPasses(CancellationToken cancellationToken)
    {
        await using TransactionCompletionWaitTests.TestProducer test = await CreateProducerAsync();
        KafkaProducer<string, string> producer = test.Producer;
        await Assert.That(Enroll(producer, LeaderA, "orders", 0)).IsEqualTo(
            TransactionPartitionEnrollmentResult.EnrolledWithLease);
        var waiterNotified = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = producer.TryEnsurePartitionsInTransaction(
            [TransactionCompletionWaitTests.CreateBatch("orders", 1)],
            1,
            waiterNotified.SetResult,
            [],
            [],
            LeaderB);

        // The next transaction starts without a lease holder, even though leader A's request
        // of the ended transaction may still be unanswered.
        var waiters = (Action<Exception?>[])typeof(KafkaProducer<string, string>)
            .GetMethod("ResetPartitionEnrollmentState", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(producer, null)!;
        foreach (Action<Exception?> waiter in waiters)
        {
            waiter(new TransactionException("reset"));
        }

        await Assert.That(await waiterNotified.Task.WaitAsync(cancellationToken)).IsTypeOf<TransactionException>();
        await Assert.That(Enroll(producer, LeaderB, "orders", 1)).IsEqualTo(
            TransactionPartitionEnrollmentResult.EnrolledWithLease);
    }

    private static TransactionPartitionEnrollmentResult Enroll(
        KafkaProducer<string, string> producer,
        int brokerId,
        string topic,
        int partition)
    {
        return producer.TryEnsurePartitionsInTransaction(
            [TransactionCompletionWaitTests.CreateBatch(topic, partition)],
            1,
            static _ =>
            {
            },
            [],
            [],
            brokerId);
    }

    private static ValueTask<TransactionCompletionWaitTests.TestProducer> CreateProducerAsync()
    {
        return TransactionCompletionWaitTests.TestProducer.CreateAsync(static _ => ValueTask.FromResult(true));
    }
}
