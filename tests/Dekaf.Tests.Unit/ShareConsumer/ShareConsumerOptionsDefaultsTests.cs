using Dekaf.Networking;
using Dekaf.ShareConsumer;

namespace Dekaf.Tests.Unit.ShareConsumer;

public sealed class ShareConsumerOptionsDefaultsTests
{
    private static ShareConsumerOptions CreateOptions()
    {
        return new()
        {
            BootstrapServers = ["localhost:9092"],
            GroupId = "share-group"
        };
    }

    [Test]
    public async Task ReconnectBackoffMs_DefaultsTo_50()
    {
        ShareConsumerOptions options = CreateOptions();
        await Assert.That(options.ReconnectBackoffMs).IsEqualTo(50);
    }

    [Test]
    public async Task RetryBackoff_DefaultsTo_100And1000()
    {
        ShareConsumerOptions options = CreateOptions();
        await Assert.That(options.RetryBackoffMs).IsEqualTo(100);
        await Assert.That(options.RetryBackoffMaxMs).IsEqualTo(1000);
    }

    [Test]
    public async Task ReconnectBackoffMaxMs_DefaultsTo_1000()
    {
        ShareConsumerOptions options = CreateOptions();
        await Assert.That(options.ReconnectBackoffMaxMs).IsEqualTo(1000);
    }

    [Test]
    public async Task ConnectionsMaxIdleMs_DefaultsTo_540000()
    {
        ShareConsumerOptions options = CreateOptions();
        await Assert.That(options.ConnectionsMaxIdleMs).IsEqualTo(ConnectionOptions.DefaultConnectionsMaxIdleMs);
    }

    [Test]
    public async Task ClientDnsLookup_DefaultsTo_UseAllDnsIps()
    {
        ShareConsumerOptions options = CreateOptions();
        await Assert.That(options.ClientDnsLookup).IsEqualTo(ClientDnsLookup.UseAllDnsIps);
    }

    [Test]
    public async Task AcknowledgementMode_DefaultsTo_Implicit()
    {
        ShareConsumerOptions options = CreateOptions();
        await Assert.That(options.AcknowledgementMode).IsEqualTo(ShareAcknowledgementMode.Implicit);
    }

    [Test]
    public async Task ShareAcquireMode_DefaultsTo_BatchOptimized()
    {
        ShareConsumerOptions options = CreateOptions();
        await Assert.That(options.ShareAcquireMode).IsEqualTo(ShareAcquireMode.BatchOptimized);
    }
}
