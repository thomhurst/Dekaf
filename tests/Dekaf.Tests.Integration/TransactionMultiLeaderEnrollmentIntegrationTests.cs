using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Protocol.Messages;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Every transaction writes to partitions led by all three brokers. Under transaction version 2
/// each leader enrolls its partitions with the coordinator, and the producer lets one leader at a
/// time send new partitions so the adds do not collide (#5075). Holding and releasing those
/// partitions must not lose, duplicate or leak records: read_committed sees every committed record
/// once and no aborted record.
/// </summary>
[Category("Transaction")]
[NotInParallel("RackAwareKafkaContainer")]
[ClassDataSource<RackAwareKafkaContainer>(Shared = SharedType.PerTestSession)]
public sealed class TransactionMultiLeaderEnrollmentIntegrationTests(RackAwareKafkaContainer kafka)
{
    private const int PartitionCount = 6;
    private const int Transactions = 12;
    private const int RecordsPerTransaction = 100;
    private const string EndMarkerKey = "end";

    [Test]
    [Timeout(180_000)]
    public async Task BackToBackTransactionsAcrossThreeLeaders_DeliverExactlyTheCommittedRecords(
        CancellationToken cancellationToken)
    {
        string topic = await kafka.CreateDistributedReplicatedTopicAsync(PartitionCount).ConfigureAwait(false);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithTransactionalId($"multi-leader-enrollment-{Guid.NewGuid():N}")
            .WithAcks(Acks.All)
            .WithBatchSize(1024 * 1024)
            .WithLinger(TimeSpan.FromMilliseconds(5))
            .WithRequestTimeout(TimeSpan.FromSeconds(5))
            .WithDeliveryTimeout(TimeSpan.FromSeconds(60))
            .BuildAsync(cancellationToken)
            .ConfigureAwait(false);
        await producer.InitTransactionsAsync(cancellationToken).ConfigureAwait(false);

        string payload = new string('x', 1000);
        var committedKeys = new HashSet<string>();
        var abortedKeys = new HashSet<string>();
        var deliveries = new ValueTask<RecordMetadata>[RecordsPerTransaction];
        for (int transaction = 0; transaction < Transactions; transaction++)
        {
            bool commit = transaction % 4 != 3;
            await using ITransaction<string, string> txn = producer.BeginTransaction();
            for (int record = 0; record < RecordsPerTransaction; record++)
            {
                string key = $"{(commit ? "committed" : "aborted")}-{transaction}-{record}";
                (commit ? committedKeys : abortedKeys).Add(key);
                deliveries[record] = txn.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Partition = record % PartitionCount,
                    Key = key,
                    Value = payload
                }, cancellationToken);
            }

            foreach (ValueTask<RecordMetadata> delivery in deliveries)
            {
                await delivery.ConfigureAwait(false);
            }

            if (commit)
            {
                await txn.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await txn.AbortAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        // The last transaction is aborted. A committed end marker on every partition gives the read a
        // known end point after it, so a leaked or duplicated record cannot sit unread past the count.
        await using (ITransaction<string, string> endTxn = producer.BeginTransaction())
        {
            for (int partition = 0; partition < PartitionCount; partition++)
            {
                await endTxn.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Partition = partition,
                    Key = EndMarkerKey,
                    Value = EndMarkerKey
                }, cancellationToken).ConfigureAwait(false);
            }

            await endTxn.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        (List<string> consumed, int endMarkers) = await ConsumeCommittedAsync(topic, cancellationToken)
            .ConfigureAwait(false);

        await Assert.That(endMarkers).IsEqualTo(PartitionCount);
        await Assert.That(consumed).Count().IsEqualTo(committedKeys.Count);
        await Assert.That(consumed.Distinct().Count()).IsEqualTo(committedKeys.Count);
        await Assert.That(consumed.Count(abortedKeys.Contains)).IsEqualTo(0);
        await Assert.That(consumed.All(committedKeys.Contains)).IsTrue();
    }

    /// <summary>Reads every partition up to its end marker.</summary>
    private async Task<(List<string> Keys, int EndMarkers)> ConsumeCommittedAsync(
        string topic,
        CancellationToken cancellationToken)
    {
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithGroupId($"multi-leader-enrollment-reader-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .BuildAsync(cancellationToken)
            .ConfigureAwait(false);
        consumer.Subscribe(topic);

        var keys = new List<string>();
        int endMarkers = 0;
        using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        readTimeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            await foreach (ConsumeResult<string, string> record in consumer.ConsumeAsync(readTimeout.Token).ConfigureAwait(false))
            {
                if (record.Key == EndMarkerKey)
                {
                    if (++endMarkers == PartitionCount)
                    {
                        break;
                    }

                    continue;
                }

                keys.Add(record.Key!);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Return what was read; the assertions report the shortfall.
        }

        return (keys, endMarkers);
    }
}
