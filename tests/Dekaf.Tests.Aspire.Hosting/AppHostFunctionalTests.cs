using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;
using Dekaf.Streams;

namespace Dekaf.Tests.Aspire.Hosting;

/// <summary>Starts the broker and registry containers. Requires Docker.</summary>
[Category("AspireHostingContainers")]
public class AppHostFunctionalTests
{
    [Test]
    [Timeout(300_000)]
    public async Task KafkaAndSchemaRegistry_BecomeHealthy(CancellationToken cancellationToken)
    {
        await using IDistributedApplicationTestingBuilder builder = await DistributedApplicationTestingBuilder
            .CreateAsync<Projects.Dekaf_Tests_Aspire_Hosting_AppHost>(cancellationToken);

        await using DistributedApplication app = await builder.BuildAsync(cancellationToken);
        await app.StartAsync(cancellationToken);
        await app.ResourceNotifications.WaitForResourceHealthyAsync("messaging", cancellationToken);
        await app.ResourceNotifications.WaitForResourceHealthyAsync("schema-registry", cancellationToken);

        // Talk to the registry over HTTP, independently of the Dekaf client packages.
        string? url = await app.GetConnectionStringAsync("schema-registry", cancellationToken);
        // Default certificate validation: when Aspire serves the registry over HTTPS with the trusted
        // development certificate, clients must accept it without special handling.
        using var http = new HttpClient();
        string subjects = await http.GetStringAsync(new Uri(new Uri(url!), "subjects"), cancellationToken);

        await Assert.That(subjects).IsEqualTo("[]");
    }

    [Test]
    [Timeout(300_000)]
    public async Task StreamsApplication_ProcessesARecord(CancellationToken cancellationToken)
    {
        await using IDistributedApplicationTestingBuilder builder = await DistributedApplicationTestingBuilder
            .CreateAsync<Projects.Dekaf_Tests_Aspire_Hosting_AppHost>(cancellationToken);
        // Only the broker is under test.
        builder.Resources.Remove(builder.Resources.OfType<DekafSchemaRegistryResource>().Single());

        await using DistributedApplication app = await builder.BuildAsync(cancellationToken);
        await app.StartAsync(cancellationToken);
        await app.ResourceNotifications.WaitForResourceHealthyAsync("messaging", cancellationToken);
        string bootstrapServers = (await app.GetConnectionStringAsync("messaging", cancellationToken))!;

        await using IAdminClient admin = new AdminClientBuilder().WithBootstrapServers(bootstrapServers).Build();
        await admin.CreateTopicsAsync(
            [
                new NewTopic { Name = "input", NumPartitions = 1, ReplicationFactor = 1 },
                new NewTopic { Name = "output", NumPartitions = 1, ReplicationFactor = 1 },
            ],
            cancellationToken: cancellationToken);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(bootstrapServers)
            .BuildAsync(cancellationToken);
        await producer.ProduceAsync("input", "key", "value", cancellationToken);

        var topology = new StreamsBuilder("aspire-streams");
        topology.Stream("input", Serializers.String, Serializers.String)
            .ToTopic("output", Serializers.String, Serializers.String);
        KafkaStreams streams = KafkaStreams.Create(topology.Build())
            .WithBootstrapServers(bootstrapServers)
            .Build();

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task run = streams.RunAsync(stop.Token);
        Task<(string? Key, string Value)> read = ReadFirstAsync(bootstrapServers, "output", stop.Token);
        try
        {
            // An application that the broker rejects ends first; its exception then fails the test.
            if (await Task.WhenAny(run, read) == run)
            {
                await run;
            }

            (string? key, string value) = await read;
            await Assert.That(key).IsEqualTo("key");
            await Assert.That(value).IsEqualTo("value");
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(run, read).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await run;
    }

    private static async Task<(string? Key, string Value)> ReadFirstAsync(
        string bootstrapServers, string topic, CancellationToken cancellationToken)
    {
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(bootstrapServers)
            .WithGroupId("aspire-streams-reader")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .SubscribeTo(topic)
            .BuildAsync(cancellationToken);

        ConsumeResult<string, string> record = await consumer.ConsumeAsync(cancellationToken).FirstAsync(cancellationToken);
        return (record.Key, record.Value);
    }
}
