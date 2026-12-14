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
        (int Partition, long PreviousOffset, int PreviousKey, long Offset, int Key)? violation = null;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));

        await foreach (ConsumeResult<string, string> record in consumer.ConsumeAsync(cts.Token))
        {
            int key = int.Parse(record.Key!, CultureInfo.InvariantCulture);
            if (lastKeyByPartition.TryGetValue(record.Partition, out (long Offset, int Key) last) && key <= last.Key && violation is null)
            {
                violation = (record.Partition, last.Offset, last.Key, record.Offset, key);
            }

            lastKeyByPartition[record.Partition] = (record.Offset, key);
            seen.Add(key);
            if (++consumed >= storedRecords)
            {
                break;
            }
        }

        // Read the broker-side diagnostics after the consume loop, so they cannot spend its read budget.
        string? violationReport = null;
        if (violation is { } v)
        {
            violationReport = $"Partition {v.Partition}, Dekaf offset/key {v.PreviousOffset}/{v.PreviousKey} then {v.Offset}/{v.Key}. "
                + await ReadStoredPairAsync(topic, v.Partition, v.PreviousOffset, v.Offset)
                + " " + await ReadStoredBatchHeadersAsync(topic, v.Partition, v.PreviousOffset, v.Offset);
        }

        await Assert.That(consumed).IsEqualTo(storedRecords)
            .Because(violationReport ?? "every stored record is consumed");
        await Assert.That(seen.Count).IsEqualTo(messageCount);
        await Assert.That(violationReport).IsNull()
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

    /// <summary>
    /// Dumps the broker's stored batch headers (producer ID, epoch, base sequence, record count)
    /// for the batches holding <paramref name="previous"/> and <paramref name="current"/>. A late
    /// base sequence under one epoch means the producer sequenced the older records late; an epoch
    /// change means a sequence restart overtook them; in-order headers point at the consumer.
    /// </summary>
    private async Task<string> ReadStoredBatchHeadersAsync(string topic, int partition, long previous, long current)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            string partitionDirectory = $"{topic}-{partition.ToString(CultureInfo.InvariantCulture)}";
            // The data directory differs between broker images and container configurations.
            string script = "for root in /tmp/kafka-logs /var/lib/kafka/data /tmp/kraft-combined-logs; do "
                + $"if [ -d \"$root/{partitionDirectory}\" ]; then "
                + $"files=$(ls \"$root/{partitionDirectory}\"/*.log | paste -sd, -); "
                + "exec /opt/kafka/bin/kafka-dump-log.sh --files \"$files\"; fi; done; "
                + "echo 'partition directory not found' >&2; exit 2";
            ExecResult result = await KafkaContainer.ContainerInstance!.ExecAsync(["sh", "-c", script], timeout.Token);

            var batches = new List<string>();
            foreach (string line in result.Stdout.Split('\n'))
            {
                if (TryReadBatchRange(line, out long baseOffset, out long lastOffset)
                    && ((baseOffset <= previous && previous <= lastOffset) || (baseOffset <= current && current <= lastOffset)))
                {
                    batches.Add(TrimBatchHeader(line));
                }
            }

            return batches.Count > 0
                ? $"Stored batch headers: {string.Join(" | ", batches)}."
                : $"Batch header dump found no batch for those offsets (exit code {result.ExitCode}). {result.Stderr}";
        }
        catch (Exception ex)
        {
            return $"Batch header dump failed with {ex.Message}";
        }
    }

    private static bool TryReadBatchRange(string line, out long baseOffset, out long lastOffset)
    {
        baseOffset = 0;
        lastOffset = 0;
        return line.StartsWith("baseOffset: ", StringComparison.Ordinal)
            && TryReadField(line, "baseOffset: ", out baseOffset)
            && TryReadField(line, "lastOffset: ", out lastOffset);
    }

    private static bool TryReadField(string line, string name, out long value)
    {
        value = 0;
        int start = line.IndexOf(name, StringComparison.Ordinal);
        if (start < 0)
        {
            return false;
        }

        start += name.Length;
        int end = line.IndexOf(' ', start);
        return long.TryParse(
            end < 0 ? line.AsSpan(start) : line.AsSpan(start, end - start),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out value);
    }

    // Keeps the fields that place a batch in the producer's sequence; drops CRC, size and position.
    private static string TrimBatchHeader(string line)
    {
        int end = line.IndexOf(" partitionLeaderEpoch:", StringComparison.Ordinal);
        return end < 0 ? line.Trim() : line[..end];
    }
}
