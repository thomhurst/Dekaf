using Dekaf.Internal;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests verifying that <see cref="Dekaf.Internal.DekafMemoryBudget"/> rebalances
/// live producer instances when additional producers are built and disposed.
/// </summary>
[Category("Producer")]
public class MemoryBudgetTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    private const ulong ProducerFloorBytes = 32UL * 1024 * 1024;

    // The budget is process-wide: every auto-tuned producer another test builds or disposes
    // while this runs changes producer1's share, so the "shrinks on second build, grows back
    // on dispose" arithmetic only holds when nothing else runs concurrently (the Producer
    // category runs up to 16 tests in parallel). A keyed constraint only serializes tests
    // that share the key.
    [Test]
    [NotInParallel]
    public async Task Producer_AutoTuned_RebalancesOnSecondBuild()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);

        // Pin the budget so rebalance is deterministic. BufferMemory = share / 6 (overhead
        // divisor), so 512 MiB gives about 85 MiB for one producer, 42 MiB for two. Both are above
        // the 32 MiB producer floor so the "rebalanced < initial" assertion is meaningful.
        DekafMemoryBudget.SetBudget(512UL * 1024 * 1024);
        try
        {
            // Build first auto-tuned producer (no explicit BufferMemory).
            await using var producer1 = (KafkaProducer<string, string>)await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithClientId("budget-test-1")
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();

            ulong initialLimit = producer1.RecordAccumulator.MaxBufferMemory;
            Console.WriteLine($"[MemoryBudgetTests] producer1 initial limit: {initialLimit / (1024 * 1024)} MiB");

            // Build a second auto-tuned producer - this should trigger rebalance.
            var producer2 = (KafkaProducer<string, string>)await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithClientId("budget-test-2")
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();

            try
            {
                ulong rebalancedLimit1 = producer1.RecordAccumulator.MaxBufferMemory;
                ulong limit2 = producer2.RecordAccumulator.MaxBufferMemory;
                Console.WriteLine($"[MemoryBudgetTests] after 2nd build - p1: {rebalancedLimit1 / (1024 * 1024)} MiB, p2: {limit2 / (1024 * 1024)} MiB");

                // producer1's limit should have shrunk (unless it was already at the floor).
                if (initialLimit > ProducerFloorBytes)
                {
                    await Assert.That(rebalancedLimit1).IsLessThan(initialLimit);
                }

                // Both producers should receive the same per-instance share, respecting the floor.
                await Assert.That(rebalancedLimit1).IsEqualTo(limit2);
                await Assert.That(rebalancedLimit1).IsGreaterThanOrEqualTo(ProducerFloorBytes);

                // Verify both producers still function end-to-end.
                RecordMetadata result1 = await producer1.ProduceAsync(topic, "k1", "v1");
                RecordMetadata result2 = await producer2.ProduceAsync(topic, "k2", "v2");
                await Assert.That(result1.Offset).IsGreaterThanOrEqualTo(0);
                await Assert.That(result2.Offset).IsGreaterThanOrEqualTo(0);
            }
            finally
            {
                await producer2.DisposeAsync();
            }

            // After disposing producer2, producer1 should grow back to (roughly) the initial limit.
            await WaitForConditionAsync(
                () => producer1.RecordAccumulator.MaxBufferMemory >= initialLimit,
                TimeSpan.FromSeconds(5));

            ulong finalLimit = producer1.RecordAccumulator.MaxBufferMemory;
            Console.WriteLine($"[MemoryBudgetTests] producer1 final limit: {finalLimit / (1024 * 1024)} MiB");
            await Assert.That(finalLimit).IsGreaterThanOrEqualTo(initialLimit);
        }
        finally
        {
            DekafMemoryBudget.ResetForTesting();
        }
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConcurrentProducers_RebalanceAfterBuildAndDisposal(bool useClientBudget)
    {
        const ulong budget = 1200UL * 1024 * 1024;
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        DekafMemoryBudget.ResetForTesting();
        DekafMemoryBudget.SetBudget(budget);
        await using KafkaClient? client = useClientBudget
            ? Kafka.Connect(KafkaContainer.BootstrapServers, builder => builder.WithMemoryBudget(budget))
            : null;

        async Task<KafkaProducer<string, string>> BuildProducerAsync(int index)
        {
            ProducerBuilder<string, string> builder = client is null
                ? Kafka.CreateProducer<string, string>().WithBootstrapServers(KafkaContainer.BootstrapServers)
                : client.CreateProducer<string, string>();
            return (KafkaProducer<string, string>)await builder
                .WithClientId($"concurrent-budget-{index}")
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();
        }

        var buildStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builds = new Task<KafkaProducer<string, string>>[3];
        for (int i = 0; i < builds.Length; i++)
        {
            int index = i + 1;
            builds[i] = Task.Run(async () =>
            {
                await buildStart.Task;
                return await BuildProducerAsync(index);
            });
        }

        buildStart.SetResult();
        try
        {
            KafkaProducer<string, string>[] producers = await Task.WhenAll(builds);
            ulong sharedLimit = budget / 3 / DekafMemoryBudget.ProducerOverheadDivisor;
            foreach (KafkaProducer<string, string> producer in producers)
            {
                await WaitForConditionAsync(
                    () => producer.RecordAccumulator.MaxBufferMemory == sharedLimit,
                    TimeSpan.FromSeconds(5));
                await Assert.That(producer.RecordAccumulator.MaxBufferMemory).IsEqualTo(sharedLimit);
                RecordMetadata result = await producer.ProduceAsync(topic, "shared", "value");
                await Assert.That(result.Offset).IsGreaterThanOrEqualTo(0);
            }

            var disposeStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var disposals = new Task[2];
            for (int i = 0; i < disposals.Length; i++)
            {
                KafkaProducer<string, string> producer = producers[i + 1];
                disposals[i] = Task.Run(async () =>
                {
                    await disposeStart.Task;
                    await producer.DisposeAsync();
                });
            }

            disposeStart.SetResult();
            await Task.WhenAll(disposals);

            await WaitForConditionAsync(
                () => producers[0].RecordAccumulator.MaxBufferMemory == budget / DekafMemoryBudget.ProducerOverheadDivisor,
                TimeSpan.FromSeconds(5));
            await Assert.That(producers[0].RecordAccumulator.MaxBufferMemory)
                .IsEqualTo(budget / DekafMemoryBudget.ProducerOverheadDivisor);
            RecordMetadata finalResult = await producers[0].ProduceAsync(topic, "survivor", "value");
            await Assert.That(finalResult.Offset).IsGreaterThanOrEqualTo(0);
        }
        finally
        {
            foreach (Task<KafkaProducer<string, string>> build in builds)
            {
                if (build.IsCompletedSuccessfully)
                {
                    await (await build).DisposeAsync();
                }
            }

            DekafMemoryBudget.ResetForTesting();
        }
    }
}
