using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Serialization;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Dekaf.Tests.Unit.Metadata;

public sealed class MetadataRefreshIntervalTests
{
    private const long MaximumTicks = (uint.MaxValue - 1L) * TimeSpan.TicksPerMillisecond;

    private static readonly string[] s_bootstrapServers = ["localhost:9092"];

    private static readonly Func<MetadataOptions, ILoggerFactory?, IAsyncDisposable>[] s_clientConstructors =
    [
        static (metadataOptions, loggerFactory) => new KafkaProducer<string, string>(
            new ProducerOptions { BootstrapServers = s_bootstrapServers },
            Serializers.String, Serializers.String, loggerFactory, metadataOptions),
        static (metadataOptions, loggerFactory) => new KafkaConsumer<string, string>(
            new ConsumerOptions { BootstrapServers = s_bootstrapServers },
            Serializers.String, Serializers.String, loggerFactory, metadataOptions),
        static (metadataOptions, loggerFactory) => new AdminClient(
            new AdminClientOptions { BootstrapServers = s_bootstrapServers }, loggerFactory, metadataOptions)
    ];

    [Test]
    [Arguments(TimeSpan.TicksPerMillisecond, true)]
    [Arguments(MaximumTicks, true)]
    [Arguments(0L, false)]
    [Arguments(MaximumTicks + 1, false)]
    public async Task Constructor_UsableInterval_IsAccepted(long ticks, bool enableBackgroundRefresh)
    {
        MetadataOptions options = CreateOptions(ticks, enableBackgroundRefresh);

        await using MetadataManager manager = CreateManager(options);
        foreach (Func<MetadataOptions, ILoggerFactory?, IAsyncDisposable> constructor in s_clientConstructors)
        {
            await using IAsyncDisposable client = constructor(options, null);
        }
    }

    [Test]
    [Arguments(-TimeSpan.TicksPerMillisecond)] // Timeout.InfiniteTimeSpan
    [Arguments(0L)]
    [Arguments(TimeSpan.TicksPerMillisecond - 1)]
    [Arguments(MaximumTicks + 1)]
    [Arguments(60 * TimeSpan.TicksPerDay)]
    public async Task Constructor_OutOfRangeWithBackgroundRefresh_ThrowsBeforeCreatingConnectionPool(long ticks)
    {
        MetadataOptions options = CreateOptions(ticks, enableBackgroundRefresh: true);
        ILoggerFactory loggerFactory = Substitute.For<ILoggerFactory>();

        await AssertRejectedAsync(() => CreateManager(options));
        foreach (Func<MetadataOptions, ILoggerFactory?, IAsyncDisposable> constructor in s_clientConstructors)
        {
            await AssertRejectedAsync(() => constructor(options, loggerFactory));
        }

        // The pool creates its logger in its constructor, so no logger means no pool was left running.
        loggerFactory.DidNotReceive().CreateLogger(typeof(ConnectionPool).FullName!);
    }

    private static async Task AssertRejectedAsync(Func<object> constructor)
    {
        ArgumentOutOfRangeException? exception = await Assert.That(constructor).Throws<ArgumentOutOfRangeException>();
        await Assert.That(exception!.ParamName).IsEqualTo(nameof(MetadataOptions.MetadataRefreshInterval));
    }

    private static MetadataManager CreateManager(MetadataOptions options)
    {
        return new MetadataManager(Substitute.For<IConnectionPool>(), s_bootstrapServers, options);
    }

    private static MetadataOptions CreateOptions(long ticks, bool enableBackgroundRefresh)
    {
        return new MetadataOptions
        {
            MetadataRefreshInterval = TimeSpan.FromTicks(ticks),
            EnableBackgroundRefresh = enableBackgroundRefresh
        };
    }
}
