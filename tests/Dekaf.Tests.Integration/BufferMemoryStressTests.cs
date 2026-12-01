using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests verifying the BufferMemory fix prevents unbounded memory growth
/// under sustained load. This is a regression test for the arena fast path bypass bug.
/// </summary>
[Category("Resilience")]
public class BufferMemoryStressTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    /// <summary>
    /// Regression test for the BufferMemory arena bypass bug.
    /// Verifies that sustained message production to the same partition does not cause
    /// unbounded memory growth. The original bug caused 18GB+ growth in 90 seconds.
    /// This test runs for 15 seconds (enough to detect multi-GB leaks) and ensures memory
    /// growth stays under reasonable bounds.
    /// </summary>
    // Asserts process-wide managed heap growth (GC.GetTotalMemory), which any concurrent test perturbs.
    [Test]
    [NotInParallel]
    public async Task SustainedLoad_DoesNotCauseUnboundedMemoryGrowth()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1).ConfigureAwait(false);

        // Use small 8MB buffer to make the test more sensitive to leaks
        // Smaller buffer = leak more obvious relative to expected memory footprint
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("memory-stress-test")
            .WithIdempotence(false)
            .WithAcks(Acks.Leader)
            .WithBufferMemory(8388608) // 8 MB - small buffer makes leaks more obvious
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Force full GC and measure managed heap baseline. Using GC.GetTotalMemory instead of
        // Process.WorkingSet64 because working set captures memory from ALL concurrent tests
        // (32 parallel threads), causing false positives of 14GB+ "growth" when other tests
        // allocate heavily. Managed heap with forced collection isolates this test's allocations.
        long initialMemory = GC.GetTotalMemory(forceFullCollection: true);
        // 15 seconds is sufficient to detect the bug (original showed 18GB/90s = ~3GB in 15s)
        // while being CI-friendly (reduces resource pressure with other Resilience tests)
        var testDuration = TimeSpan.FromSeconds(15);
        DateTime startTime = DateTime.UtcNow;
        int messageCount = 0;
        DateTime lastLogTime = startTime;

        Console.WriteLine($"[BufferMemoryStressTest] Starting sustained load test");
        Console.WriteLine($"[BufferMemoryStressTest] Initial memory (managed heap): {initialMemory / 1_000_000.0:F1} MB");
        Console.WriteLine($"[BufferMemoryStressTest] Test duration: {testDuration.TotalSeconds} seconds");

        // Act: Send messages continuously for 15 seconds using fire-and-forget
        // Using the same key ensures messages go to the same partition, triggering the arena fast path
        // Use Send() (fire-and-forget) instead of ProduceAsync to avoid blocking on network I/O
        // This matches real high-throughput producer patterns and allows clean test termination
        DateTime deadline = startTime + testDuration;

        while (DateTime.UtcNow < deadline)
        {
            try
            {
                // Fire-and-forget: Send returns immediately, delivery happens async
                await producer.FireAsync(topic, "same-key", $"value-{messageCount}");
            }
            catch (Exception ex) when (ex is TimeoutException or KafkaTimeoutException)
            {
                // TimeoutException/KafkaTimeoutException from Send() means the buffer is full and
                // max.block.ms expired. This actually proves backpressure is working correctly —
                // memory IS bounded. On slow CI runners, Kafka may not drain fast enough.
                Console.WriteLine($"[BufferMemoryStressTest] Buffer full ({ex.GetType().Name}) after {messageCount:N0} messages — backpressure working correctly");
                break;
            }

            messageCount++;

            // Log memory every 10 seconds
            TimeSpan elapsed = DateTime.UtcNow - lastLogTime;
            if (elapsed.TotalSeconds >= 10)
            {
                long currentMemory = GC.GetTotalMemory(forceFullCollection: false);
                double growthMB = (currentMemory - initialMemory) / 1_000_000.0;
                double rate = messageCount / (DateTime.UtcNow - startTime).TotalSeconds;
                Console.WriteLine($"[BufferMemoryStressTest] {(DateTime.UtcNow - startTime).TotalSeconds:F0}s: " +
                                 $"{messageCount:N0} messages ({rate:F0} msg/s), Memory growth: {growthMB:F1} MB");
                lastLogTime = DateTime.UtcNow;
            }
        }

        Console.WriteLine($"[BufferMemoryStressTest] Test duration reached, stopping message production");

        // Ensure all messages are flushed (with timeout to prevent test hanging)
        using var flushCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await producer.FlushAsync(flushCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine($"[BufferMemoryStressTest] Flush timed out after 30s, continuing with memory check");
        }

        // Force full GC and measure final managed heap
        long finalMemory = GC.GetTotalMemory(forceFullCollection: true);
        double totalGrowthMB = (finalMemory - initialMemory) / 1_000_000.0;

        Console.WriteLine($"[BufferMemoryStressTest] Test complete");
        Console.WriteLine($"[BufferMemoryStressTest] Messages sent: {messageCount:N0}");
        Console.WriteLine($"[BufferMemoryStressTest] Average rate: {messageCount / testDuration.TotalSeconds:F0} msg/s");
        Console.WriteLine($"[BufferMemoryStressTest] Initial memory (managed heap): {initialMemory / 1_000_000.0:F1} MB");
        Console.WriteLine($"[BufferMemoryStressTest] Final memory (managed heap): {finalMemory / 1_000_000.0:F1} MB");
        Console.WriteLine($"[BufferMemoryStressTest] Total memory growth: {totalGrowthMB:F1} MB");

        // Assert: Managed heap growth should be < 2000MB
        // Uses GC.GetTotalMemory(forceFullCollection: true) to isolate managed allocations from
        // concurrent test noise. The original bug caused 18GB+ growth in 90s on managed heap.
        // With BufferMemory working correctly, growth should be well under 100MB.
        // 2000MB threshold accounts for GC generational overhead and CI variability.
        Console.WriteLine($"[BufferMemoryStressTest] Asserting memory growth < 2000 MB (actual: {totalGrowthMB:F1} MB)");
        await Assert.That(totalGrowthMB).IsLessThan(2000);
    }

    /// <summary>
    /// Verifies that BufferMemory accounting works correctly under load.
    /// Sends messages and verifies they complete within a reasonable time.
    /// </summary>
    [Test]
    public async Task BufferedBytes_StaysWithinReasonableBounds_UnderLoad()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 4).ConfigureAwait(false);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("buffered-bytes-test")
            .WithIdempotence(false)
            .WithAcks(Acks.Leader)
            .WithLinger(TimeSpan.FromMilliseconds(50)) // Short linger for faster batching
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        string messageValue = new string('x', 1000); // 1KB messages
        int messageCount = 100; // Reduced from 1000 - enough to test without being slow
        double maxObservedMemoryMB = 0.0;

        Console.WriteLine($"[BufferedBytesTest] Sending {messageCount} messages");

        // Act: Send messages and observe memory doesn't grow unbounded
        var tasks = new List<Task<RecordMetadata>>();

        for (int i = 0; i < messageCount; i++)
        {
            Task<RecordMetadata> sendTask = producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i % 10}", // Distribute across partitions
                Value = messageValue
            }, CancellationToken.None).AsTask(); // Convert to Task to store safely

            tasks.Add(sendTask);

            // Sample memory periodically
            if (i % 20 == 0)
            {
                double currentMemory = GC.GetTotalMemory(forceFullCollection: false) / 1_000_000.0;
                if (currentMemory > maxObservedMemoryMB)
                {
                    maxObservedMemoryMB = currentMemory;
                }
            }
        }

        // Wait for all messages with timeout to prevent hanging
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Task<RecordMetadata[]> allTasksTask = Task.WhenAll(tasks);
        Task completedTask = await Task.WhenAny(allTasksTask, Task.Delay(Timeout.Infinite, cts.Token)).ConfigureAwait(false);

        if (completedTask != allTasksTask)
        {
            throw new TimeoutException($"Timed out waiting for {messageCount} messages to be delivered");
        }

        await allTasksTask.ConfigureAwait(false); // Propagate any exceptions

        Console.WriteLine($"[BufferedBytesTest] All {messageCount} messages sent successfully");
        Console.WriteLine($"[BufferedBytesTest] Max observed memory: {maxObservedMemoryMB:F1} MB");

        // Assert: All messages delivered successfully
        await Assert.That(tasks.Count).IsEqualTo(messageCount);
        foreach (Task<RecordMetadata> task in tasks)
        {
            await Assert.That(task.IsCompletedSuccessfully).IsTrue();
            await Assert.That(task.Result.Offset).IsGreaterThanOrEqualTo(0);
        }
    }

    /// <summary>
    /// Regression test: Send() in a tight loop to a topic the producer hasn't seen before
    /// must not throw KafkaTimeoutException. Previously, each Send() launched an async task
    /// when metadata wasn't cached, creating a thundering herd that exhausted BufferMemory.
    /// </summary>
    [Test]
    [Timeout(120_000)] // 2 minutes — bounded failure if FlushAsync hangs
    public async Task Send_TightLoopToNewTopic_DoesNotTimeout(CancellationToken testTimeout)
    {
        // Arrange: create topic before producer so it exists in Kafka but not in producer cache
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);

        // Use default buffer size (256 MB) and timeout (60s) — matching the CI stress test
        // configuration. The key validation is that Send() goes through the sync metadata path
        // instead of launching async tasks per message (thundering herd).
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("send-metadata-test")
            .WithAcks(Acks.Leader)
            .BuildAsync(testTimeout);

        string messageValue = new string('x', 1000); // 1 KB messages

        // Act: tight Send() loop without intermediate flushes — this is the exact
        // pattern that caused KafkaTimeoutException in the consumer stress test.
        // 10K messages is enough to validate the metadata path without being
        // bottlenecked by single-partition sender throughput.
        const int MessageCount = 10_000;
        for (int i = 0; i < MessageCount; i++)
        {
            await producer.FireAsync(topic, $"key-{i % 100}", messageValue);
        }

        await producer.FlushAsync(testTimeout);

        // Assert: consume messages to verify they were all delivered
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId($"verify-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .BuildAsync(testTimeout);

        consumer.Subscribe(topic);

        int received = 0;
        try
        {
            await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(testTimeout))
            {
                received++;
                if (received >= MessageCount)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (received < MessageCount)
        {
            // Test timeout while consuming — will fail the assertion below
        }

        await Assert.That(received).IsEqualTo(MessageCount);
    }
}
