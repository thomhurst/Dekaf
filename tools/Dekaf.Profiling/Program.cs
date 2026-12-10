using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Producer;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using Testcontainers.Kafka;
using DekafLib = Dekaf;

namespace Dekaf.Profiling;

/// <summary>
/// Dedicated profiling app for Dekaf producers and consumers against real Kafka.
///
/// Usage:
///   dotnet run -c Release -- [scenario] [duration_seconds] [message_size] [batch_size] [connections_per_broker]
///
/// Scenarios:
///   producer-fire-forget  - Fire-and-forget producer (no acks waiting)
///   producer-acked        - Producer with acks (awaits each message)
///   producer-batch        - Batch producer (fires batch, awaits all)
///   producer-fnf-3conn-gc - #1369 GC outlier repro: non-idempotent FireAsync vs idempotent twin
///   consumer              - Consumer consuming messages
///   consumer-idle         - Consumer idle CPU and allocation measurement
///   process-idle          - No-consumer process CPU and allocation control
///   roundtrip             - End-to-end produce then consume
///   all                   - Run all scenarios sequentially
///
/// Environment Variables:
///   KAFKA_BOOTSTRAP_SERVERS - Use external Kafka instead of Testcontainers
///   KAFKA_TOPIC_REPLICATION_FACTOR - Replication factor for created topics
///
/// Examples:
///   dotnet run -c Release -- producer-fire-forget 30 1000 1000
///   dotnet run -c Release -- producer-fnf-3conn-gc 120 1000 1048576 3
///   dotnet run -c Release -- all 15
///
/// Profiling:
///   dotnet-trace collect --profile dotnet-sampled-thread-time -- \
///     ./bin/Release/net11.0/Dekaf.Profiling producer-fire-forget 30
///
///   dotnet-counters monitor -p [PID] --counters System.Runtime
/// </summary>
public static class Program
{
    private const string Topic = "profiling-topic";
    private const string ProducerFnf3ConnGcScenario = "producer-fnf-3conn-gc";
    private const int ProducerFnf3ConnGcPartitions = 6;
    private const ulong ProducerBufferMemoryBytes = 512UL * 1024 * 1024;
    private static readonly byte[] s_kafkaRunWrapperScript = Encoding.UTF8.GetBytes(
        "#!/bin/bash\n" +
        ". /etc/kafka/docker/bash-config\n" +
        "export KAFKA_ADVERTISED_LISTENERS=$(echo \"$KAFKA_ADVERTISED_LISTENERS\" | sed 's/,$//')\n" +
        ". /etc/kafka/docker/configureDefaults\n" +
        ". /etc/kafka/docker/configure\n" +
        ". /etc/kafka/docker/launch\n");

    /// <summary>
    /// Pre-allocated keys to eliminate string interpolation allocations in hot paths.
    /// Using 10,000 keys provides good distribution without excessive memory usage.
    /// </summary>
    private static readonly string[] s_preAllocatedKeys = CreatePreAllocatedKeys(10_000);

    private static string[] CreatePreAllocatedKeys(int count)
    {
        string[] keys = new string[count];
        for (int i = 0; i < count; i++)
        {
            keys[i] = $"key-{i}";
        }

        return keys;
    }

    /// <summary>
    /// Gets a pre-allocated key using modulo indexing for zero-allocation key selection.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string GetKey(long index)
    {
        return s_preAllocatedKeys[index % s_preAllocatedKeys.Length];
    }

