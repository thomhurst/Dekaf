using System.Runtime.CompilerServices;
using Dekaf;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Extensions.DependencyInjection;
using Dekaf.Extensions.HealthChecks;
using Dekaf.Extensions.Hosting;
using Dekaf.Producer;
using Dekaf.ShareConsumer;
using Dekaf.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var services = new ServiceCollection();
services.AddSingleton<AotRegistrationMarker>();

services.AddDekaf(dekaf =>
{
    dekaf.AddGlobalProducerInterceptor<string, string>(static _ => new AotProducerInterceptor());
    dekaf.AddGlobalConsumerInterceptor<string, string>(static _ => new AotConsumerInterceptor());

    dekaf.AddProducer<string, string>(
        new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "aot-producer"
        },
        static (serviceProvider, _) =>
            GC.KeepAlive(serviceProvider.GetRequiredService<AotRegistrationMarker>()));

    dekaf.AddConsumer<string, string>(
        new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "aot-consumer",
            GroupId = "aot-group"
        },
        static (serviceProvider, consumer) =>
        {
            _ = serviceProvider.GetRequiredService<AotRegistrationMarker>();
            consumer.SubscribeTo("aot-topic");
        });

    dekaf.AddAdminClient(
        new AdminClientOptions
        {
            BootstrapServers = ["localhost:9092"],
            ClientId = "aot-admin"
        },
        static (serviceProvider, _) =>
            GC.KeepAlive(serviceProvider.GetRequiredService<AotRegistrationMarker>()));
});

await using ServiceProvider provider = services.BuildServiceProvider();
_ = provider.GetRequiredService<IKafkaProducer<string, string>>();
_ = provider.GetRequiredService<IKafkaConsumer<string, string>>();
_ = provider.GetRequiredService<IAdminClient>();

await RunTestingAndHealthChecksSmokeAsync();
RunClosedGenericTestingSmoke();
RunHostingSmoke();
RunOpenTelemetrySmoke();

static async Task RunTestingAndHealthChecksSmokeAsync()
{
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddKeyedSingleton(typeof(IKafkaConsumer<,>), "aot", typeof(InMemoryConsumer<,>));
    services.AddKeyedSingleton(typeof(IKafkaShareConsumer<,>), "aot", typeof(InMemoryShareConsumer<,>));
    services.AddKeyedSingleton<IAdminClient>("aot", static (_, _) => throw new InvalidOperationException("Real admin client was not replaced."));
    services.AddDekafInMemory(options => options.DefaultPartitionCount = 1);
    services.AddHealthChecks()
        .AddDekafProducerHealthCheck<string, string>()
        .AddDekafBrokerHealthCheck();

    await using ServiceProvider provider = services.BuildServiceProvider();
    provider.GetRequiredService<InMemoryKafkaCluster>().CreateTopic("aot-topic");

    IKafkaProducer<string, string> producer = provider.GetRequiredService<IKafkaProducer<string, string>>();
    await producer.ProduceAsync("aot-topic", "key", "value");

    _ = provider.GetRequiredKeyedService<IKafkaConsumer<string, string>>("aot");
    _ = provider.GetRequiredKeyedService<IKafkaShareConsumer<string, string>>("aot");
    _ = provider.GetRequiredKeyedService<IAdminClient>("aot");

    HealthReport report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync();
    if (report.Entries.Count != 2)
    {
        throw new InvalidOperationException("Health check registration smoke failed.");
    }
}

static void RunClosedGenericTestingSmoke()
{
    if (RuntimeFeature.IsDynamicCodeSupported)
    {
        return;
    }

    var services = new ServiceCollection();
    services.AddSingleton<IKafkaConsumer<string, string>>(static _ => throw new InvalidOperationException("Real consumer was not replaced."));
    try
    {
        services.AddDekafInMemory();
    }
    catch (PlatformNotSupportedException)
    {
        return;
    }

    throw new InvalidOperationException("Closed generic replacement must report its Native AOT limitation.");
}

static void RunHostingSmoke()
{
    IHostBuilder hostBuilder = new HostBuilder();
    hostBuilder.UseKafkaConsumer<AotHostedConsumerService, string, string>();
    GC.KeepAlive(hostBuilder);
}

static void RunOpenTelemetrySmoke()
{
    GC.KeepAlive(typeof(Dekaf.OpenTelemetry.MeterProviderBuilderExtensions));
    GC.KeepAlive(typeof(Dekaf.OpenTelemetry.TracerProviderBuilderExtensions));
}

file sealed class AotProducerInterceptor : IProducerInterceptor<string, string>
{
    public ProducerMessage<string, string> OnSend(ProducerMessage<string, string> message)
    {
        return message;
    }

    public void OnAcknowledgement(RecordMetadata metadata, Exception? exception)
    {
    }
}

file sealed class AotRegistrationMarker;

file sealed class AotHostedConsumerService(
    IKafkaConsumer<string, string> consumer,
    ILogger<AotHostedConsumerService> logger)
    : KafkaConsumerService<string, string>(consumer, logger)
{
    protected override IEnumerable<string> Topics => ["aot-topic"];

    protected override ValueTask ProcessAsync(
        ConsumeResult<string, string> result,
        CancellationToken cancellationToken)
    {
        return ValueTask.CompletedTask;
    }
}

file sealed class AotConsumerInterceptor : IConsumerInterceptor<string, string>
{
    public ConsumeResult<string, string> OnConsume(ConsumeResult<string, string> result)
    {
        return result;
    }

    public void OnCommit(IReadOnlyList<TopicPartitionOffset> offsets)
    {
    }
}
