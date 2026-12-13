using System.Globalization;
using Dekaf.Consumer;
using Dekaf.Producer;
using DotNet.Testcontainers.Containers;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Drives sustained production through a broker whose governed window is bounded by the wire
/// ceiling (#5065): connections * (MaxInFlightRequestsPerConnection + 2) requests.
/// </summary>
[Category("Producer")]
public sealed class ProducerWindowCeilingIntegrationTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    private const int ValueBytes = 16 * 1024;
    private const long RequestBytes = 1024 * 1024;
    private const int IdempotentMaxInFlight = 5;

    [Test]
    [Arguments(1)]
    [Arguments(3)]
    public async Task SustainedLoadBeyondWireCeiling_DeliversEveryRecordInOrder(int connections)
    {
        int partitionCount = connections * 2;
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: partitionCount, keepOldRecords: true);
        long wireCeiling = connections * (IdempotentMaxInFlight + 2) * RequestBytes;

        // Several times the ceiling, so admission has to wait for acknowledgements to free window space.
        int messageCount = (int)(wireCeiling * 4 / ValueBytes);
        string padding = new('x', ValueBytes);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId($"test-window-ceiling-{connections}")
            .WithAcks(Acks.All)
            .WithConnectionsPerBroker(connections)
            .WithoutAdaptiveConnections()
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < messageCount; i++)
        {
            await producer.FireAsync(topic, i.ToString(CultureInfo.InvariantCulture), padding);
        }

        await producer.FlushWithTimeoutAsync(timeoutSeconds: 120);

        RecordAccumulator accumulator = ((KafkaProducer<string, string>)producer).RecordAccumulator;
        var budgets = accumulator.BrokerUnackedBudgets.Select(pair => pair.Value).ToList();
        await Assert.That(budgets).IsNotEmpty();
        foreach (BrokerUnackedByteBudget budget in budgets)
        {
            await Assert.That(budget.WindowCapBytes).IsEqualTo(wireCeiling)
                .Because("an uncompressed idempotent producer caps its governed window at the wire ceiling");
            await Assert.That(budget.BudgetBytes).IsLessThanOrEqualTo(wireCeiling);
            await Assert.That(budget.AccountingUnderflowCount).IsEqualTo(0L);
        }

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        TopicPartition[] partitions = Enumerable.Range(0, partitionCount)
            .Select(p => new TopicPartition(topic, p))
            .ToArray();
        consumer.Assign(partitions);

        // Read through every partition's end offset, so a duplicate written after the last expected
        // record is counted instead of ending the read early.
        long storedRecords = 0;
        foreach (TopicPartition partition in partitions)
        {
            WatermarkOffsets offsets = await consumer.QueryWatermarkOffsetsAsync(partition);
            storedRecords += offsets.High - offsets.Low;
        }

        await Assert.That(storedRecords).IsEqualTo((long)messageCount)
            .Because("idempotent production writes each record exactly once");

        var lastKeyByPartition = new Dictionary<int, (long Offset, int Key)>();
        var seen = new HashSet<int>();
        long consumed = 0;
        string? violation = null;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));

        await foreach (ConsumeResult<string, string> record in consumer.ConsumeAsync(cts.Token))
        {
            int key = int.Parse(record.Key!, CultureInfo.InvariantCulture);
            if (lastKeyByPartition.TryGetValue(record.Partition, out (long Offset, int Key) last) && key <= last.Key && violation is null)
            {
                violation = $"Partition {record.Partition}, Dekaf offset/key {last.Offset}/{last.Key} then {record.Offset}/{key}. "
                    + await ReadStoredPairAsync(topic, record.Partition, last.Offset, record.Offset);
            }

            lastKeyByPartition[record.Partition] = (record.Offset, key);
            seen.Add(key);
            if (++consumed >= storedRecords)
            {
                break;
            }
        }

        await Assert.That(consumed).IsEqualTo(storedRecords);
        await Assert.That(seen.Count).IsEqualTo(messageCount);
        await Assert.That(violation).IsNull()
            .Because("idempotent production keeps per-partition order and writes no duplicates");
    }

    private async Task<string> ReadStoredPairAsync(string topic, int partition, long previous, long current)
    {
        // Confluent.Kafka binds librdkafka through reflection, which fails under NativeAOT.
        // Use the broker image's Java client on the internal Testcontainers listener.
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            long count = Math.Abs(current - previous) + 1;
            ExecResult result = await KafkaContainer.ContainerInstance!.ExecAsync(
                [
                    "/opt/kafka/bin/kafka-console-consumer.sh",
                    "--bootstrap-server", "localhost:9093",
                    "--topic", topic,
                    "--partition", partition.ToString(CultureInfo.InvariantCulture),
                    "--offset", Math.Min(previous, current).ToString(CultureInfo.InvariantCulture),
                    "--max-messages", count.ToString(CultureInfo.InvariantCulture),
                    "--timeout-ms", "10000",
                    "--property", "print.offset=true",
                    "--property", "print.key=true",
                    "--property", "print.value=false"
                ], timeout.Token);

            // Kafka 4.0 requires --property. Newer versions print a warning on stdout.
            string[] rows = result.Stdout.Split('\n')
                .Where(line => line.StartsWith("Offset:", StringComparison.Ordinal))
                .ToArray();
            return result.ExitCode == 0 && rows.Length == count
                ? $"Kafka console consumer in log order (offset/key) {rows[0]} then {rows[^1]}."
                : $"Independent read returned {rows.Length} records with exit code {result.ExitCode}. {result.Stderr}";
        }
        catch (Exception ex)
        {
            return $"Independent read failed with {ex.Message}";
        }
    }
}
