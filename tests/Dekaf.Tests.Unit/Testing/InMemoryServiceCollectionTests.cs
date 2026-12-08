using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Consumer.DeadLetter;
using Dekaf.Extensions.DependencyInjection;
using Dekaf.Extensions.Hosting;
using Dekaf.Producer;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;
using Dekaf.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dekaf.Tests.Unit.Testing;

public sealed class InMemoryServiceCollectionTests
{
    private static readonly string[] s_clientKeys = ["orders", "invoices"];

    [Test]
    public async Task AddDekafInMemory_FallbackClientsAreSingletonsAcrossScopes()
    {
        var services = new ServiceCollection();
        services.AddDekafInMemory();

        await using ServiceProvider provider = services.BuildServiceProvider();
        await using AsyncServiceScope scope = provider.CreateAsyncScope();
        await AssertSingletonClients(provider, scope.ServiceProvider, serviceKey: null);
    }

    [Test]
    public async Task AddDekafInMemory_ReplacesRealKeyedClientsWithSeparateSingletons()
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder =>
        {
            foreach (string key in s_clientKeys)
            {
                builder.AddProducer<string, string>(key, p => p.WithBootstrapServers("unused:9092"));
                builder.AddConsumer<string, string>(key, c => c.WithBootstrapServers("unused:9092").WithGroupId(key));
                builder.AddShareConsumer<string, string>(key, c => c.WithBootstrapServers("unused:9092").WithGroupId(key));
                builder.AddAdminClient(key, a => a.WithBootstrapServers("unused:9092"));
            }
        });
        services.AddDekafInMemory();

        await using ServiceProvider provider = services.BuildServiceProvider();
        await using AsyncServiceScope scope = provider.CreateAsyncScope();
        await AssertSingletonClients(provider, scope.ServiceProvider, "orders");
        await AssertSingletonClients(provider, scope.ServiceProvider, "invoices");
        await Assert.That(provider.GetRequiredKeyedService<IKafkaConsumer<string, string>>("orders"))
            .IsNotSameReferenceAs(provider.GetRequiredKeyedService<IKafkaConsumer<string, string>>("invoices"));
        await Assert.That(provider.GetRequiredKeyedService<IKafkaProducer<string, string>>("orders"))
            .IsNotSameReferenceAs(provider.GetRequiredService<IKafkaProducer<string, string>>());
        await Assert.That(provider.GetServices<IInitializableKafkaClient>()).IsEmpty();
    }

    [Test]
    public async Task AddDekafInMemory_ClosedUnkeyedClientsAreSingletonsAcrossScopes()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IKafkaProducer<string, string>>(_ => throw new InvalidOperationException("real producer"));
        services.AddSingleton<IKafkaConsumer<string, string>>(_ => throw new InvalidOperationException("real consumer"));
        services.AddSingleton<IKafkaShareConsumer<string, string>>(_ => throw new InvalidOperationException("real share consumer"));
        services.AddSingleton<IAdminClient>(_ => throw new InvalidOperationException("real admin"));
        services.AddDekafInMemory();

        await using ServiceProvider provider = services.BuildServiceProvider();
        await using AsyncServiceScope scope = provider.CreateAsyncScope();
        await AssertSingletonClients(provider, scope.ServiceProvider, serviceKey: null);
    }

    [Test]
    [Arguments(ServiceLifetime.Singleton, false)]
    [Arguments(ServiceLifetime.Singleton, true)]
    [Arguments(ServiceLifetime.Scoped, false)]
    [Arguments(ServiceLifetime.Scoped, true)]
    [Arguments(ServiceLifetime.Transient, false)]
    [Arguments(ServiceLifetime.Transient, true)]
    public async Task AddDekafInMemory_PreservesCustomRegistrationLifetime(ServiceLifetime lifetime, bool keyed)
    {
        IServiceCollection services = new ServiceCollection();
        Type type = typeof(IKafkaConsumer<string, string>);
        services.Add(keyed
            ? ServiceDescriptor.DescribeKeyed(type, "orders", (_, _) => throw new InvalidOperationException("real consumer"), lifetime)
            : ServiceDescriptor.Describe(type, _ => throw new InvalidOperationException("real consumer"), lifetime));
        services.AddDekafInMemory();

        await using ServiceProvider provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using AsyncServiceScope firstScope = provider.CreateAsyncScope();
        await using AsyncServiceScope secondScope = provider.CreateAsyncScope();
        object? key = keyed ? "orders" : null;
        IKafkaConsumer<string, string> first = firstScope.ServiceProvider.GetRequiredKeyedService<IKafkaConsumer<string, string>>(key);
        IKafkaConsumer<string, string> repeated = firstScope.ServiceProvider.GetRequiredKeyedService<IKafkaConsumer<string, string>>(key);
        IKafkaConsumer<string, string> second = secondScope.ServiceProvider.GetRequiredKeyedService<IKafkaConsumer<string, string>>(key);

        await Assert.That(first).IsTypeOf<InMemoryConsumer<string, string>>();
        await Assert.That(ReferenceEquals(first, repeated)).IsEqualTo(lifetime != ServiceLifetime.Transient);
        await Assert.That(ReferenceEquals(first, second)).IsEqualTo(lifetime == ServiceLifetime.Singleton);
    }

    [Test]
    public async Task AddDekafInMemory_ReplacesOpenGenericKeyedClients()
    {
        object key = new object();
        var services = new ServiceCollection();
        services.AddKeyedSingleton(typeof(IKafkaProducer<,>), key, typeof(InMemoryProducer<,>));
        services.AddKeyedSingleton(typeof(IKafkaConsumer<,>), key, typeof(InMemoryConsumer<,>));
        services.AddKeyedSingleton(typeof(IKafkaShareConsumer<,>), key, typeof(InMemoryShareConsumer<,>));
        services.AddKeyedSingleton<IAdminClient>(key, (_, _) => throw new InvalidOperationException("real admin"));
        services.AddDekafInMemory();

        await using ServiceProvider provider = services.BuildServiceProvider();
        await using AsyncServiceScope scope = provider.CreateAsyncScope();
        await AssertSingletonClients(provider, scope.ServiceProvider, key);
        await Assert.That(provider.GetRequiredKeyedService<IKafkaProducer<int, string>>(key))
            .IsTypeOf<InMemoryProducer<int, string>>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AddDekafInMemory_HostedConsumerUsesApplicationSingleton(bool keyed)
    {
        HostApplicationBuilder builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddDekaf(dekaf =>
        {
            if (keyed)
            {
                dekaf.AddConsumerService<OrdersWorker, string, string>("orders", c => c
                    .WithBootstrapServers("unused:9092").WithGroupId("orders"));
            }
            else
            {
                dekaf.AddConsumerService<OrdersWorker, string, string>(c => c
                    .WithBootstrapServers("unused:9092").WithGroupId("orders"));
            }
        });
        builder.Services.AddSingleton(new InMemoryConsumerOptions
        {
            GroupId = "orders",
            AutoOffsetReset = AutoOffsetReset.Earliest
        });
        builder.Services.AddDekafInMemory();
        using IHost host = builder.Build();
        IKafkaConsumer<string, string> consumer = keyed
            ? host.Services.GetRequiredKeyedService<IKafkaConsumer<string, string>>("orders")
            : host.Services.GetRequiredService<IKafkaConsumer<string, string>>();
        IKafkaProducer<string, string> producer = host.Services.GetRequiredService<IKafkaProducer<string, string>>();
        await producer.ProduceAsync("orders", "key", "value");

        await host.StartAsync();
        try
        {
            OrdersWorker worker = host.Services.GetServices<IHostedService>().OfType<OrdersWorker>().Single();
            ConsumeResult<string, string> record = await worker.Processed.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await Assert.That(worker.Client).IsSameReferenceAs(consumer);
            await Assert.That(record.Value).IsEqualTo("value");
        }
        finally
        {
            await host.StopAsync();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AddDekafInMemory_ConsumerKeepsConfiguredGroupResetAndSubscription(bool calledTwice)
    {
        var services = new ServiceCollection();
        services.AddDekaf(dekaf =>
        {
            dekaf.AddProducer<string, string>(p => p.WithBootstrapServers("unused:9092"));
            dekaf.AddConsumer<string, string>(c => c
                .WithBootstrapServers("unused:9092")
                .WithGroupId("orders-service")
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .SubscribeTo("orders"));
        });
        services.AddDekafInMemory();
        if (calledTwice)
        {
            services.AddDekafInMemory();
        }

        await using ServiceProvider provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IKafkaProducer<string, string>>().ProduceAsync("orders", "k", "v");
        IKafkaConsumer<string, string> consumer = provider.GetRequiredService<IKafkaConsumer<string, string>>();
        await Assert.That(consumer.Subscription.Single()).IsEqualTo("orders");

        ConsumeResult<string, string>? record = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30));
        await consumer.CommitAsync();

        await Assert.That(record!.Value.Value).IsEqualTo("v");
        await Assert.That(await GetCommittedOffset(provider, "orders-service")).IsEqualTo(1);
    }

    [Test]
    public async Task AddDekafInMemory_KeyedConsumersKeepTheirOwnSettings()
    {
        var services = new ServiceCollection();
        services.AddDekaf(dekaf =>
        {
            foreach (string key in s_clientKeys)
            {
                dekaf.AddConsumer<string, string>(key, c => c
                    .WithBootstrapServers("unused:9092")
                    .WithGroupId($"{key}-service")
                    .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                    .SubscribeTo("orders"));
            }
        });
        services.AddDekafInMemory();

        await using ServiceProvider provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IKafkaProducer<string, string>>().ProduceAsync("orders", "k", "v");
        foreach (string key in s_clientKeys)
        {
            IKafkaConsumer<string, string> consumer = provider.GetRequiredKeyedService<IKafkaConsumer<string, string>>(key);
            ConsumeResult<string, string>? record = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30));
            await Assert.That(record!.Value.Value).IsEqualTo("v");
            await Assert.That(consumer.ConsumerGroupMetadata!.GroupId).IsEqualTo($"{key}-service");
            await consumer.CommitAsync();
            await Assert.That(await GetCommittedOffset(provider, $"{key}-service")).IsEqualTo(1);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AddDekafInMemory_ConsumerKeepsEverySharedSetting(bool providerConfigured)
    {
        var calls = new List<string>();
        var services = new ServiceCollection();
        services.AddDekaf(dekaf =>
        {
            if (providerConfigured)
            {
                dekaf.AddConsumer<string, string>((_, c) => Configure(c));
            }
            else
            {
                dekaf.AddConsumer<string, string>(Configure);
            }
        });
        services.AddDekafInMemory();

        await using ServiceProvider provider = services.BuildServiceProvider();
        InMemoryKafkaCluster cluster = provider.GetRequiredService<InMemoryKafkaCluster>();
        cluster.CreateTopic("orders");
        IKafkaConsumer<string, string> consumer = provider.GetRequiredService<IKafkaConsumer<string, string>>();
        await Assert.That(consumer.SubscriptionPattern).IsEqualTo("ord.*");
        await Assert.That(consumer.ConsumerGroupMetadata!.GroupInstanceId).IsEqualTo("instance");

        var commitConfiguration = (IConsumerCommitConfiguration)consumer;
        await Assert.That(commitConfiguration.OffsetCommitMode).IsEqualTo(OffsetCommitMode.Manual);
        await Assert.That(commitConfiguration.EnableAutoOffsetStore).IsTrue();
        await Assert.That(((IConsumerOffsetStoreTimingConfiguration)consumer).StoresOffsetsOnDelivery).IsTrue();

        var transactional = new InMemoryProducer<string, string>(cluster);
        await transactional.InitTransactionsAsync();
        await using (ITransaction<string, string> transaction = transactional.BeginTransaction())
        {
            await transaction.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = "orders",
                Key = "k",
                Value = "aborted"
            });
            await transaction.AbortAsync();
        }

        var producer = new InMemoryProducer<string, string>(cluster);
        await producer.ProduceAsync("orders", "k", "committed");

        // The duration lookback reads existing records; read-committed isolation skips the aborted one.
        ConsumeResult<string, string>? record = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30));
        await Assert.That(record!.Value.Value).IsEqualTo("committed");
        await Assert.That(string.Join(",", calls)).IsEqualTo("first,second");

        void Configure(ConsumerBuilder<string, string> builder)
        {
            // No bootstrap servers: the in-memory client does not connect.
            builder
                .WithGroupId("orders-service")
                .WithGroupInstanceId("instance")
                .WithAutoOffsetResetByDuration(TimeSpan.FromHours(1))
                .WithOffsetCommitMode(OffsetCommitMode.Manual)
                .WithAutoOffsetStore()
                .WithOffsetStoreTiming(OffsetStoreTiming.OnDelivery)
                .WithIsolationLevel(IsolationLevel.ReadCommitted)
                .WithRebalanceListener(new RecordingListener("first", calls))
                .AddRebalanceListener(new RecordingListener("second", calls))
                .SubscribeToPattern("ord.*");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AddDekafInMemory_RegisteredConsumerOptionsReplaceConfiguredSettings(bool registeredAfter)
    {
        var services = new ServiceCollection();
        services.AddDekaf(dekaf => dekaf.AddConsumer<string, string>(c => c
            .WithBootstrapServers("unused:9092")
            .WithGroupId("application")
            .SubscribeTo("application-topic")));
        var options = new InMemoryConsumerOptions
        {
            GroupId = "test",
            MemberId = "test-member",
            AutoOffsetReset = AutoOffsetReset.Earliest
        };
        if (!registeredAfter)
        {
            services.AddSingleton(options);
        }

        services.AddDekafInMemory();
        if (registeredAfter)
        {
            services.AddSingleton(options);
        }

        await using ServiceProvider provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IKafkaProducer<string, string>>().ProduceAsync("orders", "k", "v");
        IKafkaConsumer<string, string> consumer = provider.GetRequiredService<IKafkaConsumer<string, string>>();
        await Assert.That(consumer.Subscription.Count).IsEqualTo(0);
        await Assert.That(consumer.MemberId).IsEqualTo("test-member");

        consumer.Subscribe("orders");
        ConsumeResult<string, string>? record = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30));
        await Assert.That(record!.Value.Value).IsEqualTo("v");
        await Assert.That(consumer.ConsumerGroupMetadata!.GroupId).IsEqualTo("test");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AddDekafInMemory_HostedConsumerKeepsConfiguredSettings(bool keyed)
    {
        HostApplicationBuilder builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddDekaf(dekaf =>
        {
            if (keyed)
            {
                dekaf.AddConsumerService<OrdersWorker, string, string>("orders", Configure);
            }
            else
            {
                dekaf.AddConsumerService<OrdersWorker, string, string>(Configure);
            }
        });
        builder.Services.AddDekafInMemory();
        using IHost host = builder.Build();
        await host.Services.GetRequiredService<IKafkaProducer<string, string>>().ProduceAsync("orders", "key", "value");

        await host.StartAsync();
        try
        {
            OrdersWorker worker = host.Services.GetServices<IHostedService>().OfType<OrdersWorker>().Single();
            ConsumeResult<string, string> record = await worker.Processed.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await Assert.That(record.Value).IsEqualTo("value");
            await Assert.That(worker.Client.ConsumerGroupMetadata!.GroupId).IsEqualTo("orders-service");
        }
        finally
        {
            await host.StopAsync();
        }

        static void Configure(ConsumerBuilder<string, string> consumer)
        {
            consumer.WithBootstrapServers("unused:9092")
                .WithGroupId("orders-service")
                .WithAutoOffsetReset(AutoOffsetReset.Earliest);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AddDekafInMemory_ProviderConfiguredDeadLetterOptionsResolve(bool registeredOptions)
    {
        var services = new ServiceCollection();
        services.AddDekaf(dekaf => dekaf.AddConsumer<string, string>(
            (_, c) => c.WithBootstrapServers("unused:9092").WithGroupId("orders"),
            deadLetter => deadLetter.WithTopicSuffix(".failed")));
        if (registeredOptions)
        {
            services.AddSingleton(new InMemoryConsumerOptions { GroupId = "test" });
        }

        services.AddDekafInMemory();

        await using ServiceProvider provider = services.BuildServiceProvider();
        DeadLetterOptions options = provider.GetRequiredKeyedService<DeadLetterOptions>(typeof(IKafkaConsumer<string, string>));
        await Assert.That(options.BootstrapServers).IsEqualTo("unused:9092");
    }

    [Test]
    public async Task AddDekafInMemory_ConfiguredConsumerUsesRegisteredDeserializer()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IDeserializer<string>>(new PrefixDeserializer());
        services.AddDekaf(dekaf => dekaf.AddConsumer<string, string>(c => c
            .WithBootstrapServers("unused:9092")
            .WithGroupId("orders")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .SubscribeTo("orders")));
        services.AddDekafInMemory();

        await using ServiceProvider provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IKafkaProducer<string, string>>().ProduceAsync("orders", "k", "v");
        ConsumeResult<string, string>? record = await provider.GetRequiredService<IKafkaConsumer<string, string>>()
            .ConsumeOneAsync(TimeSpan.FromSeconds(30));
        await Assert.That(record!.Value.Value).IsEqualTo("custom:v");
    }

    [Test]
    public async Task AddDekafInMemory_ClientEnumerationPreservesRegistrationCount()
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder =>
        {
            builder.AddProducer<string, string>(p => p.WithBootstrapServers("unused:9092"));
            builder.AddProducer<int, string>(p => p.WithBootstrapServers("unused:9092"));
            builder.AddConsumer<string, string>(c => c.WithBootstrapServers("unused:9092").WithGroupId("orders"));
            builder.AddShareConsumer<string, string>(c => c.WithBootstrapServers("unused:9092").WithGroupId("orders"));
            builder.AddAdminClient(a => a.WithBootstrapServers("unused:9092"));
        });
        services.AddDekafInMemory();

        await using ServiceProvider provider = services.BuildServiceProvider();
        await Assert.That(provider.GetServices<IKafkaProducer<string, string>>().Single())
            .IsSameReferenceAs(provider.GetRequiredService<IKafkaProducer<string, string>>());
        await Assert.That(provider.GetServices<IKafkaProducer<int, string>>().Single())
            .IsSameReferenceAs(provider.GetRequiredService<IKafkaProducer<int, string>>());
        await Assert.That(provider.GetServices<IKafkaConsumer<string, string>>().Single())
            .IsSameReferenceAs(provider.GetRequiredService<IKafkaConsumer<string, string>>());
        await Assert.That(provider.GetServices<IKafkaShareConsumer<string, string>>().Single())
            .IsSameReferenceAs(provider.GetRequiredService<IKafkaShareConsumer<string, string>>());
        await Assert.That(provider.GetServices<IAdminClient>().Single())
            .IsSameReferenceAs(provider.GetRequiredService<IAdminClient>());
    }

    [Test]
    public async Task AddDekafInMemory_ExistingOpenGenericClientsDoNotGainFallbacks()
    {
        var services = new ServiceCollection();
        services.AddScoped(typeof(IKafkaProducer<,>), typeof(InMemoryProducer<,>));
        services.AddScoped(typeof(IKafkaConsumer<,>), typeof(InMemoryConsumer<,>));
        services.AddScoped(typeof(IKafkaShareConsumer<,>), typeof(InMemoryShareConsumer<,>));
        services.AddDekafInMemory();

        await using ServiceProvider provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using AsyncServiceScope scope = provider.CreateAsyncScope();
        IServiceProvider scoped = scope.ServiceProvider;
        await Assert.That(scoped.GetServices<IKafkaProducer<int, string>>().Single())
            .IsSameReferenceAs(scoped.GetRequiredService<IKafkaProducer<int, string>>());
        await Assert.That(scoped.GetServices<IKafkaConsumer<int, string>>().Single())
            .IsSameReferenceAs(scoped.GetRequiredService<IKafkaConsumer<int, string>>());
        await Assert.That(scoped.GetServices<IKafkaShareConsumer<int, string>>().Single())
            .IsSameReferenceAs(scoped.GetRequiredService<IKafkaShareConsumer<int, string>>());
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AddDekafInMemory_HostedShareConsumerAliasesPreserveWorkerIdentity(bool keyed)
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder =>
        {
            if (keyed)
            {
                builder.AddShareConsumerService<ShareOrdersWorker, string, string>("orders", c => c
                    .WithBootstrapServers("unused:9092").WithGroupId("orders"));
                builder.AddShareConsumerService<OtherShareOrdersWorker, string, string>("orders", c => c
                    .WithBootstrapServers("unused:9092").WithGroupId("orders"));
            }
            else
            {
                builder.AddShareConsumerService<ShareOrdersWorker, string, string>(c => c
                    .WithBootstrapServers("unused:9092").WithGroupId("orders"));
                builder.AddShareConsumerService<OtherShareOrdersWorker, string, string>(c => c
                    .WithBootstrapServers("unused:9092").WithGroupId("orders"));
            }
        });
        services.AddDekafInMemory();

        await using ServiceProvider provider = services.BuildServiceProvider();
        object? key = keyed ? "orders" : null;
        ShareOrdersWorker[] workers = provider.GetServices<IHostedService>().OfType<ShareOrdersWorker>().ToArray();
        IKafkaShareConsumer<string, string>[] consumers = provider.GetKeyedServices<IKafkaShareConsumer<string, string>>(key).ToArray();
        await Assert.That(workers.Length).IsEqualTo(2);
        await Assert.That(consumers.Length).IsEqualTo(2);
        for (int i = 0; i < workers.Length; i++)
        {
            await Assert.That(consumers[i]).IsTypeOf<InMemoryShareConsumer<string, string>>();
            await Assert.That(consumers[i]).IsSameReferenceAs(workers[i].Client);
            var privateKey = new KafkaShareConsumerServiceKey(workers[i].GetType(), key);
            await Assert.That(consumers[i]).IsSameReferenceAs(
                provider.GetRequiredKeyedService<IKafkaShareConsumer<string, string>>(privateKey));
        }

        await Assert.That(consumers[0]).IsNotSameReferenceAs(consumers[1]);
        await Assert.That(provider.GetRequiredKeyedService<IKafkaShareConsumer<string, string>>(key))
            .IsSameReferenceAs(consumers[1]);
    }

    private static async Task<long> GetCommittedOffset(IServiceProvider provider, string groupId)
    {
        IReadOnlyDictionary<TopicPartition, long> offsets = await provider.GetRequiredService<IAdminClient>()
            .ListConsumerGroupOffsetsAsync(groupId);
        return offsets.Where(offset => offset.Key.Topic == "orders").Sum(offset => offset.Value);
    }

    private sealed class RecordingListener(string name, List<string> calls) : IRebalanceListener
    {
        public ValueTask OnPartitionsAssignedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            calls.Add(name);
            throw new InvalidOperationException("Listener failures must not stop later listeners.");
        }

        public ValueTask OnPartitionsRevokedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPartitionsLostAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class PrefixDeserializer : IDeserializer<string>
    {
        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            return "custom:" + System.Text.Encoding.UTF8.GetString(data.Span);
        }
    }

    private class ShareOrdersWorker(IKafkaShareConsumer<string, string> consumer)
        : KafkaShareConsumerService<string, string>(consumer, NullLogger.Instance)
    {
        public IKafkaShareConsumer<string, string> Client
        {
            get;
        } = consumer;
        protected override IEnumerable<string> Topics => ["orders"];
        protected override ValueTask ProcessAsync(ShareConsumeResult<string, string> result, CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class OtherShareOrdersWorker(IKafkaShareConsumer<string, string> consumer) : ShareOrdersWorker(consumer);

    private static async Task AssertSingletonClients(IServiceProvider provider, IServiceProvider scoped, object? serviceKey)
    {
        IKafkaProducer<string, string> producer = provider.GetRequiredKeyedService<IKafkaProducer<string, string>>(serviceKey);
        IKafkaConsumer<string, string> consumer = provider.GetRequiredKeyedService<IKafkaConsumer<string, string>>(serviceKey);
        IKafkaShareConsumer<string, string> shareConsumer = provider.GetRequiredKeyedService<IKafkaShareConsumer<string, string>>(serviceKey);
        IAdminClient admin = provider.GetRequiredKeyedService<IAdminClient>(serviceKey);

        await Assert.That(producer).IsTypeOf<InMemoryProducer<string, string>>();
        await Assert.That(consumer).IsTypeOf<InMemoryConsumer<string, string>>();
        await Assert.That(shareConsumer).IsTypeOf<InMemoryShareConsumer<string, string>>();
        await Assert.That(admin).IsTypeOf<InMemoryAdminClient>();
        await Assert.That(producer).IsSameReferenceAs(scoped.GetRequiredKeyedService<IKafkaProducer<string, string>>(serviceKey));
        await Assert.That(consumer).IsSameReferenceAs(scoped.GetRequiredKeyedService<IKafkaConsumer<string, string>>(serviceKey));
        await Assert.That(shareConsumer).IsSameReferenceAs(scoped.GetRequiredKeyedService<IKafkaShareConsumer<string, string>>(serviceKey));
        await Assert.That(admin).IsSameReferenceAs(scoped.GetRequiredKeyedService<IAdminClient>(serviceKey));
    }

    private sealed class OrdersWorker(IKafkaConsumer<string, string> consumer)
        : KafkaConsumerService<string, string>(consumer, NullLogger.Instance,
            serviceOptions: new KafkaConsumerServiceOptions { DrainOnShutdown = false })
    {
        public IKafkaConsumer<string, string> Client
        {
            get;
        } = consumer;
        public TaskCompletionSource<ConsumeResult<string, string>> Processed
        {
            get;
        } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override IEnumerable<string> Topics => ["orders"];

        protected override ValueTask ProcessAsync(ConsumeResult<string, string> result, CancellationToken cancellationToken)
        {
            Processed.TrySetResult(result);
            return ValueTask.CompletedTask;
        }
    }
}
