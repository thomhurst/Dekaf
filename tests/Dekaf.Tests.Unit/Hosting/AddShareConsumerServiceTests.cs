using Dekaf.Consumer;
using Dekaf.Consumer.DeadLetter;
using Dekaf.Extensions.DependencyInjection;
using Dekaf.Extensions.Hosting;
using Dekaf.ShareConsumer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using static Dekaf.Tests.Unit.Hosting.KafkaShareConsumerServiceTests;

namespace Dekaf.Tests.Unit.Hosting;

public class AddShareConsumerServiceTests
{
    [Test]
    public async Task RepeatedKeyedService_ReceivesIndependentConsumersAndOptions()
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder => builder
            .AddShareConsumerService<Worker, string, string>("first", Configure, dlq => dlq.WithTopicSuffix(".first"))
            .AddShareConsumerService<Worker, string, string>("second", Configure, dlq => dlq.WithTopicSuffix(".second")));
        await using ServiceProvider provider = services.BuildServiceProvider();
        Worker[] workers = provider.GetServices<IHostedService>().OfType<Worker>().ToArray();
        await Assert.That(workers.Length).IsEqualTo(2);
        await Assert.That(workers[0].Consumer).IsSameReferenceAs(provider.GetRequiredKeyedService<IKafkaShareConsumer<string, string>>("first"));
        await Assert.That(workers[1].Consumer).IsSameReferenceAs(provider.GetRequiredKeyedService<IKafkaShareConsumer<string, string>>("second"));
        await Assert.That(ReferenceEquals(workers[0].Consumer, workers[1].Consumer)).IsFalse();
        await Assert.That(workers[0].ConfiguredDeadLetterOptions!.TopicSuffix).IsEqualTo(".first");
        await Assert.That(workers[1].ConfiguredDeadLetterOptions!.TopicSuffix).IsEqualTo(".second");
        await Assert.That(workers[0].ConfiguredDeadLetterOptions!.BootstrapServers).IsEqualTo("localhost:9092");
    }

    [Test]
    [Arguments("")]
    [Arguments(" ")]
    public async Task AddShareConsumerService_BlankDeadLetterSuffixWithInheritedServers_Throws(string suffix)
    {
        var services = new ServiceCollection();

        await Assert.That(async () =>
        {
            services.AddDekaf(builder => builder.AddShareConsumerService<Worker, string, string>(
                Configure,
                dlq => dlq.WithTopicSuffix(suffix)));
            await using ServiceProvider provider = services.BuildServiceProvider();
            _ = provider.GetServices<IHostedService>().ToList();
        }).Throws<InvalidOperationException>()
            .WithMessageContaining("WithTopicSuffix");
    }

    [Test]
    [Arguments("")]
    [Arguments(" ")]
    public async Task AddShareConsumerService_ProviderConfigured_BlankDeadLetterSuffixWithInheritedServers_Throws(string suffix)
    {
        var services = new ServiceCollection();

        await Assert.That(async () =>
        {
            services.AddDekaf(builder => builder.AddShareConsumerService<Worker, string, string>(
                (_, consumer) => Configure(consumer),
                dlq => dlq.WithTopicSuffix(suffix)));
            await using ServiceProvider provider = services.BuildServiceProvider();
            _ = provider.GetServices<IHostedService>().ToList();
        }).Throws<InvalidOperationException>()
            .WithMessageContaining("WithTopicSuffix");
    }

    [Test]
    public async Task AddShareConsumerService_NullDeadLetterSuffix_Throws()
    {
        var services = new ServiceCollection();

        await Assert.That(async () =>
        {
            services.AddDekaf(builder => builder.AddShareConsumerService<Worker, string, string>(
                Configure,
                dlq => dlq.WithTopicSuffix(null!).WithBootstrapServers("dlq:9092")));
            await using ServiceProvider provider = services.BuildServiceProvider();
            _ = provider.GetServices<IHostedService>().ToList();
        }).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task AddShareConsumerService_EmptyDeadLetterSuffixWithExplicitServers_IsAccepted()
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder => builder.AddShareConsumerService<Worker, string, string>(
            Configure,
            dlq => dlq.WithTopicSuffix("").WithBootstrapServers("dlq:9092")));

        await using ServiceProvider provider = services.BuildServiceProvider();
        DeadLetterOptions options = provider.GetServices<IHostedService>().OfType<Worker>().Single().ConfiguredDeadLetterOptions!;

        await Assert.That(options.TopicSuffix).IsEqualTo(string.Empty);
        await Assert.That(options.BootstrapServers).IsEqualTo("dlq:9092");
    }

    [Test]
    public async Task AddShareConsumerService_DefaultDeadLetterSuffix_InheritsServers()
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder => builder.AddShareConsumerService<Worker, string, string>(
            Configure,
            dlq => dlq.WithMaxFailures(3)));

        await using ServiceProvider provider = services.BuildServiceProvider();
        DeadLetterOptions options = provider.GetServices<IHostedService>().OfType<Worker>().Single().ConfiguredDeadLetterOptions!;

        await Assert.That(options.TopicSuffix).IsEqualTo(".DLQ");
        await Assert.That(options.BootstrapServers).IsEqualTo("localhost:9092");
    }

    [Test]
    public async Task AddShareConsumerService_CustomDeadLetterSuffix_InheritsServers()
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder => builder.AddShareConsumerService<Worker, string, string>(
            Configure,
            dlq => dlq.WithTopicSuffix(".dead")));

        await using ServiceProvider provider = services.BuildServiceProvider();
        DeadLetterOptions options = provider.GetServices<IHostedService>().OfType<Worker>().Single().ConfiguredDeadLetterOptions!;

        await Assert.That(options.TopicSuffix).IsEqualTo(".dead");
        await Assert.That(options.BootstrapServers).IsEqualTo("localhost:9092");
    }

    [Test]
    public async Task RepeatedKeyedService_AllInstancesStartAndProcess()
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder => builder
            .AddShareConsumerService<Worker, string, string>("first", Configure)
            .AddShareConsumerService<Worker, string, string>("second", Configure));
        // Replace only private consumer factories, preserving aliases and hosted activation.
        ServiceDescriptor[] descriptors = services.Where(x => x.IsKeyedService &&
            x.ServiceType == typeof(IKafkaShareConsumer<string, string>) && x.ServiceKey is not string).ToArray();
        foreach (ServiceDescriptor descriptor in descriptors)
        {
            services.Remove(descriptor);
            services.AddKeyedSingleton<IKafkaShareConsumer<string, string>>(descriptor.ServiceKey, new TestConsumer(Record(0)));
        }

        await using ServiceProvider provider = services.BuildServiceProvider();
        Worker[] workers = provider.GetServices<IHostedService>().OfType<Worker>().ToArray();
        foreach (Worker worker in workers)
        {
            await worker.StartAsync(default);
        }

        await Task.WhenAll(workers.Select(x => x.ExecuteTask!)).WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(workers.Length).IsEqualTo(2);
        await Assert.That(workers.All(x => x.Processed == 1)).IsTrue();
        await Assert.That(ReferenceEquals(workers[0].Consumer, workers[1].Consumer)).IsFalse();
    }

    [Test]
    public async Task DifferentUnkeyedClasses_DoNotShareConsumers()
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder => builder
            .AddShareConsumerService<Worker, string, string>(Configure)
            .AddShareConsumerService<OtherWorker, string, string>(Configure));
        await using ServiceProvider provider = services.BuildServiceProvider();
        Worker first = provider.GetServices<IHostedService>().OfType<Worker>().Single();
        OtherWorker second = provider.GetServices<IHostedService>().OfType<OtherWorker>().Single();
        await Assert.That(ReferenceEquals(first.Consumer, second.Consumer)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DifferentClasses_SharedAlias_ResolvesLastRegistrationAndEnumeratesAll(bool keyed)
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder =>
        {
            if (keyed)
            {
                builder.AddShareConsumerService<Worker, string, string>("shared", Configure);
                builder.AddShareConsumerService<OtherWorker, string, string>("shared", Configure);
            }
            else
            {
                builder.AddShareConsumerService<Worker, string, string>(Configure);
                builder.AddShareConsumerService<OtherWorker, string, string>(Configure);
            }
        });
        await using ServiceProvider provider = services.BuildServiceProvider();
        IKafkaShareConsumer<string, string> first = provider.GetServices<IHostedService>().OfType<Worker>().Single().Consumer;
        IKafkaShareConsumer<string, string> last = provider.GetServices<IHostedService>().OfType<OtherWorker>().Single().Consumer;
        object? serviceKey = keyed ? "shared" : null;

        IKafkaShareConsumer<string, string> alias = keyed
            ? provider.GetRequiredKeyedService<IKafkaShareConsumer<string, string>>("shared")
            : provider.GetRequiredService<IKafkaShareConsumer<string, string>>();
        IKafkaShareConsumer<string, string>[] all = (keyed
            ? provider.GetKeyedServices<IKafkaShareConsumer<string, string>>("shared")
            : provider.GetServices<IKafkaShareConsumer<string, string>>()).ToArray();

        await Assert.That(alias).IsSameReferenceAs(last);
        await Assert.That(all.Length).IsEqualTo(2);
        await Assert.That(all[0]).IsSameReferenceAs(first);
        await Assert.That(all[1]).IsSameReferenceAs(last);
        await Assert.That(provider.GetRequiredKeyedService<IKafkaShareConsumer<string, string>>(
            KafkaShareConsumerServiceKey.For<Worker>(serviceKey))).IsSameReferenceAs(first);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DuplicateRegistration_ThrowsBeforeAnyMutation(bool keyed)
    {
        var services = new ServiceCollection();
        DekafBuilder? registration = null;
        services.AddDekaf(builder =>
        {
            registration = builder;
            if (keyed)
            {
                builder.AddShareConsumerService<Worker, string, string>("worker", Configure);
            }
            else
            {
                builder.AddShareConsumerService<Worker, string, string>(Configure);
            }
        });
        ServiceDescriptor[] descriptors = services.ToArray();
        bool called = false;

        void Duplicate()
        {
            if (keyed)
            {
                registration!.AddShareConsumerService<Worker, string, string>("worker", c =>
                {
                    called = true;
                    Configure(c);
                });
            }
            else
            {
                registration!.AddShareConsumerService<Worker, string, string>(c =>
                {
                    called = true;
                    Configure(c);
                });
            }
        }

        await Assert.That(Duplicate).Throws<InvalidOperationException>();
        await Assert.That(services.SequenceEqual(descriptors)).IsTrue();
        await Assert.That(called).IsFalse();
    }

    [Test]
    public async Task OrdinaryAndShareServices_WithSameKey_KeepDeadLetterOptionsSeparate()
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder => builder
            .AddConsumerService<OrdinaryWorker, string, string>("worker", c => c.WithBootstrapServers("localhost:9092").WithGroupId("ordinary"),
                dlq => dlq.WithTopicSuffix(".ordinary"))
            .AddShareConsumerService<Worker, string, string>("worker", Configure, dlq => dlq.WithTopicSuffix(".share")));
        await using ServiceProvider provider = services.BuildServiceProvider();
        IHostedService[] workers = provider.GetServices<IHostedService>().ToArray();
        await Assert.That(workers.OfType<OrdinaryWorker>().Single().ConfiguredDeadLetterOptions!.TopicSuffix).IsEqualTo(".ordinary");
        await Assert.That(workers.OfType<Worker>().Single().ConfiguredDeadLetterOptions!.TopicSuffix).IsEqualTo(".share");
        await Assert.That(provider.GetService<DeadLetterOptions>()).IsNull();
    }

    [Test]
    public async Task ProviderConfiguration_RunsOnceAndUsesMatchingServices()
    {
        var services = new ServiceCollection();
        var settings = new Settings("localhost:9092", "from-provider");
        services.AddSingleton(settings);
        int calls = 0;
        services.AddDekaf(builder => builder.AddShareConsumerService<Worker, string, string>("worker", (provider, consumer) =>
        {
            calls++;
            Settings resolved = provider.GetRequiredService<Settings>();
            consumer.WithBootstrapServers(resolved.Servers).WithGroupId(resolved.Group);
        }, dlq => dlq.WithMaxFailures(3)));
        await Assert.That(calls).IsEqualTo(0);
        await using ServiceProvider provider = services.BuildServiceProvider();
        Worker worker = provider.GetServices<IHostedService>().OfType<Worker>().Single();
        _ = provider.GetRequiredKeyedService<IKafkaShareConsumer<string, string>>("worker");
        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(worker.ConfiguredDeadLetterOptions!.MaxFailures).IsEqualTo(3);
    }

    [Test]
    public async Task TypedAndConfigurationOverloads_ApplyExplicitModeAndFluentOverrides()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BootstrapServers:0"] = "localhost:9092",
            ["GroupId"] = "configured",
            ["AcknowledgementMode"] = "Explicit"
        }).Build();
        services.AddDekaf(builder => builder
            .AddShareConsumerService<Worker, string, string>("typed", new ShareConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                GroupId = "typed",
                AcknowledgementMode = ShareAcknowledgementMode.Explicit
            })
            .AddShareConsumerService<Worker, string, string>("config", configuration, consumer => consumer.WithMaxPollRecords(1)));
        await using ServiceProvider provider = services.BuildServiceProvider();
        foreach (Worker worker in provider.GetServices<IHostedService>().OfType<Worker>())
        {
            await Assert.That(((IShareConsumerConfiguration)worker.Consumer).AcknowledgementMode).IsEqualTo(ShareAcknowledgementMode.Explicit);
        }
    }

    [Test]
    public async Task DirectShareRegistrations_NamespaceDeadLetterKeysByConsumerType()
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder => builder
            .AddConsumer<string, string>("same", c => c.WithBootstrapServers("localhost:9092").WithGroupId("ordinary"), dlq => dlq.WithTopicSuffix(".ordinary"))
            .AddShareConsumer<string, string>("same", Configure, dlq => dlq.WithTopicSuffix(".share"))
            .AddShareConsumer<string, string>(Configure));
        await using ServiceProvider provider = services.BuildServiceProvider();
        await Assert.That(provider.GetRequiredKeyedService<DeadLetterOptions>("same").TopicSuffix).IsEqualTo(".ordinary");
        await Assert.That(provider.GetRequiredKeyedService<DeadLetterOptions>(
            services.Single(descriptor => descriptor.ServiceType == typeof(DeadLetterOptions) && descriptor.ServiceKey is not string).ServiceKey).TopicSuffix).IsEqualTo(".share");
        await Assert.That(ReferenceEquals(provider.GetRequiredService<IKafkaShareConsumer<string, string>>(),
            provider.GetRequiredKeyedService<IKafkaShareConsumer<string, string>>("same"))).IsFalse();
    }

    [Test]
    public async Task MissingDeadLetterForwarding_ProducesUsefulActivationError()
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder => builder.AddShareConsumerService<OtherWorker, string, string>(Configure, dlq => dlq.WithMaxFailures(1)));
        await using ServiceProvider provider = services.BuildServiceProvider();
        await Assert.That(() => provider.GetServices<IHostedService>().ToArray()).Throws<InvalidOperationException>();
    }

    private static void Configure(ShareConsumerBuilder<string, string> consumer)
    {
        consumer.WithBootstrapServers("localhost:9092").WithGroupId("shared-group");
    }

    private sealed record Settings(string Servers, string Group);

    private sealed class Worker : KafkaShareConsumerService<string, string>
    {
        public Worker(IKafkaShareConsumer<string, string> consumer, DeadLetterOptions? deadLetterOptions = null)
            : base(consumer, NullLogger.Instance, deadLetterOptions)
        {
            Consumer = consumer;
        }
        public IKafkaShareConsumer<string, string> Consumer
        {
            get;
        }
        public int Processed
        {
            get; private set;
        }
        protected override IEnumerable<string> Topics => ["orders"];
        protected override ValueTask ProcessAsync(ShareConsumeResult<string, string> record, CancellationToken cancellationToken)
        {
            Processed++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class OtherWorker(IKafkaShareConsumer<string, string> consumer) : KafkaShareConsumerService<string, string>(consumer, NullLogger.Instance)
    {
        public IKafkaShareConsumer<string, string> Consumer
        {
            get;
        } = consumer;
        protected override IEnumerable<string> Topics => ["orders"];
        protected override ValueTask ProcessAsync(ShareConsumeResult<string, string> record, CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class OrdinaryWorker(IKafkaConsumer<string, string> consumer, DeadLetterOptions deadLetterOptions)
        : KafkaConsumerService<string, string>(consumer, NullLogger.Instance, deadLetterOptions)
    {
        protected override IEnumerable<string> Topics => ["orders"];
        protected override ValueTask ProcessAsync(ConsumeResult<string, string> record, CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }
    }
}
