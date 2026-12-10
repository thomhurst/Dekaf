using System.Reflection;
using System.Runtime.Versioning;
using Dekaf;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Security.Sasl;

string expectedFramework = $".NETCoreApp,Version=v{Environment.Version.Major}.0";
foreach (Assembly assembly in new[] { typeof(Kafka).Assembly, typeof(TopicPartition).Assembly })
{
    string? actualFramework = assembly.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName;
    if (actualFramework != expectedFramework)
    {
        throw new InvalidOperationException($"{assembly.GetName().Name} selected {actualFramework}; expected {expectedFramework}.");
    }
}

if (args is ["--verify-assets"])
{
    Console.WriteLine($"Package assets verified: {expectedFramework}.");
    return;
}

string bootstrapServers = Environment.GetEnvironmentVariable("DEKAF_KERBEROS_BOOTSTRAP")
    ?? throw new InvalidOperationException("DEKAF_KERBEROS_BOOTSTRAP must identify the local Kerberos broker.");
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
CancellationToken cancellationToken = timeout.Token;
string topic = $"kerberos-package-{Guid.NewGuid():N}";
await using IAdminClient admin = new AdminClientBuilder().WithBootstrapServers(bootstrapServers)
    .WithGssapi(new GssapiConfig()).Build();
await admin.CreateTopicsAsync([new NewTopic { Name = topic, NumPartitions = 1, ReplicationFactor = 1 }],
    cancellationToken: cancellationToken);
await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
    .WithBootstrapServers(bootstrapServers).WithGssapi(new GssapiConfig()).BuildAsync(cancellationToken);
await producer.ProduceAsync(topic, "package-key", "package-value", cancellationToken);
await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
    .WithBootstrapServers(bootstrapServers).WithGssapi(new GssapiConfig())
    .WithAutoOffsetReset(AutoOffsetReset.Earliest).BuildAsync(cancellationToken);
consumer.Assign(new TopicPartition(topic, 0));
ConsumeResult<string, string>? record = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(15), cancellationToken);
if (record is null || record.Value.Key != "package-key" || record.Value.Value != "package-value")
{
    throw new InvalidOperationException("The authenticated package round trip returned the wrong record.");
}

try
{
    await using IKafkaProducer<string, string> invalid = await Kafka.CreateProducer<string, string>()
        .WithBootstrapServers(bootstrapServers)
        .WithGssapi(new GssapiConfig { ServiceName = "missing-service" }).BuildAsync(cancellationToken);
}
catch (AuthenticationException)
{
    Console.WriteLine($"Kerberos package round trip and invalid service rejection passed: {expectedFramework}.");
    return;
}

throw new InvalidOperationException("An invalid Kerberos service identity unexpectedly authenticated.");
