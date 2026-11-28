using Dekaf.StressTests.Metrics;
using Dekaf.StressTests.Reporting;
using ConfluentKafka = Confluent.Kafka;

namespace Dekaf.StressTests.Scenarios;

internal sealed class ConfluentConsumerStressTest : IStressTestScenario
{
    public string Name => "consumer";
    public string Client => "Confluent";

    public async Task<StressTestResult> RunAsync(StressTestOptions options, CancellationToken cancellationToken)
    {
        var consumerConfig = new ConfluentKafka.ConsumerConfig
        {
            BootstrapServers = options.BootstrapServers,
            ClientId = "stress-consumer-confluent",
            GroupId = $"stress-group-confluent-{Guid.NewGuid():N}",
            AutoOffsetReset = ConfluentKafka.AutoOffsetReset.Earliest,
            // Both clients run their auto-commit defaults: identical 5s commit cadence and
            // wire traffic. Staging semantics deliberately differ — librdkafka stages
            // offsets at delivery (at-most-once) while Dekaf stages proven offsets per
            // fetch (at-least-once, PR #2097) at ~equal per-message cost. Do NOT "match"
            // them by forcing Dekaf to OffsetStoreTiming.OnDelivery: Dekaf's eager staging
            // does per-message dictionary writes that librdkafka's internal store doesn't,
            // which would burden Dekaf with work Confluent isn't doing.
            EnableAutoCommit = true,
            // Match Dekaf's ForHighThroughput() consumer preset so both clients fetch and prefetch
            // with the same bounds. Otherwise Confluent runs on librdkafka's smaller defaults and
            // the "consumer" throughput comparison measures the config gap, not the client — the
            // producer scenarios already match buffers this way. See ConfluentStressTestHelpers.
            FetchMinBytes = ConfluentStressTestHelpers.FetchMinBytes,
            FetchWaitMaxMs = ConfluentStressTestHelpers.FetchMaxWaitMs,
            MaxPartitionFetchBytes = ConfluentStressTestHelpers.MaxPartitionFetchBytes,
            FetchMaxBytes = ConfluentStressTestHelpers.FetchMaxBytes,
            QueuedMaxMessagesKbytes = ConfluentStressTestHelpers.QueuedMaxMessagesKbytes,
            QueuedMinMessages = ConfluentStressTestHelpers.QueuedMinMessages
        };

        // The topic is pre-seeded by Program.SeedConsumerTopicAsync. The consumer re-reads
        // that fixed data set in a loop (seek to beginning when all partitions are drained).
        // A live feeder would compete with the consumer for CPU and cap throughput at the
        // feeder's rate, measuring the feeder instead of the consumer.
        using ConfluentKafka.IConsumer<string, string> consumer = new ConfluentKafka.ConsumerBuilder<string, string>(consumerConfig).Build();
        consumer.Subscribe(options.Topic);

        ConfluentKafka.TopicPartition[] partitions = Enumerable.Range(0, options.Partitions)
            .Select(p => new ConfluentKafka.TopicPartition(options.Topic, p))
            .ToArray();

        long[] endOffsets = ConfluentStressTestHelpers.QueryEndOffsets(consumer, options.Topic, options.Partitions, TimeSpan.FromSeconds(30));

        var replay = new PartitionReplayTracker(endOffsets);

        Console.WriteLine($"  Consuming pre-seeded topic in a loop ({endOffsets.Sum():N0} messages per pass)");

        return await StressTestHelpers.RunConsumerAsync(options, this,
            (throughput, token) =>
            {
                var progress = new PeriodicProgressReporter(throughput);
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        ConfluentKafka.ConsumeResult<string, string> result = consumer.Consume(TimeSpan.FromMilliseconds(100));
                        if (result is null)
                        {
                            continue;
                        }

                        throughput.RecordMessage(result.Message.Value?.Length ?? 0);
                        progress.RecordMessage();

                        if (replay.RecordConsumed(result.Partition.Value, result.Offset.Value))
                        {
                            foreach (ConfluentKafka.TopicPartition tp in partitions)
                            {
                                consumer.Seek(new ConfluentKafka.TopicPartitionOffset(tp, ConfluentKafka.Offset.Beginning));
                            }
                        }
                    }
                    catch (ConfluentKafka.ConsumeException ex)
                    {
                        throughput.RecordError(ex, "Confluent consume loop");
                    }
                }

                return Task.CompletedTask;
            }, connectionsPerBroker: 1, cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}