    public static async Task<int> Main(string[] args)
    {
        string scenario = args.Length > 0 ? args[0].ToLowerInvariant() : "all";
        int durationSeconds = args.Length > 1 ? int.Parse(args[1]) : 15;
        int messageSize = args.Length > 2 ? int.Parse(args[2]) : 1000;
        int defaultBatchSize = scenario == ProducerFnf3ConnGcScenario ? 1_048_576 : 100;
        int batchSize = args.Length > 3 ? int.Parse(args[3]) : defaultBatchSize;
        int defaultConnectionsPerBroker = scenario == ProducerFnf3ConnGcScenario ? 3 : 1;
        int connectionsPerBroker = args.Length > 4 ? int.Parse(args[4]) : defaultConnectionsPerBroker;

        Console.WriteLine("Dekaf Profiling App (Real Kafka)");
        Console.WriteLine($"PID: {Environment.ProcessId}");
        Console.WriteLine($"Scenario: {scenario}");
        Console.WriteLine($"Duration: {durationSeconds}s");
        Console.WriteLine($"Message Size: {messageSize} bytes");
        Console.WriteLine($"Batch Size: {batchSize}");
        Console.WriteLine($"Connections Per Broker: {connectionsPerBroker}");
        Console.WriteLine(new string('-', 50));

        // Start Kafka
        await using KafkaEnvironment kafka = await StartKafkaAsync();
        Console.WriteLine($"Kafka ready at: {kafka.BootstrapServers}");

        // Create topic
        int topicPartitions = scenario == ProducerFnf3ConnGcScenario ? ProducerFnf3ConnGcPartitions : 3;
        await kafka.CreateTopicAsync(Topic, topicPartitions).ConfigureAwait(false);

        // Give time to attach profiler
        Console.WriteLine("\nStarting in 2 seconds (attach profiler now)...");
        PrintProfilerAttachHints();
        await Task.Delay(2000).ConfigureAwait(false);

        string[] scenarios = scenario switch
        {
            "all" => new[] { "producer-fire-forget", "producer-acked", "producer-batch", "consumer", "roundtrip" },
            _ => new[] { scenario }
        };

        foreach (string s in scenarios)
        {
            Console.WriteLine($"\n=== Running: {s} ===");

            switch (s)
            {
                case "producer-fire-forget":
                    await RunProducerFireAndForgetAsync(kafka.BootstrapServers, durationSeconds, messageSize, batchSize, connectionsPerBroker).ConfigureAwait(false);
                    break;
                case "producer-acked":
                    await RunProducerAckedAsync(kafka.BootstrapServers, durationSeconds, messageSize, connectionsPerBroker).ConfigureAwait(false);
                    break;
                case "producer-batch":
                    await RunProducerBatchAsync(kafka.BootstrapServers, durationSeconds, messageSize, batchSize, connectionsPerBroker).ConfigureAwait(false);
                    break;
                case ProducerFnf3ConnGcScenario:
                    await RunProducerFnf3ConnGcAsync(kafka.BootstrapServers, durationSeconds, messageSize, batchSize, connectionsPerBroker).ConfigureAwait(false);
                    break;
                case "consumer":
                    await RunConsumerAsync(kafka.BootstrapServers, durationSeconds, messageSize, batchSize).ConfigureAwait(false);
                    break;
                case "consumer-idle":
                    await RunIdleConsumerAsync(kafka.BootstrapServers, durationSeconds).ConfigureAwait(false);
                    break;
                case "process-idle":
                    await RunIdleControlAsync(durationSeconds).ConfigureAwait(false);
                    break;
                case "roundtrip":
                    await RunRoundtripAsync(kafka, durationSeconds, messageSize, batchSize).ConfigureAwait(false);
                    break;
                default:
                    Console.WriteLine($"Unknown scenario: {s}");
                    PrintUsage();
                    return 1;
            }

            // Force GC between scenarios
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        Console.WriteLine("\nProfiling complete.");
        return 0;
    }

    private static async Task RunProducerFireAndForgetAsync(
        string bootstrapServers,
        int durationSeconds,
        int messageSize,
        int batchSize,
        int connectionsPerBroker)
    {
        string messageValue = new string('x', messageSize);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(bootstrapServers)
            .WithClientId("profiling-producer")
            .WithIdempotence(false)
            .WithAcks(Acks.Leader)
            .WithLinger(TimeSpan.FromMilliseconds(5))
            .WithBatchSize(16384)
            .WithBufferMemory(ProducerBufferMemoryBytes)
            .WithConnectionsPerBroker(connectionsPerBroker)
            .BuildAsync()
            .ConfigureAwait(false);

        // Warmup
        await producer.ProduceAsync(Topic, "warmup", "warmup").ConfigureAwait(false);
        for (int i = 0; i < 99; i++)
        {
            await producer.FireAsync(Topic, "warmup", "warmup").ConfigureAwait(false);
        }

        await producer.FlushAsync().ConfigureAwait(false);

        // Force GC and capture baseline
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(durationSeconds));
        var sw = Stopwatch.StartNew();
        long count = 0L;
        var gcStats = new GcStats();

        while (!cts.Token.IsCancellationRequested)
        {
            for (int i = 0; i < batchSize && !cts.Token.IsCancellationRequested; i++)
            {
                // Use pre-allocated key to avoid string interpolation allocation
                await producer.FireAsync(Topic, GetKey(count), messageValue).ConfigureAwait(false);
                count++;
            }
        }

        // Flush remaining
        await producer.FlushAsync().ConfigureAwait(false);

        sw.Stop();
        gcStats.Capture();

        PrintResults("Messages sent", count, sw.Elapsed, gcStats);
    }

