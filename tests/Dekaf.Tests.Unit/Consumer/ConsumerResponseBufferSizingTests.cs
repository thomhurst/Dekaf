using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Internal;
using Dekaf.Networking;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Consumer;

public sealed class ConsumerResponseBufferSizingTests
{
    [Test]
    public async Task QueuedPrefetchBudget_DoesNotRaiseConfiguredLimit()
    {
        ulong configured = 64UL * 1024 * 1024;

        long effective = KafkaConsumer<string, string>.CalculatePrefetchMaxBytes(configured);

        await Assert.That(effective).IsEqualTo(64L * 1024 * 1024);
    }

    [Test]
    public async Task MaximumPayload_StaticSizing_IncludesOneOversizedPartitionBatch()
    {
        var options = new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            FetchMaxBytes = 50 * 1024 * 1024,
            MaxPartitionFetchBytes = 4 * 1024 * 1024
        };

        int maximumPayload = KafkaConsumer<string, string>
            .CalculateMaximumFetchResponsePayloadBytes(options);

        await Assert.That(maximumPayload).IsEqualTo(54 * 1024 * 1024);
    }

    [Test]
    public async Task MaximumPayload_AdaptiveSizing_UsesConfiguredMaxima()
    {
        var options = new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            FetchMaxBytes = 100 * 1024 * 1024,
            MaxPartitionFetchBytes = 8 * 1024 * 1024,
            EnableAdaptiveFetchSizing = true,
            AdaptiveFetchSizingOptions = new AdaptiveFetchSizingOptions
            {
                InitialFetchMaxBytes = 100 * 1024 * 1024,
                MaxFetchMaxBytes = 200 * 1024 * 1024,
                InitialPartitionFetchBytes = 8 * 1024 * 1024,
                MaxPartitionFetchBytes = 16 * 1024 * 1024
            }
        };

        int maximumPayload = KafkaConsumer<string, string>
            .CalculateMaximumFetchResponsePayloadBytes(options);
        var responsePool = ResponseBufferPool.Create(maximumPayload);

        await Assert.That(maximumPayload).IsEqualTo(216 * 1024 * 1024);
        await Assert.That(responsePool.MaxArrayLength)
            .IsEqualTo(216 * 1024 * 1024 + ResponseBufferPool.ProtocolOverheadBytes);
    }

    [Test]
    [Arguments(512 * 1024, 512 * 1024, 16 * 1024 * 1024)]
    [Arguments(1024 * 1024, 1024 * 1024, 16 * 1024 * 1024)]
    [Arguments(8 * 1024 * 1024, 1024 * 1024, 16 * 1024 * 1024)]
    [Arguments(16 * 1024 * 1024, 1024 * 1024, 16 * 1024 * 1024)]
    [Arguments(32 * 1024 * 1024, 1024 * 1024, 32 * 1024 * 1024)]
    public async Task AdaptiveDefaults_PartitionLimitsIncludeConfiguredSize(
        int configured,
        int expectedMinimum,
        int expectedMaximum)
    {
        var options = new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            MaxPartitionFetchBytes = configured,
            EnableAdaptiveFetchSizing = true
        };

        AdaptiveFetchSizingOptions resolved = KafkaConsumer<string, string>
            .ResolveAdaptiveFetchSizingOptions(options);
        int maximumPayload = KafkaConsumer<string, string>
            .CalculateMaximumFetchResponsePayloadBytes(options);

        await Assert.That(resolved.InitialPartitionFetchBytes).IsEqualTo(configured);
        await Assert.That(resolved.MinPartitionFetchBytes).IsEqualTo(expectedMinimum);
        await Assert.That(resolved.MaxPartitionFetchBytes).IsEqualTo(expectedMaximum);
        await Assert.That(resolved.MinFetchMaxBytes).IsEqualTo(1024 * 1024);
        await Assert.That(resolved.MaxFetchMaxBytes).IsEqualTo(100 * 1024 * 1024);
        await Assert.That(maximumPayload).IsEqualTo(100 * 1024 * 1024 + expectedMaximum);
    }

    [Test]
    [Arguments(512 * 1024, 512 * 1024, 100 * 1024 * 1024)]
    [Arguments(1024 * 1024, 1024 * 1024, 100 * 1024 * 1024)]
    [Arguments(50 * 1024 * 1024, 1024 * 1024, 100 * 1024 * 1024)]
    [Arguments(100 * 1024 * 1024, 1024 * 1024, 100 * 1024 * 1024)]
    [Arguments(200 * 1024 * 1024, 1024 * 1024, 200 * 1024 * 1024)]
    public async Task AdaptiveDefaults_TotalLimitsIncludeConfiguredSize(
        int configured,
        int expectedMinimum,
        int expectedMaximum)
    {
        var options = new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            FetchMaxBytes = configured,
            EnableAdaptiveFetchSizing = true
        };

        AdaptiveFetchSizingOptions resolved = KafkaConsumer<string, string>
            .ResolveAdaptiveFetchSizingOptions(options);
        int maximumPayload = KafkaConsumer<string, string>
            .CalculateMaximumFetchResponsePayloadBytes(options);

        await Assert.That(resolved.InitialFetchMaxBytes).IsEqualTo(configured);
        await Assert.That(resolved.MinFetchMaxBytes).IsEqualTo(expectedMinimum);
        await Assert.That(resolved.MaxFetchMaxBytes).IsEqualTo(expectedMaximum);
        await Assert.That(resolved.MinPartitionFetchBytes).IsEqualTo(1024 * 1024);
        await Assert.That(resolved.MaxPartitionFetchBytes).IsEqualTo(16 * 1024 * 1024);
        await Assert.That(maximumPayload).IsEqualTo(expectedMaximum + 16 * 1024 * 1024);
    }

    [Test]
    public async Task MaximumPayload_NearIntegerLimit_Saturates()
    {
        var options = new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            FetchMaxBytes = int.MaxValue - 10,
            MaxPartitionFetchBytes = 1_024
        };

        int maximumPayload = KafkaConsumer<string, string>
            .CalculateMaximumFetchResponsePayloadBytes(options);

        await Assert.That(maximumPayload).IsEqualTo(int.MaxValue);
    }

    [Test]
    public async Task ConsumerInfrastructure_SizesResponsePoolForAdaptiveConnectionCeiling()
    {
        var options = new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092", "localhost:9093"],
            ConnectionsPerBroker = 1,
            MaxConnectionsPerBroker = 4,
            EnableAdaptiveConnections = true,
            PrefetchPipelineDepth = 3
        };
        await using var consumer = new KafkaConsumer<string, string>(
            options,
            Serializers.String,
            Serializers.String);

        ConnectionPool connectionPool = GetField<ConnectionPool>(consumer, "_connectionPool");
        ResponseBufferPool responsePool = GetField<ResponseBufferPool>(connectionPool, "_responseBufferPool");

        int expectedWorkingSet = PoolSizing.ForConsumerResponseBuffers(
            options.BootstrapServers.Count,
            options.PrefetchPipelineDepth,
            options.MaxConnectionsPerBroker);

        await Assert.That(responsePool.ManagedArraysPerBucket).IsEqualTo(expectedWorkingSet);
        await Assert.That(responsePool.MaxRetainedNativeBuffers).IsEqualTo(expectedWorkingSet);
    }

    private static T GetField<T>(object target, string name)
    {
        return (T)(target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(target)!);
    }
}
