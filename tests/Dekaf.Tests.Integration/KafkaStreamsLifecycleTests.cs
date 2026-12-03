using Dekaf.Serialization;
using Dekaf.Streams;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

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

    [Test]
    public async Task RunAsync_WhenSecondThreadConstructionFails_StopsFirstThreadBeforeReportingFailure()
    {
        var builder = new StreamsBuilder("app");
        builder.Stream("events", Serializers.String, Serializers.String);
        var failure = new InvalidOperationException("Second thread construction failed.");
        using var logs = new CapturingLoggerProvider();
        using var factory = new FailingThreadLoggerFactory(logs, failure);
        KafkaStreams streams = KafkaStreams.Create(builder.Build())
            .WithBootstrapServers("127.0.0.1:1")
            .WithLoggerFactory(factory)
            .WithThreads(2)
            .Build();

        InvalidOperationException? error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => streams.RunAsync(CancellationToken.None));

        await Assert.That(error).IsSameReferenceAs(failure);
        await Assert.That(streams.State).IsEqualTo(KafkaStreamsState.Failed);
        await Assert.That(logs.Entries.Any(entry => entry.EventId.Name == "LogStopped")).IsTrue();
        await Assert.That(logs.Entries.Any(entry => entry.EventId.Name == "LogThreadFailed")).IsFalse();
    }

    private sealed class FailingThreadLoggerFactory(CapturingLoggerProvider logs, Exception failure) : ILoggerFactory
    {
        private int _threadCount;

        public ILogger CreateLogger(string categoryName)
        {
            if (!categoryName.EndsWith(".StreamThread", StringComparison.Ordinal))
            {
                return NullLogger.Instance;
            }

            return ++_threadCount == 1 ? logs.CreateLogger(categoryName) : throw failure;
        }

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }
    }
}
