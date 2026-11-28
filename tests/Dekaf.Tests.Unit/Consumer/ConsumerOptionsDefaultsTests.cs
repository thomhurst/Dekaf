using Dekaf.Consumer;
using Dekaf.Networking;
using Dekaf.Protocol.Messages;
using Dekaf.Security.Sasl;

namespace Dekaf.Tests.Unit.Consumer;

public class ConsumerOptionsDefaultsTests
{
    private static ConsumerOptions CreateOptions()
    {
        return new()
        {
            BootstrapServers = ["localhost:9092"]
        };
    }

    [Test]
    public async Task ClientId_DefaultsTo_DekafConsumer()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.ClientId).IsEqualTo("dekaf-consumer");
    }

    [Test]
    public async Task GroupId_DefaultsTo_Null()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.GroupId).IsNull();
    }

    [Test]
    public async Task GroupInstanceId_DefaultsTo_Null()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.GroupInstanceId).IsNull();
    }

    [Test]
    public async Task OffsetCommitMode_DefaultsTo_Auto()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.OffsetCommitMode).IsEqualTo(OffsetCommitMode.Auto);
    }

    [Test]
    public async Task AutoCommitIntervalMs_DefaultsTo_5000()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.AutoCommitIntervalMs).IsEqualTo(5000);
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    public async Task AutoCommitIntervalMs_LessThanOne_ThrowsArgumentOutOfRangeException(int milliseconds)
    {
        await Assert.That(() => new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            AutoCommitIntervalMs = milliseconds
        }).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task AutoOffsetReset_DefaultsTo_Latest()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.AutoOffsetReset).IsEqualTo(AutoOffsetReset.Latest);
    }

    [Test]
    public async Task AutoOffsetResetDuration_DefaultsTo_Null()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.AutoOffsetResetDuration).IsNull();
    }

    [Test]
    public async Task AutoOffsetResetNewPartitions_DefaultsTo_Null()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.AutoOffsetResetNewPartitions).IsNull();
        await Assert.That(options.AutoOffsetResetNewPartitionsDuration).IsNull();
    }

    [Test]
    public async Task FetchMinBytes_DefaultsTo_1()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.FetchMinBytes).IsEqualTo(1);
    }

    [Test]
    public async Task FetchMaxBytes_DefaultsTo_50MB()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.FetchMaxBytes).IsEqualTo(52428800);
    }

    [Test]
    public async Task FetchBufferMemoryBytes_DefaultsTo_100MiB()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.FetchBufferMemoryBytes).IsEqualTo(100L * 1024 * 1024);
    }

    [Test]
    public async Task MaxPartitionFetchBytes_DefaultsTo_1MB()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.MaxPartitionFetchBytes).IsEqualTo(1048576);
    }

    [Test]
    public async Task FetchMaxWaitMs_DefaultsTo_200()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.FetchMaxWaitMs).IsEqualTo(200);
    }

    [Test]
    public async Task EnableFetchSessions_DefaultsTo_True()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.EnableFetchSessions).IsTrue();
    }

    [Test]
    public async Task MaxPollRecords_DefaultsTo_500()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.MaxPollRecords).IsEqualTo(500);
    }

    [Test]
    public async Task MaxPollIntervalMs_DefaultsTo_300000()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.MaxPollIntervalMs).IsEqualTo(300000);
    }

    [Test]
    public async Task SessionTimeoutMs_DefaultsTo_45000()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.SessionTimeoutMs).IsEqualTo(45000);
    }

    [Test]
    public async Task HeartbeatIntervalMs_DefaultsTo_3000()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.HeartbeatIntervalMs).IsEqualTo(3000);
    }

    [Test]
    public async Task RebalanceTimeoutMs_DefaultsTo_60000()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.RebalanceTimeoutMs).IsEqualTo(60000);
    }

    [Test]
    public async Task IsolationLevel_DefaultsTo_ReadUncommitted()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.IsolationLevel).IsEqualTo(IsolationLevel.ReadUncommitted);
    }

    [Test]
    public async Task RequestTimeoutMs_DefaultsTo_30000()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.RequestTimeoutMs).IsEqualTo(30000);
    }

    [Test]
    public async Task DefaultApiTimeoutMs_DefaultsTo_60000()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.DefaultApiTimeoutMs).IsEqualTo(60000);
    }

    [Test]
    public async Task RetryBackoff_DefaultsTo_100And1000()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.RetryBackoffMs).IsEqualTo(100);
        await Assert.That(options.RetryBackoffMaxMs).IsEqualTo(1000);
    }

    [Test]
    public async Task ReconnectBackoffMs_DefaultsTo_50()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.ReconnectBackoffMs).IsEqualTo(50);
    }

    [Test]
    public async Task ReconnectBackoffMaxMs_DefaultsTo_1000()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.ReconnectBackoffMaxMs).IsEqualTo(1000);
    }

    [Test]
    public async Task ConnectionsMaxIdleMs_DefaultsTo_540000()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.ConnectionsMaxIdleMs).IsEqualTo(ConnectionOptions.DefaultConnectionsMaxIdleMs);
    }

    [Test]
    public async Task ConnectionTimeoutMax_WithoutExplicitMaximum_FollowsInitialTimeout()
    {
        var options = new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ConnectionTimeout = TimeSpan.FromSeconds(7)
        };

        await Assert.That(options.ConnectionTimeoutMax).IsEqualTo(TimeSpan.FromSeconds(7));
    }

    [Test]
    public async Task CheckCrcs_DefaultsTo_True()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.CheckCrcs).IsTrue();
    }

    [Test]
    public async Task UseTls_DefaultsTo_False()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.UseTls).IsFalse();
    }

    [Test]
    public async Task TlsConfig_DefaultsTo_Null()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.TlsConfig).IsNull();
    }

    [Test]
    public async Task SaslMechanism_DefaultsTo_None()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.SaslMechanism).IsEqualTo(SaslMechanism.None);
    }

    [Test]
    public async Task SaslUsername_DefaultsTo_Null()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.SaslUsername).IsNull();
    }

    [Test]
    public async Task SaslPassword_DefaultsTo_Null()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.SaslPassword).IsNull();
    }

    [Test]
    public async Task RebalanceListener_DefaultsTo_Null()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.RebalanceListener).IsNull();
    }

    [Test]
    public async Task ConsumerAwareRebalanceListener_DefaultsTo_Null()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.ConsumerAwareRebalanceListener).IsNull();
    }

    [Test]
    public async Task SocketSendBufferBytes_DefaultsTo_0()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.SocketSendBufferBytes).IsEqualTo(0);
    }

    [Test]
    public async Task SocketReceiveBufferBytes_DefaultsTo_0()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.SocketReceiveBufferBytes).IsEqualTo(0);
    }

    [Test]
    public async Task QueuedMinMessages_DefaultsTo_100000()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.QueuedMinMessages).IsEqualTo(100000);
    }

    [Test]
    public async Task QueuedMaxMessagesKbytes_DefaultsTo_65536()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.QueuedMaxMessagesKbytes).IsEqualTo(65536);
    }

    [Test]
    public async Task EnablePartitionEof_DefaultsTo_False()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.EnablePartitionEof).IsFalse();
    }

    [Test]
    public async Task ConnectionsPerBroker_DefaultsTo_2()
    {
        ConsumerOptions options = CreateOptions();
        await Assert.That(options.ConnectionsPerBroker).IsEqualTo(2);
    }
}
