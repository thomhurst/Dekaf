using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol.Records;
using Dekaf.Security.Sasl;

namespace Dekaf.Tests.Unit.Producer;

public class ProducerOptionsDefaultsTests
{
    private static ProducerOptions CreateOptions()
    {
        return new()
        {
            BootstrapServers = ["localhost:9092"]
        };
    }

    [Test]
    public async Task ClientId_DefaultsTo_DekafProducer()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.ClientId).IsEqualTo("dekaf-producer");
    }

    [Test]
    public async Task Acks_DefaultsTo_All()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.Acks).IsEqualTo(Acks.All);
    }

    [Test]
    public async Task RequestTimeoutMs_DefaultsTo_15000()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.RequestTimeoutMs).IsEqualTo(15000);
    }

    [Test]
    public async Task ResponseTimeoutMs_DefaultsTo_RequestTimeoutMs()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.ResponseTimeoutMs).IsNull();
        await Assert.That(options.EffectiveResponseTimeoutMs).IsEqualTo(options.RequestTimeoutMs);
    }

    [Test]
    public async Task ReconnectBackoffMs_DefaultsTo_50()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.ReconnectBackoffMs).IsEqualTo(50);
    }

    [Test]
    public async Task ReconnectBackoffMaxMs_DefaultsTo_1000()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.ReconnectBackoffMaxMs).IsEqualTo(1000);
    }

    [Test]
    public async Task ConnectionsMaxIdleMs_DefaultsTo_540000()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.ConnectionsMaxIdleMs).IsEqualTo(ConnectionOptions.DefaultConnectionsMaxIdleMs);
    }

    [Test]
    public async Task ConnectionTimeoutMax_WithoutExplicitMaximum_FollowsInitialTimeout()
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ConnectionTimeout = TimeSpan.FromSeconds(7)
        };

        await Assert.That(options.ConnectionTimeoutMax).IsEqualTo(TimeSpan.FromSeconds(7));
    }

    [Test]
    public async Task LingerMs_DefaultsTo_0()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.LingerMs).IsEqualTo(0);
    }

    [Test]
    public async Task BatchSize_DefaultsTo_1MB()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.BatchSize).IsEqualTo(1048576);
    }

    [Test]
    public async Task BufferMemory_DefaultsTo_256MB()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.BufferMemory).IsEqualTo(256UL * 1024 * 1024);
    }

    [Test]
    public async Task CompressionType_DefaultsTo_None()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.CompressionType).IsEqualTo(CompressionType.None);
    }

    [Test]
    public async Task MaxInFlightRequestsPerConnection_DefaultsTo_5()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.MaxInFlightRequestsPerConnection).IsEqualTo(5);
    }

    [Test]
    public async Task Retries_DefaultsTo_IntMaxValue()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.Retries).IsEqualTo(int.MaxValue);
    }

    [Test]
    public async Task RetryBackoffMs_DefaultsTo_100()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.RetryBackoffMs).IsEqualTo(100);
    }

    [Test]
    public async Task RetryBackoffMaxMs_DefaultsTo_1000()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.RetryBackoffMaxMs).IsEqualTo(1000);
    }

    [Test]
    public async Task DeliveryTimeoutMs_DefaultsTo_120000()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.DeliveryTimeoutMs).IsEqualTo(120000);
    }

    [Test]
    public async Task TransactionalId_DefaultsTo_Null()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.TransactionalId).IsNull();
    }

    [Test]
    public async Task TransactionTimeoutMs_DefaultsTo_60000()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.TransactionTimeoutMs).IsEqualTo(60000);
    }

    [Test]
    public async Task CloseTimeoutMs_DefaultsTo_30000()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.CloseTimeoutMs).IsEqualTo(30000);
    }

    [Test]
    public async Task MaxRequestSize_DefaultsTo_1MB()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.MaxRequestSize).IsEqualTo(1048576);
    }

    [Test]
    public async Task MaxConnectionsPerBroker_DefaultsTo_3()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.MaxConnectionsPerBroker).IsEqualTo(3);
    }

    [Test]
    public async Task Partitioner_DefaultsTo_Default()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.Partitioner).IsEqualTo(PartitionerType.Default);
    }

    [Test]
    public async Task EnableAdaptivePartitioning_DefaultsTo_True()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.EnableAdaptivePartitioning).IsTrue();
    }

    [Test]
    public async Task PartitionerAvailabilityTimeoutMs_DefaultsTo_0()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.PartitionerAvailabilityTimeoutMs).IsEqualTo(0);
    }

    [Test]
    public async Task IgnorePartitionerKeys_DefaultsTo_False()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.IgnorePartitionerKeys).IsFalse();
    }

    [Test]
    public async Task RackAwarePartitioning_DefaultsToDisabledWithoutClientRack()
    {
        ProducerOptions options = CreateOptions();

        await Assert.That(options.EnableRackAwarePartitioning).IsFalse();
        await Assert.That(options.ClientRack).IsNull();
    }

    [Test]
    public async Task UseTls_DefaultsTo_False()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.UseTls).IsFalse();
    }

    [Test]
    public async Task SaslMechanism_DefaultsTo_None()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.SaslMechanism).IsEqualTo(SaslMechanism.None);
    }

    [Test]
    public async Task ArenaCapacity_DefaultsTo_0()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.ArenaCapacity).IsEqualTo(0);
    }

    [Test]
    public async Task InitialBatchRecordCapacity_DefaultsTo_0()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.InitialBatchRecordCapacity).IsEqualTo(0);
    }

    [Test]
    public async Task BufferMemoryAllocationStrategy_DefaultsTo_Full()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.BufferMemoryAllocationStrategy)
            .IsEqualTo(BufferMemoryAllocationStrategy.Full);
    }

    [Test]
    public async Task ValueTaskSourcePoolSize_DefaultsTo_0_AutoCalculate()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.ValueTaskSourcePoolSize).IsEqualTo(0);
    }

    [Test]
    public async Task ConnectionsPerBroker_DefaultsTo_1()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.ConnectionsPerBroker).IsEqualTo(1);
    }

    [Test]
    public async Task SaslUsername_DefaultsTo_Null()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.SaslUsername).IsNull();
    }

    [Test]
    public async Task SaslPassword_DefaultsTo_Null()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.SaslPassword).IsNull();
    }

    [Test]
    public async Task TlsConfig_DefaultsTo_Null()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.TlsConfig).IsNull();
    }

    [Test]
    public async Task MaxBlockMs_DefaultsTo_60000()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.MaxBlockMs).IsEqualTo(60000);
    }

    [Test]
    public async Task TopicMetadataPropagationTimeoutMs_DefaultsToNull_AndRejectsNegative()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.TopicMetadataPropagationTimeoutMs).IsNull();
        await Assert.That(() => new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            TopicMetadataPropagationTimeoutMs = -1
        }).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task SocketSendBufferBytes_DefaultsTo_0()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.SocketSendBufferBytes).IsEqualTo(0);
    }

    [Test]
    public async Task SocketReceiveBufferBytes_DefaultsTo_0()
    {
        ProducerOptions options = CreateOptions();
        await Assert.That(options.SocketReceiveBufferBytes).IsEqualTo(0);
    }
}
