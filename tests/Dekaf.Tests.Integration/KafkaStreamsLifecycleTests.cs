using Dekaf.Serialization;
using Dekaf.Streams;

namespace Dekaf.Tests.Integration;

[Category("Streams")]
public sealed class KafkaStreamsLifecycleTests
{
    [Test]
    public async Task RunAsync_WhenClientConfigurationThrows_ReportsFailed()
    {
        var builder = new StreamsBuilder("app");
        builder.Stream("events", Serializers.String, Serializers.String);
        var failure = new InvalidOperationException("Client configuration failed.");
        KafkaStreams streams = KafkaStreams.Create(builder.Build())
            .WithBootstrapServers("localhost:9092")
            .ConfigureClient(_ => throw failure)
            .Build();

        InvalidOperationException? error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => streams.RunAsync(CancellationToken.None));

        await Assert.That(error).IsSameReferenceAs(failure);
        await Assert.That(streams.State).IsEqualTo(KafkaStreamsState.Failed);
    }
}