    private static async Task RunProducerAckedAsync(string bootstrapServers, int durationSeconds, int messageSize, int connectionsPerBroker)
    {
        string messageValue = new string('x', messageSize);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(bootstrapServers)
            .WithClientId("profiling-producer-acked")
            .WithAcks(Acks.All)
            .WithLinger(TimeSpan.FromMilliseconds(1))
            .WithBatchSize(16384)
            .WithConnectionsPerBroker(connectionsPerBroker)
            .BuildAsync()
            .ConfigureAwait(false);

        // Warmup
        for (int i = 0; i < 10; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = Topic,
                Key = "warmup",
                Value = "warmup"
            }).ConfigureAwait(false);
        }

        // Force GC and capture baseline
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(durationSeconds));
        var sw = Stopwatch.StartNew();
        long count = 0L;
        var gcStats = new GcStats();

        while (!cts.Token.IsCancellationRequested)
        {
            try
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = Topic,
                    Key = GetKey(count),
                    Value = messageValue
                }, cts.Token).ConfigureAwait(false);
                count++;
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        sw.Stop();
        gcStats.Capture();

        PrintResults("Messages sent", count, sw.Elapsed, gcStats);
    }

    private static async Task RunProducerBatchAsync(
        string bootstrapServers,
        int durationSeconds,
        int messageSize,
        int batchSize,
        int connectionsPerBroker)
    {
        string messageValue = new string('x', messageSize);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(bootstrapServers)
            .WithClientId("profiling-producer-batch")
            .WithAcks(Acks.Leader)
            .WithLinger(TimeSpan.FromMilliseconds(5))
            .WithBatchSize(16384)
            .WithConnectionsPerBroker(connectionsPerBroker)
            .BuildAsync()
            .ConfigureAwait(false);

        // Warmup
        for (int i = 0; i < 100; i++)
        {
            await producer.ProduceAsync(Topic, "warmup", "warmup");
        }

        await producer.FlushAsync().ConfigureAwait(false);

        // Force GC and capture baseline
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // Pre-allocate task array to avoid per-batch allocation
        var tasks = new Task<RecordMetadata>[batchSize];

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(durationSeconds));
        var sw = Stopwatch.StartNew();
        long count = 0L;
        var gcStats = new GcStats();

        while (!cts.Token.IsCancellationRequested)
        {
            // Fire batch of messages using pre-allocated keys
            for (int i = 0; i < batchSize; i++)
            {
                tasks[i] = producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = Topic,
                    Key = GetKey(count + i),
                    Value = messageValue
                }, CancellationToken.None).AsTask();
            }

            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
                count += batchSize;
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        sw.Stop();
        gcStats.Capture();

        PrintResults("Messages sent", count, sw.Elapsed, gcStats);
    }

    private static async Task RunProducerFnf3ConnGcAsync(
        string bootstrapServers,
        int durationSeconds,
        int messageSize,
        int producerBatchSize,
        int connectionsPerBroker)
    {
        Console.WriteLine("  #1369 repro mode");
        Console.WriteLine("  Workload: FireAsync hot path, 6 partitions, 512 MiB BufferMemory");
        Console.WriteLine("  Compare: idempotence=false/acks=Leader vs idempotence=true/acks=All");
        Console.WriteLine("  For the original 3-broker signal, set KAFKA_BOOTSTRAP_SERVERS to a 3-broker cluster.");
        Console.WriteLine();

        ProducerProfileResult nonIdempotent = await RunProducerFnfVariantAsync(
            name: "non-idempotent acks=Leader",
            bootstrapServers,
            durationSeconds,
            messageSize,
            producerBatchSize,
            connectionsPerBroker,
            idempotence: false,
            acks: Acks.Leader,
            clientId: "profiling-fnf-3conn-leader").ConfigureAwait(false);

        ForceFullGc();
        await Task.Delay(1000).ConfigureAwait(false);

        ProducerProfileResult idempotent = await RunProducerFnfVariantAsync(
            name: "idempotent acks=All",
            bootstrapServers,
            durationSeconds,
            messageSize,
            producerBatchSize,
            connectionsPerBroker,
            idempotence: true,
            acks: Acks.All,
            clientId: "profiling-fnf-3conn-idempotent").ConfigureAwait(false);

        PrintProducerFnfComparison(nonIdempotent, idempotent);
    }

    private static async Task<ProducerProfileResult> RunProducerFnfVariantAsync(
        string name,
        string bootstrapServers,
        int durationSeconds,
        int messageSize,
        int producerBatchSize,
        int connectionsPerBroker,
        bool idempotence,
        Acks acks,
        string clientId)
    {
        string messageValue = new string('x', messageSize);

        Console.WriteLine($"=== Variant: {name} ===");
        Console.WriteLine($"  Producer batch size: {producerBatchSize:N0} bytes");
        Console.WriteLine($"  Connections per broker: {connectionsPerBroker}");

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(bootstrapServers)
            .WithClientId(clientId)
            .WithIdempotence(idempotence)
            .WithAcks(acks)
            .WithLinger(TimeSpan.FromMilliseconds(5))
            .WithBatchSize(producerBatchSize)
            .WithBufferMemory(ProducerBufferMemoryBytes)
            .WithConnectionsPerBroker(connectionsPerBroker)
            .BuildAsync()
            .ConfigureAwait(false);

        await producer.ProduceAsync(Topic, "warmup", "warmup").ConfigureAwait(false);
        for (int i = 0; i < 999; i++)
        {
            await producer.FireAsync(Topic, "warmup", "warmup").ConfigureAwait(false);
        }

        await producer.FlushAsync().ConfigureAwait(false);

        ForceFullGc();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(durationSeconds));
        var sw = Stopwatch.StartNew();
        long count = 0L;
        var gcStats = new GcStats();

        while (!cts.Token.IsCancellationRequested)
        {
            try
            {
                await producer.FireAsync(Topic, GetKey(count), messageValue).ConfigureAwait(false);
                count++;

                if (count % 100_000 == 0)
                {
                    await Task.Yield();
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        try
        {
            await producer.FlushAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Console.WriteLine("  Warning: Flush timed out after 30 seconds");
        }

        sw.Stop();
        gcStats.Capture();

        PrintResults("Messages accepted", count, sw.Elapsed, gcStats);
        Console.WriteLine();

        return new ProducerProfileResult(name, count, sw.Elapsed, gcStats);
    }

    private static async Task RunConsumerAsync(string bootstrapServers, int durationSeconds, int messageSize, int batchSize)
    {
        // First, seed some messages to consume
        Console.WriteLine("  Seeding messages for consumer test...");
        string messageValue = new string('x', messageSize);
        int messagesToSeed = batchSize * 100; // Seed plenty of messages

        await using (IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(bootstrapServers)
            .WithClientId("profiling-seeder")
            .WithAcks(Acks.Leader)
            .WithLinger(TimeSpan.FromMilliseconds(1))
            .BuildAsync()
            .ConfigureAwait(false))
        {
            for (int i = 0; i < messagesToSeed; i++)
            {
                await producer.ProduceAsync(Topic, GetKey(i), messageValue);
            }

            await producer.FlushAsync().ConfigureAwait(false);
        }

        Console.WriteLine($"  Seeded {messagesToSeed:N0} messages");

        // Now consume
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(bootstrapServers)
            .WithClientId("profiling-consumer")
            .WithGroupId($"profiling-group-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .BuildAsync()
            .ConfigureAwait(false);

        consumer.Subscribe(Topic);

        // Force GC and capture baseline
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(durationSeconds));
        var sw = Stopwatch.StartNew();
        long count = 0L;
        var gcStats = new GcStats();

        try
        {
            await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cts.Token).ConfigureAwait(false))
            {
                count++;
            }
        }
        catch (OperationCanceledException)
        {
            // Expected
        }

        sw.Stop();
        gcStats.Capture();

        PrintResults("Messages consumed", count, sw.Elapsed, gcStats);
    }

    private static async Task RunIdleConsumerAsync(string bootstrapServers, int durationSeconds)
    {
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(bootstrapServers)
            .WithClientId("profiling-idle-consumer")
            .WithGroupId($"profiling-idle-group-{Guid.NewGuid():N}")
            .BuildAsync()
            .ConfigureAwait(false);

        consumer.Subscribe(Topic);

        using var cts = new CancellationTokenSource();
        Task consumeTask = ConsumeUntilCanceledAsync(consumer, cts.Token);
        IdleProfileResult result;
        try
        {
            using var assignmentCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (consumer.Assignment.Count == 0)
            {
                await Task.Delay(10, assignmentCts.Token).ConfigureAwait(false);
            }

            result = await MeasureIdleAsync(durationSeconds).ConfigureAwait(false);
        }
        finally
        {
            cts.Cancel();
            await consumeTask.ConfigureAwait(false);
        }

        PrintIdleResults(result);
    }

    private static async Task RunIdleControlAsync(int durationSeconds)
    {
        PrintIdleResults(await MeasureIdleAsync(durationSeconds).ConfigureAwait(false));
    }

    private static async Task<IdleProfileResult> MeasureIdleAsync(int durationSeconds)
    {
        // Exclude startup, connection creation, group assignment, and JIT from measurement.
        await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        ForceFullGc();

        TimeSpan cpuStart = Environment.CpuUsage.TotalTime;
        long allocatedStart = GC.GetTotalAllocatedBytes(precise: true);
        int gen0Start = GC.CollectionCount(0);
        var sw = Stopwatch.StartNew();

        await Task.Delay(TimeSpan.FromSeconds(durationSeconds)).ConfigureAwait(false);

        sw.Stop();
        return new IdleProfileResult(
            sw.Elapsed,
            Environment.CpuUsage.TotalTime - cpuStart,
            GC.GetTotalAllocatedBytes(precise: true) - allocatedStart,
            GC.CollectionCount(0) - gen0Start);
    }

    private static void PrintIdleResults(IdleProfileResult result)
    {
        Console.WriteLine($"  Wall time: {result.Elapsed.TotalSeconds:F3}s");
        Console.WriteLine($"  CPU time: {result.CpuTime.TotalMilliseconds:F3}ms");
        Console.WriteLine($"  Average CPU: {result.CpuTime.TotalSeconds / result.Elapsed.TotalSeconds * 1000:F3} millicores");
        Console.WriteLine($"  Allocated: {FormatBytes(result.AllocatedBytes)}");
        Console.WriteLine($"  Allocation rate: {result.AllocatedBytes / result.Elapsed.TotalSeconds:N0} B/sec");
        Console.WriteLine($"  Gen0 GCs: {result.Gen0Collections}");
    }

    private static async Task ConsumeUntilCanceledAsync(
        IKafkaConsumer<string, string> consumer,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync(cancellationToken).ConfigureAwait(false))
            {
                // Keep the consumer fetch loop active until cancellation.
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
    }

    private static async Task RunRoundtripAsync(KafkaEnvironment kafka, int durationSeconds, int messageSize, int batchSize)
    {
        string messageValue = new string('x', messageSize);
        string roundtripTopic = $"profiling-roundtrip-{Guid.NewGuid():N}";

        await kafka.CreateTopicAsync(roundtripTopic, partitions: 1).ConfigureAwait(false);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithClientId("profiling-roundtrip-producer")
            .WithAcks(Acks.Leader)
            .WithLinger(TimeSpan.FromMilliseconds(1))
            .BuildAsync()
            .ConfigureAwait(false);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithClientId("profiling-roundtrip-consumer")
            .WithGroupId($"profiling-roundtrip-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .BuildAsync()
            .ConfigureAwait(false);

        consumer.Subscribe(roundtripTopic);

        // Force GC and capture baseline
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(durationSeconds));
        var sw = Stopwatch.StartNew();
        long produced = 0L;
        long consumed = 0L;
        var gcStats = new GcStats();

        // Start consumer in background
        var consumerTask = Task.Run(async () =>
        {
            try
            {
                await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cts.Token).ConfigureAwait(false))
                {
                    Interlocked.Increment(ref consumed);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected
            }
        }, cts.Token);

        // Produce messages using pre-allocated keys
        while (!cts.Token.IsCancellationRequested)
        {
            for (int i = 0; i < batchSize && !cts.Token.IsCancellationRequested; i++)
            {
                await producer.ProduceAsync(roundtripTopic, GetKey(produced), messageValue);
                produced++;
            }

            // Small delay to let consumer catch up
            try
            {
                await Task.Delay(1, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        // Flush and wait for consumer
        await producer.FlushAsync().ConfigureAwait(false);
        try
        {
            await consumerTask.ConfigureAwait(false);
        }
        catch { }

        sw.Stop();
        gcStats.Capture();

        Console.WriteLine($"  Messages produced: {produced:N0}");
        Console.WriteLine($"  Messages consumed: {consumed:N0}");
        Console.WriteLine($"  Producer throughput: {produced / sw.Elapsed.TotalSeconds:N0} msg/sec");
        Console.WriteLine($"  Consumer throughput: {consumed / sw.Elapsed.TotalSeconds:N0} msg/sec");
        PrintGcStats(gcStats);
    }

    private static async Task<KafkaEnvironment> StartKafkaAsync()
    {
        // Check for external Kafka
        string? externalBootstrap = Environment.GetEnvironmentVariable("KAFKA_BOOTSTRAP_SERVERS");
        if (!string.IsNullOrEmpty(externalBootstrap))
        {
            Console.WriteLine($"Using external Kafka at {externalBootstrap}");
            return new KafkaEnvironment(externalBootstrap, null);
        }

        Console.WriteLine("Starting Kafka container via Testcontainers...");
        KafkaContainer container = new KafkaBuilder("apache/kafka:4.3.1")
            .WithPortBinding(9092, true)
            .WithResourceMapping(
                s_kafkaRunWrapperScript,
                FilePath.Of("/etc/kafka/docker/run"),
                0,
                0,
                UnixFileModes.UserRead | UnixFileModes.UserWrite | UnixFileModes.UserExecute |
                UnixFileModes.GroupRead | UnixFileModes.GroupExecute |
                UnixFileModes.OtherRead | UnixFileModes.OtherExecute)
            .Build();

        await container.StartAsync().ConfigureAwait(false);

        string bootstrapServers = container.GetBootstrapAddress();
        Console.WriteLine($"Kafka started at {bootstrapServers}");

        // Wait for Kafka to be ready by attempting to connect with a producer
        await WaitForKafkaAsync(bootstrapServers).ConfigureAwait(false);

        return new KafkaEnvironment(bootstrapServers, container);
    }

    private static async Task WaitForKafkaAsync(string bootstrapServers)
    {
        Console.WriteLine($"Waiting for Kafka to be ready at {bootstrapServers}...");
        int maxAttempts = 30;

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                // Try to create a producer and send a test message
                await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                    .WithBootstrapServers(bootstrapServers)
                    .WithClientId("kafka-ready-check")
                    .WithAcks(Acks.Leader)
                    .BuildAsync()
                    .ConfigureAwait(false);

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = "__kafka_ready_check",
                    Key = "check",
                    Value = "check"
                }, cts.Token).ConfigureAwait(false);

                Console.WriteLine("Kafka is ready");
                return;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  Attempt {attempt + 1}/{maxAttempts}: {ex.GetType().Name}: {ex.Message}");
            }

            await Task.Delay(1000).ConfigureAwait(false);
        }

        throw new InvalidOperationException($"Kafka not ready after {maxAttempts} attempts");
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""

            Usage: dotnet run -c Release -- [scenario] [duration_seconds] [message_size] [batch_size] [connections_per_broker]

            Scenarios:
              producer-fire-forget  - Fire-and-forget producer (no acks waiting)
              producer-acked        - Producer with acks (awaits each message)
              producer-batch        - Batch producer (fires batch, awaits all)
              producer-fnf-3conn-gc - #1369 GC outlier repro: non-idempotent FireAsync vs idempotent twin
              consumer              - Consumer consuming messages
              consumer-idle         - Consumer idle CPU and allocation measurement
              process-idle          - No-consumer process CPU and allocation control
              roundtrip             - End-to-end produce then consume
              all                   - Run all scenarios sequentially

            Environment Variables:
              KAFKA_BOOTSTRAP_SERVERS - Use external Kafka instead of Testcontainers
              KAFKA_TOPIC_REPLICATION_FACTOR - Replication factor for created topics

            Examples:
              dotnet run -c Release -- producer-fire-forget 30 1000 1000
              dotnet run -c Release -- producer-fnf-3conn-gc 120 1000 1048576 3
              dotnet run -c Release -- all 15
            """);
    }

    private static void PrintResults(string label, long count, TimeSpan elapsed, GcStats gcStats)
    {
        Console.WriteLine($"  {label}: {count:N0}");
        Console.WriteLine($"  Throughput: {count / elapsed.TotalSeconds:N0} msg/sec");
        PrintGcStats(gcStats);
    }

    private static void PrintProfilerAttachHints()
    {
        Console.WriteLine("Profiler attach hints:");
        Console.WriteLine($"  dotnet-counters monitor -p {Environment.ProcessId} --counters System.Runtime");
        Console.WriteLine($"  dotnet-trace collect -p {Environment.ProcessId} --profile gc-verbose");
    }

    private static void PrintProducerFnfComparison(ProducerProfileResult nonIdempotent, ProducerProfileResult idempotent)
    {
        Console.WriteLine("=== #1369 GC comparison ===");
        PrintProducerFnfComparisonRow(nonIdempotent);
        PrintProducerFnfComparisonRow(idempotent);

        double allocRatio = idempotent.GcStats.AllocatedBytes > 0
            ? nonIdempotent.GcStats.AllocatedBytes / (double)idempotent.GcStats.AllocatedBytes
            : double.NaN;
        int gen2Delta = nonIdempotent.GcStats.Gen2 - idempotent.GcStats.Gen2;

        Console.WriteLine($"  Allocation ratio: {allocRatio:F2}x");
        Console.WriteLine($"  Gen2 delta: {gen2Delta:+#;-#;0}");

        if (allocRatio >= 2.0 || gen2Delta >= 50)
        {
            Console.WriteLine("  Outlier signal: reproduced");
        }
        else
        {
            Console.WriteLine("  Outlier signal: not reproduced at this duration/configuration");
        }
    }

    private static void PrintProducerFnfComparisonRow(ProducerProfileResult result)
    {
        double allocatedPerMessage = result.MessageCount > 0
            ? result.GcStats.AllocatedBytes / (double)result.MessageCount
            : 0;
        Console.WriteLine(
            $"  {result.Name}: {result.MessageCount:N0} msg, {result.MessageCount / result.Elapsed.TotalSeconds:N0} msg/sec, " +
            $"{FormatBytes(result.GcStats.AllocatedBytes)} allocated, {allocatedPerMessage:N1} B/msg, Gen2={result.GcStats.Gen2}");
    }

    private static void ForceFullGc()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static void PrintGcStats(GcStats gcStats)
    {
        Console.WriteLine($"  Gen0 GCs: {gcStats.Gen0}");
        Console.WriteLine($"  Gen1 GCs: {gcStats.Gen1}");
        Console.WriteLine($"  Gen2 GCs: {gcStats.Gen2}");
        Console.WriteLine($"  Allocated: {FormatBytes(gcStats.AllocatedBytes)}");
    }

    private static string FormatBytes(long bytes)
    {
        return bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => $"{bytes / 1024.0:F2} KB",
            < 1024 * 1024 * 1024 => $"{bytes / (1024.0 * 1024):F2} MB",
            _ => $"{bytes / (1024.0 * 1024 * 1024):F2} GB"
        };
    }

    private sealed record ProducerProfileResult(string Name, long MessageCount, TimeSpan Elapsed, GcStats GcStats);

    private readonly record struct IdleProfileResult(
        TimeSpan Elapsed,
        TimeSpan CpuTime,
        long AllocatedBytes,
        int Gen0Collections);

    /// <summary>
    /// Tracks GC collection counts across all generations.
    /// Create before the operation, then call Capture() after to calculate deltas.
    /// </summary>
    private struct GcStats
    {
        private readonly int _gen0Before;
        private readonly int _gen1Before;
        private readonly int _gen2Before;
        private readonly long _allocatedBefore;

        public int Gen0
        {
            get; private set;
        }
        public int Gen1
        {
            get; private set;
        }
        public int Gen2
        {
            get; private set;
        }
        public long AllocatedBytes
        {
            get; private set;
        }

        public GcStats()
        {
            _gen0Before = GC.CollectionCount(0);
            _gen1Before = GC.CollectionCount(1);
            _gen2Before = GC.CollectionCount(2);
            _allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            Gen0 = Gen1 = Gen2 = 0;
            AllocatedBytes = 0;
        }

        public void Capture()
        {
            Gen0 = GC.CollectionCount(0) - _gen0Before;
            Gen1 = GC.CollectionCount(1) - _gen1Before;
            Gen2 = GC.CollectionCount(2) - _gen2Before;
            AllocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - _allocatedBefore;
        }
    }

    private sealed class KafkaEnvironment : IAsyncDisposable
    {
        public string BootstrapServers
        {
            get;
        }
        private readonly KafkaContainer? _container;

        public KafkaEnvironment(string bootstrapServers, KafkaContainer? container)
        {
            BootstrapServers = bootstrapServers;
            _container = container;
        }

        public Task CreateTopicAsync(string topic, int partitions)
        {
            return AdminCreateTopicAsync(BootstrapServers, topic, partitions);
        }

        private static async Task AdminCreateTopicAsync(string bootstrapServers, string topic, int partitions)
        {
            short replicationFactor = ParseTopicReplicationFactor();

            await using IAdminClient adminClient = Kafka.CreateAdminClient()
                .WithBootstrapServers(bootstrapServers)
                .WithClientId("profiling-admin")
                .Build();

            try
            {
                await adminClient.CreateTopicsAsync([
                    new NewTopic
                    {
                        Name = topic,
                        NumPartitions = partitions,
                        ReplicationFactor = replicationFactor
                    }
                ]).ConfigureAwait(false);

                Console.WriteLine($"Created topic via admin API: {topic} (partitions={partitions}, replication={replicationFactor})");
            }
            catch (DekafLib.Errors.KafkaException ex) when (ex.ErrorCode == DekafLib.Protocol.ErrorCode.TopicAlreadyExists)
            {
                Console.WriteLine($"Topic {topic} already exists");
            }
        }

        private static short ParseTopicReplicationFactor()
        {
            string? value = Environment.GetEnvironmentVariable("KAFKA_TOPIC_REPLICATION_FACTOR");
            if (string.IsNullOrWhiteSpace(value))
            {
                return 1;
            }

            if (!short.TryParse(value, out short replicationFactor) || replicationFactor < 1)
            {
                throw new InvalidOperationException("KAFKA_TOPIC_REPLICATION_FACTOR must be a positive short integer.");
            }

            return replicationFactor;
        }

        public async ValueTask DisposeAsync()
        {
            if (_container is not null)
            {
                Console.WriteLine("Stopping Kafka container...");
                await _container.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
