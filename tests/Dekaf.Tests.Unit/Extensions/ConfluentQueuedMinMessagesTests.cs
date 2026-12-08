using Dekaf.Consumer;
using Dekaf.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Dekaf.Tests.Unit.Extensions;

public sealed class ConfluentQueuedMinMessagesTests
{
    [Test]
    [Arguments("500", false, false)]
    [Arguments("500", false, true)]
    [Arguments("500", true, false)]
    [Arguments("500", true, true)]
    [Arguments("2", false, false)]
    [Arguments("1000000", false, false)]
    public async Task OtherValue_LogsOneWarning(string value, bool keyed, bool providerAware)
    {
        string[] warnings = await GetWarningsAsync(value, keyed, providerAware);

        await Assert.That(warnings).Count().IsEqualTo(1);
        await Assert.That(warnings[0]).Contains($"value {value} has no effect as a message count");
        await Assert.That(warnings[0]).Contains("QueuedMaxMessagesKbytes");
    }

    [Test]
    [Arguments("1")]
    [Arguments("100000")]
    [Arguments(null)]
    public async Task SwitchValueOrUnset_LogsNoWarning(string? value)
    {
        await Assert.That(await GetWarningsAsync(value)).IsEmpty();
    }

    [Test]
    public async Task FluentValueReplacesConfluentValue_LogsNoWarning()
    {
        string[] warnings = await GetWarningsAsync("500", configure: static consumer => consumer.WithQueuedMinMessages(200));

        await Assert.That(warnings).IsEmpty();
    }

    private static async Task<string[]> GetWarningsAsync(
        string? value,
        bool keyed = false,
        bool providerAware = false,
        Action<ConsumerBuilder<string, string>>? configure = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["BootstrapServers"] = "localhost:9092",
            ["GroupId"] = "orders"
        };
        if (value is not null)
        {
            settings["QueuedMinMessages"] = value;
        }

        IConfigurationRoot configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var logger = new CapturingLogger();
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(new CapturingLoggerFactory(logger));
        services.AddDekaf(builder =>
        {
            switch (keyed, providerAware)
            {
                case (false, false):
                    builder.AddConsumerFromConfluentConfig(configuration, configure);
                    break;
                case (false, true):
                    builder.AddConsumerFromConfluentConfig<string, string>(configuration, static (_, _) =>
                    {
                    });
                    break;
                case (true, false):
                    builder.AddConsumerFromConfluentConfig("orders", configuration, configure);
                    break;
                case (true, true):
                    builder.AddConsumerFromConfluentConfig<string, string>("orders", configuration, static (_, _) =>
                    {
                    });
                    break;
            }
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        _ = keyed
            ? provider.GetRequiredKeyedService<IKafkaConsumer<string, string>>("orders")
            : provider.GetRequiredService<IKafkaConsumer<string, string>>();

        return logger.Messages
            .Where(static entry => entry.Level == LogLevel.Warning && entry.Message.Contains("QueuedMinMessages"))
            .Select(static entry => entry.Message)
            .ToArray();
    }

    private sealed class CapturingLoggerFactory(CapturingLogger logger) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName)
        {
            return logger;
        }

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }
    }
}
