using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Extensions.DependencyInjection;
using Dekaf.ShareConsumer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Dekaf.Tests.Unit.Extensions;

/// <summary>
/// The decompressed batch limit reaches the client from typed options and from configuration.
/// </summary>
public sealed class MaxDecompressedBatchBytesRegistrationTests
{
    private const string BootstrapServer = "localhost:9092";
    private const int Limit = 8 * 1024 * 1024;

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Consumer_Limit_IsBound(bool useTypedOptions)
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder => _ = useTypedOptions
            ? builder.AddConsumer<string, string>(new ConsumerOptions
            {
                BootstrapServers = [BootstrapServer],
                GroupId = "group",
                MaxDecompressedBatchBytes = Limit
            })
            : builder.AddConsumer<string, string>(Configuration()));
        await using ServiceProvider provider = services.BuildServiceProvider();

        var options = (ConsumerOptions)GetOptions(provider.GetRequiredService<IKafkaConsumer<string, string>>());

        await Assert.That(options.MaxDecompressedBatchBytes).IsEqualTo(Limit);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ShareConsumer_Limit_IsBound(bool useTypedOptions)
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder => _ = useTypedOptions
            ? builder.AddShareConsumer<string, string>(new ShareConsumerOptions
            {
                BootstrapServers = [BootstrapServer],
                GroupId = "group",
                MaxDecompressedBatchBytes = Limit
            })
            : builder.AddShareConsumer<string, string>(Configuration()));
        await using ServiceProvider provider = services.BuildServiceProvider();

        var options = (ShareConsumerOptions)GetOptions(provider.GetRequiredService<IKafkaShareConsumer<string, string>>());

        await Assert.That(options.MaxDecompressedBatchBytes).IsEqualTo(Limit);
    }

    private static IConfiguration Configuration()
    {
        return new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BootstrapServers"] = BootstrapServer,
            ["GroupId"] = "group",
            ["MaxDecompressedBatchBytes"] = Limit.ToString(System.Globalization.CultureInfo.InvariantCulture)
        }).Build();
    }

    private static object GetOptions(object client)
    {
        return client.GetType()
            .GetField("_options", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(client)!;
    }
}
