using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Engines;
using BenchmarkDotNet.Jobs;
using Dekaf.Benchmarks.Infrastructure;
using DekafConsumer = Dekaf.Consumer;

namespace Dekaf.Benchmarks.Benchmarks.Client;

/// <summary>
/// Steady-state single-message poll benchmarks comparing Dekaf vs Confluent.Kafka.
/// Confluent is marked as baseline for ratio comparison.
/// </summary>
/// <remarks>
/// The topic is seeded once per process in <c>[GlobalSetup]</c>; each iteration creates
/// and primes a fresh consumer (fresh group id, earliest reset) that re-reads it, then
/// measures <see cref="PollsPerIteration"/> consecutive polls. The explicit invocation count in
/// <see cref="PollJobConfig"/> is essential: with an <c>[IterationSetup]</c> present,
/// BenchmarkDotNet otherwise forces a single invocation per iteration, which measures
/// three cold single-shot samples per case — the call graph never reaches the tiered
/// compilation promotion threshold, so the managed poll path runs unoptimized Tier-0
/// code while Confluent's native librdkafka path is unaffected, and one scheduler
/// preemption distorts the whole statistic. Hundreds of thousands of warm polls per
/// iteration give both clients Tier-1 code and keep measured iterations above
/// BenchmarkDotNet's 100 ms recommendation.
/// </remarks>
[MemoryDiagnoser]
[Config(typeof(PollJobConfig))]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class ConsumerPollBenchmarks
{
    private const int ConfiguredPollsPerIteration = 400_000;
    private const int PrimeMessages = 1;
    private const string TopicPrefix = "benchmark-poll-";
    private static readonly TimeSpan s_pollTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_seedFlushTimeout = TimeSpan.FromMinutes(2);

    private sealed class PollJobConfig : ManualConfig
    {
        public PollJobConfig()
        {
            AddJob(Job.Default
                .WithStrategy(RunStrategy.Throughput)
                .WithLaunchCount(1)
                .WithWarmupCount(5)
                .WithIterationCount(10)
                .WithInvocationCount(ConfiguredPollsPerIteration)
                .WithUnrollFactor(1));
        }
    }

    private KafkaTestEnvironment _kafka = null!;
    private Confluent.Kafka.IProducer<string, string> _confluentProducer = null!;

    private string _topic = null!;

    private Confluent.Kafka.IConsumer<string, string>? _confluentPollConsumer;
    private DekafConsumer.IKafkaConsumer<string, string>? _dekafPollConsumer;

    // Keep the measurement shape in the benchmark identity so rolling history never
    // mixes this 400k-poll epoch with obsolete runs that used a shorter invocation count.
    [Params(ConfiguredPollsPerIteration)]
    public int PollsPerIteration
    {
        get; set;
    }

    [Params(100, 1000)]
    public int MessageSize
    {
        get; set;
    }

    [GlobalSetup]
    public async Task Setup()
    {
        _kafka = await KafkaTestEnvironment.CreateAsync().ConfigureAwait(false);

        var confluentConfig = new Confluent.Kafka.ProducerConfig
        {
            BootstrapServers = _kafka.BootstrapServers,
            ClientId = "benchmark-seeder",
            QueueBufferingMaxMessages = PollsPerIteration + PrimeMessages,
            QueueBufferingMaxKbytes = 512 * 1024
        };
        _confluentProducer = new Confluent.Kafka.ProducerBuilder<string, string>(confluentConfig).Build();

        SeedTopic();
    }

    // Mirrors ConsumerBenchmarks.SeedTopic; keep the two in sync.
    private void SeedTopic()
    {
        _topic = $"{TopicPrefix}{MessageSize}-{Guid.NewGuid():N}";
        _kafka.CreateTopicAsync(_topic, 1).GetAwaiter().GetResult();

        string value = new string('x', MessageSize);
        int totalMessages = PollsPerIteration + PrimeMessages;
        var deliveryTracker = new ConfluentSeedDeliveryTracker();
        for (int i = 0; i < totalMessages; i++)
        {
            _confluentProducer.Produce(_topic, new Confluent.Kafka.Message<string, string>
            {
                Key = $"key-{i}",
                Value = value
            }, deliveryTracker.Handler);
        }

        int undeliveredMessages = _confluentProducer.Flush(s_seedFlushTimeout);
        deliveryTracker.EnsureComplete(totalMessages, undeliveredMessages);
    }

    [IterationSetup(Targets = [nameof(Confluent_PollSingle)])]
    public void ConfluentIterationSetup()
    {
        _confluentPollConsumer = new Confluent.Kafka.ConsumerBuilder<string, string>(
            ConfluentBenchmarkConfigs.CreateConsumerConfig(
                _kafka.BootstrapServers,
                clientId: "confluent-poll-benchmark",
                groupId: $"confluent-poll-{Guid.NewGuid():N}")).Build();
        _confluentPollConsumer.Subscribe(_topic);

        if (_confluentPollConsumer.Consume(s_pollTimeout) is null)
        {
            throw new InvalidOperationException("Confluent poll consumer did not receive a prime message.");
        }
    }

    [IterationSetup(Targets = [nameof(Dekaf_PollSingle)])]
    public void DekafIterationSetup()
    {
        _dekafPollConsumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(_kafka.BootstrapServers)
            .WithClientId("dekaf-poll-benchmark")
            .WithGroupId($"dekaf-poll-{Guid.NewGuid():N}")
            .WithAutoOffsetReset(DekafConsumer.AutoOffsetReset.Earliest)
            .BuildAsync()
            .GetAwaiter()
            .GetResult();
        _dekafPollConsumer.Subscribe(_topic);

        if (_dekafPollConsumer.ConsumeOneAsync(s_pollTimeout).AsTask().GetAwaiter().GetResult() is null)
        {
            throw new InvalidOperationException("Dekaf poll consumer did not receive a prime message.");
        }
    }

    [IterationCleanup(Targets = [nameof(Confluent_PollSingle)])]
    public void ConfluentIterationCleanup()
    {
        _confluentPollConsumer?.Close();
        _confluentPollConsumer?.Dispose();
        _confluentPollConsumer = null;
    }

    [IterationCleanup(Targets = [nameof(Dekaf_PollSingle)])]
    public void DekafIterationCleanup()
    {
        _dekafPollConsumer?.DisposeAsync().GetAwaiter().GetResult();
        _dekafPollConsumer = null;
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        _confluentProducer.Dispose();
        await _kafka.DisposeAsync().ConfigureAwait(false);
    }

    // ===== Poll Single Message =====

    [BenchmarkCategory("PollSingle")]
    [Benchmark(Baseline = true)]
    public Confluent.Kafka.ConsumeResult<string, string>? Confluent_PollSingle()
    {
        return _confluentPollConsumer!.Consume(s_pollTimeout);
    }

    [BenchmarkCategory("PollSingle")]
    [Benchmark]
    public ValueTask<DekafConsumer.ConsumeResult<string, string>?> Dekaf_PollSingle()
    {
        return _dekafPollConsumer!.ConsumeOneAsync(s_pollTimeout);
    }
}
