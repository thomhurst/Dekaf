using Dekaf.Serialization;
using Dekaf.Streams;
using Dekaf.Streams.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Dekaf.Tests.Unit.Streams;

public sealed class StreamsHostingTests
{
    [Test]
    public async Task AddDekafStreams_RegistersEachApplicationAndOneHostedService()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new Marker("orders"));
        services.AddDekafStreams(
            "orders-app",
            (provider, topology) => topology
                .Stream(provider.GetRequiredService<Marker>().Topic, Serializers.String, Serializers.String)
                .ToTopic("orders-out", Serializers.String, Serializers.String),
            static (_, streams) => streams.WithBootstrapServers("localhost:9092"));
        services.AddDekafStreams(
            "payments-app",
            static topology => topology.Stream("payments", Serializers.String, Serializers.String)
                .ToTopic("payments-out", Serializers.String, Serializers.String),
            static streams => streams.WithBootstrapServers("localhost:9092").WithThreads(2));

        await using ServiceProvider provider = services.BuildServiceProvider();
        KafkaStreams[] applications = provider.GetServices<KafkaStreams>().ToArray();
        await Assert.That(applications.Length).IsEqualTo(2);
        await Assert.That(applications.All(static application => application.State == KafkaStreamsState.Created)).IsTrue();
        await Assert.That(provider.GetServices<IHostedService>().Count()).IsEqualTo(1);
    }

    [Test]
    public async Task KafkaStreamsBuilder_ValidatesItsSettings()
    {
        var builder = new StreamsBuilder("app");
        builder.Stream("in", Serializers.String, Serializers.String).ToTopic("out", Serializers.String, Serializers.String);
        Topology topology = builder.Build();

        await Assert.That(() => KafkaStreams.Create(topology).Build()).Throws<InvalidOperationException>();
        await Assert.That(() => KafkaStreams.Create(topology).WithThreads(0)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => KafkaStreams.Create(topology).WithCommitInterval(TimeSpan.Zero)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => KafkaStreams.Create(topology).WithPersistentState("state", null!)).Throws<ArgumentNullException>();
        await Assert.That(() => KafkaStreams.Create(null!)).Throws<ArgumentNullException>();

        KafkaStreams streams = KafkaStreams.Create(topology)
            .WithBootstrapServers("localhost:9092")
            .WithProcessingGuarantee(ProcessingGuarantee.AtLeastOnce)
            .WithInstanceId("instance-1")
            .Build();
        await Assert.That(streams.State).IsEqualTo(KafkaStreamsState.Created);
    }

    [Test]
    [Arguments(0)]
    [Arguments(TimeSpan.TicksPerMillisecond - 1)]
    [Arguments(int.MaxValue * TimeSpan.TicksPerMillisecond + 1)]
    [Arguments(long.MaxValue)]
    public async Task KafkaStreamsBuilder_RejectsTransactionTimeoutOutsideTheValidRange(long ticks)
    {
        KafkaStreamsBuilder builder = CreateStreamsBuilder();

        ArgumentOutOfRangeException? exception = await Assert.That(() => builder.WithTransactionTimeout(TimeSpan.FromTicks(ticks)))
            .Throws<ArgumentOutOfRangeException>();

        await Assert.That(exception!.ParamName).IsEqualTo("timeout");
        await Assert.That(exception.Message).Contains("from 1 to 2147483647 milliseconds");
    }

    [Test]
    [Arguments(1)]
    [Arguments(int.MaxValue)]
    public async Task KafkaStreamsBuilder_AcceptsTransactionTimeoutAtTheLimits(int milliseconds)
    {
        TimeSpan timeout = TimeSpan.FromMilliseconds(milliseconds);
        KafkaStreamsBuilder builder = CreateStreamsBuilder()
            .WithCommitInterval(TimeSpan.FromMilliseconds(1))
            .WithTransactionTimeout(timeout);

        await Assert.That(builder.Build().State).IsEqualTo(KafkaStreamsState.Created);

        // StreamThread passes the value to this builder at startup, so the two ranges must match.
        ProducerBuilder<string, string> producer = Kafka.CreateProducer<string, string>();
        await Assert.That(() => producer.WithTransactionTimeout(timeout)).ThrowsNothing();
    }

    [Test]
    [Arguments(10_001, null)]
    [Arguments(5_001, 5_000)]
    public async Task KafkaStreamsBuilder_ExactlyOnce_RejectsCommitIntervalLongerThanTransactionTimeout(
        int commitIntervalMs, int? transactionTimeoutMs)
    {
        TimeSpan commitInterval = TimeSpan.FromMilliseconds(commitIntervalMs);
        TimeSpan transactionTimeout = TimeSpan.FromMilliseconds(transactionTimeoutMs ?? 10_000);

        KafkaStreamsBuilder intervalFirst = CreateStreamsBuilder().WithCommitInterval(commitInterval);
        KafkaStreamsBuilder timeoutFirst = CreateStreamsBuilder();
        if (transactionTimeoutMs is not null)
        {
            intervalFirst.WithTransactionTimeout(transactionTimeout);
            timeoutFirst.WithTransactionTimeout(transactionTimeout);
        }

        timeoutFirst.WithCommitInterval(commitInterval);

        foreach (KafkaStreamsBuilder builder in new[] { intervalFirst, timeoutFirst })
        {
            InvalidOperationException? exception = await Assert.That(() => builder.Build()).Throws<InvalidOperationException>();
            await Assert.That(exception!.Message).Contains(nameof(KafkaStreamsBuilder.WithCommitInterval));
            await Assert.That(exception.Message).Contains(nameof(KafkaStreamsBuilder.WithTransactionTimeout));
            await Assert.That(exception.Message).Contains(commitInterval.ToString());
            await Assert.That(exception.Message).Contains(transactionTimeout.ToString());
        }
    }

    [Test]
    [Arguments(ProcessingGuarantee.ExactlyOnce, 10_000, null)]
    [Arguments(ProcessingGuarantee.ExactlyOnce, 9_999, null)]
    [Arguments(ProcessingGuarantee.ExactlyOnce, 30_000, 30_000)]
    [Arguments(ProcessingGuarantee.ExactlyOnce, 30_000, 60_000)]
    [Arguments(ProcessingGuarantee.AtLeastOnce, 30_000, null)]
    [Arguments(ProcessingGuarantee.AtLeastOnce, 30_000, 5_000)]
    public async Task KafkaStreamsBuilder_AcceptsCompatibleCommitInterval(
        ProcessingGuarantee guarantee, int commitIntervalMs, int? transactionTimeoutMs)
    {
        // The interval is set first, so it is longer than the default timeout until the next call in some cases.
        KafkaStreamsBuilder builder = CreateStreamsBuilder()
            .WithCommitInterval(TimeSpan.FromMilliseconds(commitIntervalMs))
            .WithProcessingGuarantee(guarantee);
        if (transactionTimeoutMs is { } timeoutMs)
        {
            builder.WithTransactionTimeout(TimeSpan.FromMilliseconds(timeoutMs));
        }

        await Assert.That(builder.Build().State).IsEqualTo(KafkaStreamsState.Created);
    }

    [Test]
    public async Task HostedService_StopsTheOtherApplicationsAndReportsTheFailure()
    {
        var failure = new TaskCompletionSource();
        bool healthyStopped = false;

        async Task Healthy(CancellationToken stop)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, stop);
            }
            catch (OperationCanceledException)
            {
                healthyStopped = true;
            }
        }

        Task run = KafkaStreamsHostedService.RunAllAsync([Healthy, _ => failure.Task], CancellationToken.None);
        await Assert.That(run.IsCompleted).IsFalse();

        failure.SetException(new StreamsException("failed"));
        await Assert.That(async () => await run).Throws<StreamsException>();
        await Assert.That(healthyStopped).IsTrue();

        // A normal host shutdown stops everything without an error.
        using var shutdown = new CancellationTokenSource();
        Task stopping = KafkaStreamsHostedService.RunAllAsync([Healthy, Healthy], shutdown.Token);
        await shutdown.CancelAsync();
        await stopping;
    }

    private static KafkaStreamsBuilder CreateStreamsBuilder()
    {
        var builder = new StreamsBuilder("app");
        builder.Stream("in", Serializers.String, Serializers.String).ToTopic("out", Serializers.String, Serializers.String);
        return KafkaStreams.Create(builder.Build()).WithBootstrapServers("localhost:9092");
    }

    private sealed record Marker(string Topic);
}
