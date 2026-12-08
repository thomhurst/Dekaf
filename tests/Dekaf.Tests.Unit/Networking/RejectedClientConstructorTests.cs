using System.Runtime.CompilerServices;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dekaf.Tests.Unit.Networking;

/// <summary>
/// A client constructor that throws gives the caller nothing to dispose, so it must not leave a
/// running timer. A timer keeps its connection pool alive, and the pool keeps its logger factory
/// alive. These tests check that the logger factory can be collected, because
/// <see cref="Timer.ActiveCount"/> also counts the timers of tests that run in parallel.
/// </summary>
public sealed class RejectedClientConstructorTests
{
    private static readonly string[] s_validServers = ["localhost:9092"];
    private static readonly string[] s_invalidServers = ["localhost:abc"];

    public enum Client
    {
        Producer,
        Consumer,
        ShareConsumer,
        Admin,
        Shared
    }

    [Test]
    [MatrixDataSource]
    public async Task InvalidBootstrapServer_LeavesNoTimerRunning(
        [Matrix(Client.Producer, Client.Consumer, Client.ShareConsumer, Client.Admin, Client.Shared)] Client client)
    {
        await AssertRejectedWithoutLeakAsync<ArgumentException>(
            loggerFactory => Create(client, s_invalidServers, bootstrapResolveTimeoutMs: 0, loggerFactory));
    }

    [Test]
    [MatrixDataSource]
    public async Task NegativeBootstrapResolveTimeout_LeavesNoTimerRunning(
        [Matrix(Client.Producer, Client.Consumer, Client.ShareConsumer, Client.Admin, Client.Shared)] Client client)
    {
        await AssertRejectedWithoutLeakAsync<ArgumentOutOfRangeException>(
            loggerFactory => Create(client, s_validServers, bootstrapResolveTimeoutMs: -1, loggerFactory));
    }

    [Test]
    public async Task ConsumerOptionCheckedAfterInfrastructure_LeavesNoTimerRunning()
    {
        await AssertRejectedWithoutLeakAsync<ArgumentOutOfRangeException>(
            static loggerFactory => new KafkaConsumer<string, string>(
                new ConsumerOptions { BootstrapServers = s_validServers, MaxPollRecords = 0 },
                Serializers.String,
                Serializers.String,
                loggerFactory));
    }

    private static object Create(
        Client client,
        string[] bootstrapServers,
        int bootstrapResolveTimeoutMs,
        ILoggerFactory loggerFactory)
    {
        return client switch
        {
            Client.Producer => new KafkaProducer<string, string>(
                new ProducerOptions
                {
                    BootstrapServers = bootstrapServers,
                    BootstrapResolveTimeoutMs = bootstrapResolveTimeoutMs
                },
                Serializers.String,
                Serializers.String,
                loggerFactory),
            Client.Consumer => new KafkaConsumer<string, string>(
                new ConsumerOptions
                {
                    BootstrapServers = bootstrapServers,
                    BootstrapResolveTimeoutMs = bootstrapResolveTimeoutMs
                },
                Serializers.String,
                Serializers.String,
                loggerFactory),
            Client.ShareConsumer => new KafkaShareConsumer<string, string>(
                new ShareConsumerOptions
                {
                    BootstrapServers = bootstrapServers,
                    GroupId = "group",
                    BootstrapResolveTimeoutMs = bootstrapResolveTimeoutMs
                },
                Serializers.String,
                Serializers.String,
                loggerFactory),
            Client.Admin => new AdminClient(
                new AdminClientOptions
                {
                    BootstrapServers = bootstrapServers,
                    BootstrapResolveTimeoutMs = bootstrapResolveTimeoutMs
                },
                loggerFactory),
            Client.Shared => KafkaClientInfrastructure.Create(
                new KafkaClientOptions
                {
                    BootstrapServers = bootstrapServers,
                    BootstrapResolveTimeoutMs = bootstrapResolveTimeoutMs,
                    LoggerFactory = loggerFactory
                }),
            _ => throw new ArgumentOutOfRangeException(nameof(client), client, null)
        };
    }

    private static async Task AssertRejectedWithoutLeakAsync<TException>(Func<ILoggerFactory, object> constructor)
        where TException : Exception
    {
        (WeakReference loggerFactory, Type? exceptionType) = RunRejectedConstructor(constructor);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        await Assert.That(exceptionType).IsEqualTo(typeof(TException));
        await Assert.That(loggerFactory.IsAlive).IsFalse();
    }

    // Not inlined, so that no stack slot of the test keeps the logger factory alive.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference LoggerFactory, Type? ExceptionType) RunRejectedConstructor(
        Func<ILoggerFactory, object> constructor)
    {
        var loggerFactory = new CollectibleLoggerFactory();
        Type? exceptionType = null;
        try
        {
            _ = constructor(loggerFactory);
        }
        catch (Exception exception)
        {
            exceptionType = exception.GetType();
        }

        return (new WeakReference(loggerFactory), exceptionType);
    }

    private sealed class CollectibleLoggerFactory : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName)
        {
            return NullLogger.Instance;
        }

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }
    }
}
