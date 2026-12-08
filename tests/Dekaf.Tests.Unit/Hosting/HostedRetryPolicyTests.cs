using Dekaf.Consumer;
using Dekaf.Extensions.DependencyInjection;
using Dekaf.Extensions.Hosting;
using Dekaf.Producer;
using Dekaf.Retry;
using Dekaf.ShareConsumer;
using Dekaf.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dekaf.Tests.Unit.Hosting;

/// <summary>
/// Hosted services retry with the policy set on the consumer's builder, unless their constructor
/// receives one.
/// </summary>
public sealed class HostedRetryPolicyTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConsumerService_UsesBuilderPolicyUnlessConstructorReceivesOne(bool constructorPolicy)
    {
        var fromBuilder = new CountingRetryPolicy();
        CountingRetryPolicy? fromConstructor = constructorPolicy ? new CountingRetryPolicy() : null;
        var services = new ServiceCollection();
        services.AddDekaf(dekaf => dekaf
            .AddProducer<string, string>(p => p.WithBootstrapServers("unused:9092"))
            .AddConsumer<string, string>(c => c
                .WithBootstrapServers("unused:9092")
                .WithGroupId("orders")
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .WithRetryPolicy(fromBuilder)));
        services.AddDekafInMemory();
        await using ServiceProvider provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IKafkaProducer<string, string>>().ProduceAsync("orders", "key", "value");
        await using var service = new Worker(
            provider.GetRequiredService<IKafkaConsumer<string, string>>(), fromConstructor);

        await service.StartAsync(default);
        await service.Attempts.Completed.WaitAsync(TimeSpan.FromSeconds(30));
        await service.StopAsync(default);

        await AssertPolicyUsedAsync(fromBuilder, fromConstructor);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ShareConsumerService_UsesBuilderPolicyUnlessConstructorReceivesOne(bool constructorPolicy)
    {
        var fromBuilder = new CountingRetryPolicy();
        CountingRetryPolicy? fromConstructor = constructorPolicy ? new CountingRetryPolicy() : null;
        var services = new ServiceCollection();
        services.AddDekaf(dekaf => dekaf
            .AddProducer<string, string>(p => p.WithBootstrapServers("unused:9092"))
            .AddShareConsumer<string, string>(c => c
                .WithBootstrapServers("unused:9092")
                .WithGroupId("orders")
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .WithAcknowledgementMode(ShareAcknowledgementMode.Explicit)
                .WithRetryPolicy(fromBuilder)));
        services.AddDekafInMemory();
        await using ServiceProvider provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IKafkaProducer<string, string>>().ProduceAsync("orders", "key", "value");
        await using var service = new ShareWorker(
            provider.GetRequiredService<IKafkaShareConsumer<string, string>>(), fromConstructor);

        await service.StartAsync(default);
        await service.Attempts.Completed.WaitAsync(TimeSpan.FromSeconds(30));
        await service.StopAsync(default);

        await AssertPolicyUsedAsync(fromBuilder, fromConstructor);
    }

    [Test]
    public async Task BuiltClients_ExposeBuilderPolicyToHostedServices()
    {
        var policy = new CountingRetryPolicy();
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("unused:9092").WithGroupId("orders").WithRetryPolicy(policy).Build();
        await using IKafkaShareConsumer<string, string> shareConsumer = Kafka.CreateShareConsumer<string, string>()
            .WithBootstrapServers("unused:9092").WithGroupId("orders").WithRetryPolicy(policy).Build();

        await Assert.That(((IProcessingRetryPolicySource)consumer).RetryPolicy).IsSameReferenceAs(policy);
        await Assert.That(((IProcessingRetryPolicySource)shareConsumer).RetryPolicy).IsSameReferenceAs(policy);
    }

    private static async Task AssertPolicyUsedAsync(CountingRetryPolicy fromBuilder, CountingRetryPolicy? fromConstructor)
    {
        await Assert.That(fromBuilder.Calls).IsEqualTo(fromConstructor is null ? 2 : 0);
        if (fromConstructor is not null)
        {
            await Assert.That(fromConstructor.Calls).IsEqualTo(2);
        }
    }

    private sealed class CountingRetryPolicy : IRetryPolicy
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public TimeSpan? GetNextDelay(int attemptNumber, Exception exception)
        {
            Interlocked.Increment(ref _calls);
            return TimeSpan.Zero;
        }
    }

    /// <summary>Fails the first two attempts and completes on the third.</summary>
    private sealed class FailTwice
    {
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _attempts;

        public Task Completed => _completed.Task;

        public ValueTask RunAsync()
        {
            if (Interlocked.Increment(ref _attempts) <= 2)
            {
                throw new InvalidOperationException("Transient handler failure.");
            }

            _completed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    // Without a retry policy, the failed record stops the service instead of being redelivered.
    private sealed class Worker(IKafkaConsumer<string, string> consumer, IRetryPolicy? retryPolicy)
        : KafkaConsumerService<string, string>(consumer, NullLogger.Instance, retryPolicy: retryPolicy,
            serviceOptions: new KafkaConsumerServiceOptions { DrainOnShutdown = false })
    {
        public FailTwice Attempts
        {
            get;
        } = new();

        protected override IEnumerable<string> Topics => ["orders"];

        protected override ValueTask ProcessAsync(ConsumeResult<string, string> result, CancellationToken cancellationToken)
        {
            return Attempts.RunAsync();
        }

        protected override ValueTask<MessageFailureDisposition> GetFailureDispositionAsync(
            MessageFailureContext<string, string> context, CancellationToken cancellationToken)
        {
            return new(MessageFailureDisposition.Retry);
        }
    }

    private sealed class ShareWorker(IKafkaShareConsumer<string, string> consumer, IRetryPolicy? retryPolicy)
        : KafkaShareConsumerService<string, string>(consumer, NullLogger.Instance, retryPolicy: retryPolicy,
            serviceOptions: new KafkaShareConsumerServiceOptions { DrainOnShutdown = false })
    {
        public FailTwice Attempts
        {
            get;
        } = new();

        protected override IEnumerable<string> Topics => ["orders"];

        protected override ValueTask ProcessAsync(ShareConsumeResult<string, string> result, CancellationToken cancellationToken)
        {
            return Attempts.RunAsync();
        }

        protected override ValueTask<MessageFailureDisposition> GetFailureDispositionAsync(
            ShareMessageFailureContext<string, string> context, CancellationToken cancellationToken)
        {
            return new(MessageFailureDisposition.Retry);
        }
    }
}
