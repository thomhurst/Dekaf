using System.Globalization;
using System.Text;
using Dekaf.Admin;
using Dekaf.Compression.Lz4;
using Dekaf.Consumer;
using Dekaf.Consumer.DeadLetter;
using Dekaf.Extensions.DependencyInjection;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Producer;
using Dekaf.Security.Sasl;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Dekaf.Tests.Unit.Extensions;

public class DependencyInjectionTests
{
    #region AddDekaf Tests

    [Test]
    public async Task AddDekaf_RegistersServices()
    {
        var services = new ServiceCollection();

        services.AddDekaf(builder => builder.AddProducer<string, string>(p => p.WithBootstrapServers("localhost:9092")));

        // Verify producer registration exists
        ServiceDescriptor? descriptor = services.FirstOrDefault(d => d.ServiceType == typeof(IKafkaProducer<string, string>));
        await Assert.That(descriptor).IsNotNull();
    }

    [Test]
    public async Task AddDekaf_ReturnsServiceCollection()
    {
        var services = new ServiceCollection();

        IServiceCollection result = services.AddDekaf(_ =>
        {
        });

        await Assert.That(result).IsSameReferenceAs(services);
    }

    #endregion

    #region AddProducer Tests

    [Test]
    public async Task ProviderConfiguredRegistrations_ReceiveServiceProviderAtResolution()
    {
        var services = new ServiceCollection();
        var settings = new RegistrationSettings(
            "broker1:9092",
            "provider-producer",
            "provider-consumer",
            "provider-admin");
        services.AddSingleton(settings);
        IServiceProvider? producerProvider = null;
        IServiceProvider? consumerProvider = null;
        IServiceProvider? adminProvider = null;

        services.AddDekaf(builder =>
        {
            builder.AddProducer<string, string>((serviceProvider, producer) =>
            {
                producerProvider = serviceProvider;
                RegistrationSettings registration = serviceProvider.GetRequiredService<RegistrationSettings>();
                producer
                    .WithBootstrapServers(registration.BootstrapServers)
                    .WithClientId(registration.ProducerClientId);
            });
            builder.AddConsumer<string, string>(
                (serviceProvider, consumer) =>
                {
                    consumerProvider = serviceProvider;
                    RegistrationSettings registration = serviceProvider.GetRequiredService<RegistrationSettings>();
                    consumer
                        .WithBootstrapServers(registration.BootstrapServers)
                        .WithGroupId(registration.ConsumerGroupId);
                },
                deadLetterQueue => deadLetterQueue.WithTopicSuffix(".provider-dlq"));
            builder.AddAdminClient((serviceProvider, admin) =>
            {
                adminProvider = serviceProvider;
                RegistrationSettings registration = serviceProvider.GetRequiredService<RegistrationSettings>();
                admin
                    .WithBootstrapServers(registration.BootstrapServers)
                    .WithClientId(registration.AdminClientId);
            });
        });

        await Assert.That(producerProvider).IsNull();
        await Assert.That(consumerProvider).IsNull();
        await Assert.That(adminProvider).IsNull();

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKafkaProducer<string, string> producer = provider.GetRequiredService<IKafkaProducer<string, string>>();
        IKafkaConsumer<string, string> consumer = provider.GetRequiredService<IKafkaConsumer<string, string>>();
        IAdminClient admin = provider.GetRequiredService<IAdminClient>();
        DeadLetterOptions deadLetterOptions = provider.GetRequiredKeyedService<DeadLetterOptions>(
            typeof(IKafkaConsumer<string, string>));

        await Assert.That(producerProvider!.GetRequiredService<RegistrationSettings>())
            .IsSameReferenceAs(settings);
        await Assert.That(consumerProvider!.GetRequiredService<RegistrationSettings>())
            .IsSameReferenceAs(settings);
        await Assert.That(adminProvider!.GetRequiredService<RegistrationSettings>())
            .IsSameReferenceAs(settings);
        await Assert.That(GetProducerOptions(producer).ClientId).IsEqualTo(settings.ProducerClientId);
        await Assert.That(GetConsumerOptions(consumer).GroupId).IsEqualTo(settings.ConsumerGroupId);
        await Assert.That(GetAdminOptions(admin).ClientId).IsEqualTo(settings.AdminClientId);
        await Assert.That(deadLetterOptions.TopicSuffix).IsEqualTo(".provider-dlq");
        await Assert.That(deadLetterOptions.BootstrapServers).IsEqualTo(settings.BootstrapServers);
    }

    [Test]
    public async Task ProviderConfiguredKeyedRegistrations_ReceiveServiceProvider()
    {
        var services = new ServiceCollection();
        var settings = new RegistrationSettings(
            "broker1:9092",
            "keyed-producer",
            "keyed-consumer",
            "unused-admin");
        services.AddSingleton(settings);

        services.AddDekaf(builder =>
        {
            builder.AddProducer<string, string>("orders", (serviceProvider, producer) =>
            {
                RegistrationSettings registration = serviceProvider.GetRequiredService<RegistrationSettings>();
                producer
                    .WithBootstrapServers(registration.BootstrapServers)
                    .WithClientId(registration.ProducerClientId);
            });
            builder.AddConsumer<string, string>("orders", (serviceProvider, consumer) =>
            {
                RegistrationSettings registration = serviceProvider.GetRequiredService<RegistrationSettings>();
                consumer
                    .WithBootstrapServers(registration.BootstrapServers)
                    .WithGroupId(registration.ConsumerGroupId);
            });
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKafkaProducer<string, string> producer = provider.GetRequiredKeyedService<IKafkaProducer<string, string>>("orders");
        IKafkaConsumer<string, string> consumer = provider.GetRequiredKeyedService<IKafkaConsumer<string, string>>("orders");

        await Assert.That(GetProducerOptions(producer).ClientId).IsEqualTo(settings.ProducerClientId);
        await Assert.That(GetConsumerOptions(consumer).GroupId).IsEqualTo(settings.ConsumerGroupId);
    }

    [Test]
    public async Task ProviderConfiguredTypedOptions_ApplyBeforeCallback()
    {
        var services = new ServiceCollection();
        var settings = new RegistrationSettings(
            "broker1:9092",
            "typed-provider-producer",
            "typed-provider-consumer",
            "typed-provider-admin");
        services.AddSingleton(settings);

        services.AddDekaf(builder =>
        {
            builder.AddProducer<string, string>(
                new ProducerOptions { BootstrapServers = [settings.BootstrapServers] },
                (serviceProvider, producer) => producer.WithClientId(
                    serviceProvider.GetRequiredService<RegistrationSettings>().ProducerClientId));
            builder.AddConsumer<string, string>(
                new ConsumerOptions
                {
                    BootstrapServers = [settings.BootstrapServers],
                    GroupId = "initial-group"
                },
                (serviceProvider, consumer) => consumer.WithGroupId(
                    serviceProvider.GetRequiredService<RegistrationSettings>().ConsumerGroupId));
            builder.AddAdminClient(
                new AdminClientOptions { BootstrapServers = [settings.BootstrapServers] },
                (serviceProvider, admin) => admin.WithClientId(
                    serviceProvider.GetRequiredService<RegistrationSettings>().AdminClientId));
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions producerOptions = GetProducerOptions(
            provider.GetRequiredService<IKafkaProducer<string, string>>());
        ConsumerOptions consumerOptions = GetConsumerOptions(
            provider.GetRequiredService<IKafkaConsumer<string, string>>());
        AdminClientOptions adminOptions = GetAdminOptions(provider.GetRequiredService<IAdminClient>());

        await Assert.That(producerOptions.BootstrapServers[0]).IsEqualTo(settings.BootstrapServers);
        await Assert.That(producerOptions.ClientId).IsEqualTo(settings.ProducerClientId);
        await Assert.That(consumerOptions.BootstrapServers[0]).IsEqualTo(settings.BootstrapServers);
        await Assert.That(consumerOptions.GroupId).IsEqualTo(settings.ConsumerGroupId);
        await Assert.That(consumerOptions.RecordFilter).IsNull();
        await Assert.That(adminOptions.BootstrapServers[0]).IsEqualTo(settings.BootstrapServers);
        await Assert.That(adminOptions.ClientId).IsEqualTo(settings.AdminClientId);
    }

    [Test]
    public async Task ProviderConfiguredConfiguration_ApplyBeforeCallback()
    {
        var services = new ServiceCollection();
        var settings = new RegistrationSettings(
            "unused:9092",
            "configured-provider-producer",
            "configured-provider-consumer",
            "configured-provider-admin");
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Kafka:Producer:BootstrapServers"] = "producer:9092",
            ["Kafka:Consumer:BootstrapServers"] = "consumer:9092",
            ["Kafka:Consumer:GroupId"] = "initial-group",
            ["Kafka:Admin:BootstrapServers"] = "admin:9092"
        });
        services.AddSingleton(settings);

        services.AddDekaf(builder =>
        {
            builder.AddProducer<string, string>(
                configuration.GetSection("Kafka:Producer"),
                (serviceProvider, producer) => producer.WithClientId(
                    serviceProvider.GetRequiredService<RegistrationSettings>().ProducerClientId));
            builder.AddConsumer<string, string>(
                configuration.GetSection("Kafka:Consumer"),
                (serviceProvider, consumer) => consumer.WithGroupId(
                    serviceProvider.GetRequiredService<RegistrationSettings>().ConsumerGroupId));
            builder.AddAdminClient(
                configuration.GetSection("Kafka:Admin"),
                (serviceProvider, admin) => admin.WithClientId(
                    serviceProvider.GetRequiredService<RegistrationSettings>().AdminClientId));
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions producerOptions = GetProducerOptions(
            provider.GetRequiredService<IKafkaProducer<string, string>>());
        ConsumerOptions consumerOptions = GetConsumerOptions(
            provider.GetRequiredService<IKafkaConsumer<string, string>>());
        AdminClientOptions adminOptions = GetAdminOptions(provider.GetRequiredService<IAdminClient>());

        await Assert.That(producerOptions.BootstrapServers[0]).IsEqualTo("producer:9092");
        await Assert.That(producerOptions.ClientId).IsEqualTo(settings.ProducerClientId);
        await Assert.That(consumerOptions.BootstrapServers[0]).IsEqualTo("consumer:9092");
        await Assert.That(consumerOptions.GroupId).IsEqualTo(settings.ConsumerGroupId);
        await Assert.That(adminOptions.BootstrapServers[0]).IsEqualTo("admin:9092");
        await Assert.That(adminOptions.ClientId).IsEqualTo(settings.AdminClientId);
    }

    [Test]
    public async Task ProviderConfiguredConsumer_StateIsIsolatedPerServiceProvider()
    {
        var services = new ServiceCollection();
        int settingsSequence = 0;
        services.AddSingleton(_ =>
        {
            int id = Interlocked.Increment(ref settingsSequence);
            return new RegistrationSettings($"broker{id}:9092", $"producer-{id}", $"consumer-{id}", $"admin-{id}");
        });

        services.AddDekaf(builder => builder.AddConsumer<string, string>(
            (serviceProvider, consumer) =>
            {
                RegistrationSettings settings = serviceProvider.GetRequiredService<RegistrationSettings>();
                consumer
                    .WithBootstrapServers(settings.BootstrapServers)
                    .WithGroupId(settings.ConsumerGroupId);
            },
            deadLetterQueue => deadLetterQueue.WithTopicSuffix(".provider-dlq")));

        await using ServiceProvider firstProvider = services.BuildServiceProvider();
        await using ServiceProvider secondProvider = services.BuildServiceProvider();

        _ = firstProvider.GetRequiredService<IKafkaConsumer<string, string>>();
        _ = secondProvider.GetRequiredService<IKafkaConsumer<string, string>>();

        DeadLetterOptions firstDeadLetterOptions = firstProvider.GetRequiredKeyedService<DeadLetterOptions>(
            typeof(IKafkaConsumer<string, string>));
        DeadLetterOptions secondDeadLetterOptions = secondProvider.GetRequiredKeyedService<DeadLetterOptions>(
            typeof(IKafkaConsumer<string, string>));

        await Assert.That(firstDeadLetterOptions.BootstrapServers)
            .IsEqualTo(firstProvider.GetRequiredService<RegistrationSettings>().BootstrapServers);
        await Assert.That(secondDeadLetterOptions.BootstrapServers)
            .IsEqualTo(secondProvider.GetRequiredService<RegistrationSettings>().BootstrapServers);
        await Assert.That(firstDeadLetterOptions.BootstrapServers)
            .IsNotEqualTo(secondDeadLetterOptions.BootstrapServers);
    }

    [Test]
    public async Task ProviderConfiguredKeyedOptionsAndConfiguration_ApplyBeforeCallback()
    {
        var services = new ServiceCollection();
        var settings = new RegistrationSettings(
            "settings:9092",
            "provider-producer",
            "provider-consumer",
            "unused-admin");
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Producer:BootstrapServers"] = "configured-producer:9092",
            ["Consumer:BootstrapServers"] = "configured-consumer:9092",
            ["Consumer:GroupId"] = "configured-group"
        });
        services.AddSingleton(settings);

        services.AddDekaf(builder =>
        {
            builder.AddProducer<string, string>(
                "typed",
                new ProducerOptions { BootstrapServers = ["typed-producer:9092"] },
                (serviceProvider, producer) => producer.WithClientId(
                    serviceProvider.GetRequiredService<RegistrationSettings>().ProducerClientId));
            builder.AddConsumer<string, string>(
                "typed",
                new ConsumerOptions
                {
                    BootstrapServers = ["typed-consumer:9092"],
                    GroupId = "typed-group"
                },
                (serviceProvider, consumer) => consumer.WithGroupId(
                    serviceProvider.GetRequiredService<RegistrationSettings>().ConsumerGroupId));
            builder.AddProducer<string, string>(
                "configured",
                configuration.GetSection("Producer"),
                (serviceProvider, producer) => producer.WithClientId(
                    serviceProvider.GetRequiredService<RegistrationSettings>().ProducerClientId));
            builder.AddConsumer<string, string>(
                "configured",
                configuration.GetSection("Consumer"),
                (serviceProvider, consumer) => consumer.WithGroupId(
                    serviceProvider.GetRequiredService<RegistrationSettings>().ConsumerGroupId));
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions typedProducer = GetProducerOptions(
            provider.GetRequiredKeyedService<IKafkaProducer<string, string>>("typed"));
        ConsumerOptions typedConsumer = GetConsumerOptions(
            provider.GetRequiredKeyedService<IKafkaConsumer<string, string>>("typed"));
        ProducerOptions configuredProducer = GetProducerOptions(
            provider.GetRequiredKeyedService<IKafkaProducer<string, string>>("configured"));
        ConsumerOptions configuredConsumer = GetConsumerOptions(
            provider.GetRequiredKeyedService<IKafkaConsumer<string, string>>("configured"));

        await Assert.That(typedProducer.BootstrapServers[0]).IsEqualTo("typed-producer:9092");
        await Assert.That(typedProducer.MetadataMaxIdleMs).IsEqualTo(300_000);
        await Assert.That(typedProducer.ClientId).IsEqualTo(settings.ProducerClientId);
        await Assert.That(typedConsumer.BootstrapServers[0]).IsEqualTo("typed-consumer:9092");
        await Assert.That(typedConsumer.GroupId).IsEqualTo(settings.ConsumerGroupId);
        await Assert.That(typedConsumer.PartitionStopTimeout).IsEqualTo(TimeSpan.FromSeconds(5));
        await Assert.That(configuredProducer.BootstrapServers[0]).IsEqualTo("configured-producer:9092");
        await Assert.That(configuredProducer.MetadataMaxIdleMs).IsEqualTo(300_000);
        await Assert.That(configuredProducer.ClientId).IsEqualTo(settings.ProducerClientId);
        await Assert.That(configuredConsumer.BootstrapServers[0]).IsEqualTo("configured-consumer:9092");
        await Assert.That(configuredConsumer.GroupId).IsEqualTo(settings.ConsumerGroupId);
        await Assert.That(configuredConsumer.PartitionStopTimeout).IsEqualTo(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task ProviderConfiguredConfluentConfiguration_AppliesBeforeCallback()
    {
        var services = new ServiceCollection();
        var settings = new RegistrationSettings(
            "unused:9092",
            "provider-producer",
            "provider-consumer",
            "unused-admin");
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Producer:BootstrapServers"] = "confluent-producer:9092",
            ["Producer:ClientId"] = "initial-producer",
            ["Consumer:BootstrapServers"] = "confluent-consumer:9092",
            ["Consumer:GroupId"] = "initial-consumer"
        });
        services.AddSingleton(settings);

        services.AddDekaf(builder =>
        {
            builder.AddProducerFromConfluentConfig<string, string>(
                configuration.GetSection("Producer"),
                (serviceProvider, producer) => producer.WithClientId(
                    serviceProvider.GetRequiredService<RegistrationSettings>().ProducerClientId));
            builder.AddConsumerFromConfluentConfig<string, string>(
                configuration.GetSection("Consumer"),
                (serviceProvider, consumer) => consumer.WithGroupId(
                    serviceProvider.GetRequiredService<RegistrationSettings>().ConsumerGroupId));
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions producer = GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>());
        ConsumerOptions consumer = GetConsumerOptions(provider.GetRequiredService<IKafkaConsumer<string, string>>());

        await Assert.That(producer.BootstrapServers[0]).IsEqualTo("confluent-producer:9092");
        await Assert.That(producer.ClientId).IsEqualTo(settings.ProducerClientId);
        await Assert.That(consumer.BootstrapServers[0]).IsEqualTo("confluent-consumer:9092");
        await Assert.That(consumer.GroupId).IsEqualTo(settings.ConsumerGroupId);
    }

    [Test]
    public async Task ExistingNullCallbacks_RemainSourceCompatible()
    {
        var services = new ServiceCollection();
        var producerOptions = new ProducerOptions { BootstrapServers = ["localhost:9092"] };
        var consumerOptions = new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            GroupId = "group"
        };
        var adminOptions = new AdminClientOptions { BootstrapServers = ["localhost:9092"] };
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["BootstrapServers"] = "localhost:9092",
            ["GroupId"] = "group"
        });
        IConfigurationRoot confluentProducerConfiguration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["BootstrapServers"] = "localhost:9092"
        });

        services.AddDekaf(builder =>
        {
            builder.AddProducer<string, string>(producerOptions, null);
            builder.AddProducer<string, string>("typed", producerOptions, null);
            builder.AddProducer<string, string>(configuration, null);
            builder.AddProducer<string, string>("configured", configuration, null);
            builder.AddProducerFromConfluentConfig<string, string>(confluentProducerConfiguration, null);
            builder.AddProducerFromConfluentConfig<string, string>("confluent", confluentProducerConfiguration, null);
            builder.AddConsumer<string, string>(consumerOptions, null, _ =>
            {
            });
            builder.AddConsumer<string, string>("typed", consumerOptions, null, _ =>
            {
            });
            builder.AddConsumer<string, string>(configuration, null, _ =>
            {
            });
            builder.AddConsumer<string, string>("configured", configuration, null, _ =>
            {
            });
            builder.AddConsumerFromConfluentConfig<string, string>(configuration, null, _ =>
            {
            });
            builder.AddConsumerFromConfluentConfig<string, string>("confluent", configuration, null, _ =>
            {
            });
            builder.AddAdminClient(adminOptions, null);
            builder.AddAdminClient(configuration, null);
        });

        await Assert.That(services).IsNotEmpty();
    }

    [Test]
    public async Task AddProducer_RegistersAsSingleton()
    {
        var services = new ServiceCollection();

        services.AddDekaf(builder => builder.AddProducer<string, string>(p => p.WithBootstrapServers("localhost:9092")));

        ServiceDescriptor? descriptor = services.FirstOrDefault(d => d.ServiceType == typeof(IKafkaProducer<string, string>));
        await Assert.That(descriptor).IsNotNull();
        await Assert.That(descriptor!.Lifetime).IsEqualTo(ServiceLifetime.Singleton);
    }

    [Test]
    public async Task AddProducer_MultipleTimes_BothRegistered()
    {
        var services = new ServiceCollection();

        services.AddDekaf(builder =>
        {
            builder.AddProducer<string, string>(p => p.WithBootstrapServers("localhost:9092"));
            builder.AddProducer<string, int>(p => p
                .WithBootstrapServers("localhost:9092")
                .WithValueSerializer(Dekaf.Serialization.Serializers.Int32));
        });

        ServiceDescriptor? stringDescriptor = services.FirstOrDefault(d => d.ServiceType == typeof(IKafkaProducer<string, string>));
        ServiceDescriptor? intDescriptor = services.FirstOrDefault(d => d.ServiceType == typeof(IKafkaProducer<string, int>));
        await Assert.That(stringDescriptor).IsNotNull();
        await Assert.That(intDescriptor).IsNotNull();
    }

    [Test]
    public async Task AddProducer_WithServiceKeys_RegistersDistinctKeyedProducers()
    {
        var services = new ServiceCollection();

        services.AddDekaf(builder =>
        {
            builder.AddProducer<string, string>("orders", p => p
                .WithBootstrapServers("localhost:9092")
                .WithClientId("orders-producer"));
            builder.AddProducer<string, string>("payments", p => p
                .WithBootstrapServers("localhost:9092")
                .WithClientId("payments-producer"));
        });

        ServiceProvider provider = services.BuildServiceProvider();
        IKafkaProducer<string, string> orders = provider.GetRequiredKeyedService<IKafkaProducer<string, string>>("orders");
        IKafkaProducer<string, string> payments = provider.GetRequiredKeyedService<IKafkaProducer<string, string>>("payments");

        await Assert.That(orders).IsNotSameReferenceAs(payments);
        await Assert.That(GetProducerOptions(orders).ClientId).IsEqualTo("orders-producer");
        await Assert.That(GetProducerOptions(payments).ClientId).IsEqualTo("payments-producer");
        await Assert.That(provider.GetServices<IKafkaProducer<string, string>>().Count()).IsEqualTo(0);
    }

    [Test]
    public async Task AddProducer_DefaultAndKeyed_CanCoexistForSameGenericType()
    {
        var services = new ServiceCollection();

        services.AddDekaf(builder =>
        {
            builder.AddProducer<string, string>(p => p
                .WithBootstrapServers("localhost:9092")
                .WithClientId("default-producer"));
            builder.AddProducer<string, string>("orders", p => p
                .WithBootstrapServers("localhost:9092")
                .WithClientId("orders-producer"));
        });

        ServiceProvider provider = services.BuildServiceProvider();
        IKafkaProducer<string, string> defaultProducer = provider.GetRequiredService<IKafkaProducer<string, string>>();
        IKafkaProducer<string, string> ordersProducer = provider.GetRequiredKeyedService<IKafkaProducer<string, string>>("orders");

        await Assert.That(defaultProducer).IsNotSameReferenceAs(ordersProducer);
        await Assert.That(GetProducerOptions(defaultProducer).ClientId).IsEqualTo("default-producer");
        await Assert.That(GetProducerOptions(ordersProducer).ClientId).IsEqualTo("orders-producer");
    }

    [Test]
    public async Task AddProducer_WithServiceKeyAndConfigurationSection_BindsOptions()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Kafka:Producers:Orders:BootstrapServers"] = "broker1:9092",
            ["Kafka:Producers:Orders:ClientId"] = "orders-producer"
        });

        services.AddDekaf(builder =>
        {
            builder.AddProducer<string, string>(
                "orders",
                configuration.GetSection("Kafka:Producers:Orders"));
        });

        ServiceProvider provider = services.BuildServiceProvider();
        IKafkaProducer<string, string> producer = provider.GetRequiredKeyedService<IKafkaProducer<string, string>>("orders");
        ProducerOptions options = GetProducerOptions(producer);

        await Assert.That(options.BootstrapServers[0]).IsEqualTo("broker1:9092");
        await Assert.That(options.ClientId).IsEqualTo("orders-producer");
    }

    [Test]
    public async Task AddProducerFromConfluentConfig_TranslatesProducerAndSecurityOptions()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Aspire:Confluent:Kafka:Producer:Config:BootstrapServers"] = "broker1:9092,broker2:9092",
            ["Aspire:Confluent:Kafka:Producer:Config:ClientId"] = "aspire-producer",
            ["Aspire:Confluent:Kafka:Producer:Config:Acks"] = "Leader",
            ["Aspire:Confluent:Kafka:Producer:Config:EnableIdempotence"] = "false",
            ["Aspire:Confluent:Kafka:Producer:Config:LingerMs"] = "17",
            ["Aspire:Confluent:Kafka:Producer:Config:BatchSize"] = "65536",
            ["Aspire:Confluent:Kafka:Producer:Config:BatchNumMessages"] = "200",
            ["Aspire:Confluent:Kafka:Producer:Config:QueueBufferingMaxKbytes"] = "2048",
            ["Aspire:Confluent:Kafka:Producer:Config:QueueBufferingMaxMessages"] = "5000",
            ["Aspire:Confluent:Kafka:Producer:Config:MessageTimeoutMs"] = "45000",
            ["Aspire:Confluent:Kafka:Producer:Config:RequestTimeoutMs"] = "30000",
            ["Aspire:Confluent:Kafka:Producer:Config:SocketTimeoutMs"] = "10000",
            ["Aspire:Confluent:Kafka:Producer:Config:TopicMetadataPropagationMaxMs"] = "9000",
            ["Aspire:Confluent:Kafka:Producer:Config:MessageSendMaxRetries"] = "12",
            ["Aspire:Confluent:Kafka:Producer:Config:MaxInFlight"] = "3",
            ["Aspire:Confluent:Kafka:Producer:Config:CompressionType"] = "Zstd",
            ["Aspire:Confluent:Kafka:Producer:Config:Partitioner"] = "Murmur2Random",
            ["Aspire:Confluent:Kafka:Producer:Config:MetadataMaxAgeMs"] = "90000",
            ["Aspire:Confluent:Kafka:Producer:Config:SocketConnectionSetupTimeoutMs"] = "7000",
            ["Aspire:Confluent:Kafka:Producer:Config:SocketKeepaliveEnable"] = "true",
            ["Aspire:Confluent:Kafka:Producer:Config:EnableMetricsPush"] = "false",
            ["Aspire:Confluent:Kafka:Producer:Config:SocketNagleDisable"] = "true",
            ["Aspire:Confluent:Kafka:Producer:Config:SocketSendBufferBytes"] = "32768",
            ["Aspire:Confluent:Kafka:Producer:Config:SecurityProtocol"] = "SaslSsl",
            ["Aspire:Confluent:Kafka:Producer:Config:SaslMechanism"] = "ScramSha512",
            ["Aspire:Confluent:Kafka:Producer:Config:SaslUsername"] = "user",
            ["Aspire:Confluent:Kafka:Producer:Config:SaslPassword"] = "password",
            ["Aspire:Confluent:Kafka:Producer:Config:SslCaLocation"] = "ca.pem",
            ["Aspire:Confluent:Kafka:Producer:Config:SslEndpointIdentificationAlgorithm"] = "None"
        });

        services.AddDekaf(builder => builder.AddProducerFromConfluentConfig<string, string>(
            configuration.GetSection("Aspire:Confluent:Kafka:Producer:Config")));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions options = GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>());

        await Assert.That(options.BootstrapServers).IsEquivalentTo(["broker1:9092", "broker2:9092"]);
        await Assert.That(options.ClientId).IsEqualTo("aspire-producer");
        await Assert.That(options.Acks).IsEqualTo(Acks.Leader);
        await Assert.That(options.EnableIdempotence).IsFalse();
        await Assert.That(options.LingerMs).IsEqualTo(17);
        await Assert.That(options.BatchSize).IsEqualTo(65536);
        await Assert.That(options.MaxRecordsPerBatch).IsEqualTo(200);
        await Assert.That(options.BufferMemory).IsEqualTo(2UL * 1024 * 1024);
        await Assert.That(options.MaxBufferedRecords).IsEqualTo(5000);
        await Assert.That(options.DeliveryTimeoutMs).IsEqualTo(45000);
        await Assert.That(options.RequestTimeoutMs).IsEqualTo(30000);
        await Assert.That(options.ResponseTimeoutMs).IsEqualTo(10000);
        await Assert.That(options.TopicMetadataPropagationTimeoutMs).IsEqualTo(9000);
        await Assert.That(options.Retries).IsEqualTo(12);
        await Assert.That(options.MaxInFlightRequestsPerConnection).IsEqualTo(3);
        await Assert.That(options.CompressionType).IsEqualTo(CompressionType.Zstd);
        await Assert.That(options.Partitioner).IsEqualTo(PartitionerType.Murmur2Random);
        await Assert.That(options.ConnectionTimeout).IsEqualTo(TimeSpan.FromSeconds(7));
        await Assert.That(options.EnableTcpKeepAlive).IsTrue();
        await Assert.That(options.SocketSendBufferBytes).IsEqualTo(32768);
        await Assert.That(options.EnableMetricsPush).IsFalse();
        await Assert.That(options.UseTls).IsTrue();
        await Assert.That(options.TlsConfig!.CaCertificatePath).IsEqualTo("ca.pem");
        await Assert.That(options.TlsConfig.ValidateServerCertificateHostName).IsFalse();
        await Assert.That(options.SaslMechanism).IsEqualTo(SaslMechanism.ScramSha512);
        await Assert.That(options.SaslUsername).IsEqualTo("user");
        await Assert.That(options.SaslPassword).IsEqualTo("password");
    }

    [Test]
    public async Task AddProducerFromConfluentConfig_FluentConfigurationWins()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092",
            ["Config:ClientId"] = "json-client"
        });

        services.AddDekaf(builder => builder.AddProducerFromConfluentConfig<string, string>(
            configuration.GetSection("Config"),
            producer => producer.WithClientId("fluent-client")));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions options = GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>());
        await Assert.That(options.ClientId).IsEqualTo("fluent-client");
    }

    [Test]
    public async Task AddProducerFromConfluentConfig_KeyedRegistration_BindsOptions()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092",
            ["Config:ClientId"] = "keyed-client"
        });

        services.AddDekaf(builder => builder.AddProducerFromConfluentConfig<string, string>(
            "orders",
            configuration.GetSection("Config")));

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKafkaProducer<string, string> producer = provider.GetRequiredKeyedService<IKafkaProducer<string, string>>("orders");
        await Assert.That(GetProducerOptions(producer).ClientId).IsEqualTo("keyed-client");
    }

    [Test]
    public async Task AddProducerFromConfluentConfig_UsesConfluentIdempotenceDefault()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092",
            ["Config:Acks"] = "None"
        });

        services.AddDekaf(builder => builder.AddProducerFromConfluentConfig<string, string>(
            configuration.GetSection("Config")));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions options = GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>());
        await Assert.That(options.EnableIdempotence).IsFalse();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task AddProducerFromConfluentConfig_UsesConfluentPartitionerDefault(bool keyed, bool providerAware)
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092"
        });
        IConfigurationSection section = configuration.GetSection("Config");

        services.AddDekaf(builder =>
        {
            if (keyed && providerAware)
            {
                builder.AddProducerFromConfluentConfig<string, string>("orders", section, (_, _) =>
                {
                });
            }
            else if (keyed)
            {
                builder.AddProducerFromConfluentConfig<string, string>("orders", section);
            }
            else if (providerAware)
            {
                builder.AddProducerFromConfluentConfig<string, string>(section, (_, _) =>
                {
                });
            }
            else
            {
                builder.AddProducerFromConfluentConfig<string, string>(section);
            }
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKafkaProducer<string, string> producer = keyed
            ? provider.GetRequiredKeyedService<IKafkaProducer<string, string>>("orders")
            : provider.GetRequiredService<IKafkaProducer<string, string>>();
        await Assert.That(GetProducerOptions(producer).Partitioner).IsEqualTo(PartitionerType.ConsistentRandom);
    }

    [Test]
    public async Task AddProducerFromConfluentConfig_FluentPartitionerOverridesConfluentDefault()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092"
        });

        services.AddDekaf(builder => builder.AddProducerFromConfluentConfig<string, string>(
            configuration.GetSection("Config"),
            producer => producer.WithPartitioner(PartitionerType.Default)));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions options = GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>());
        await Assert.That(options.Partitioner).IsEqualTo(PartitionerType.Default);
    }

    [Test]
    [Arguments("-1", Acks.All)]
    [Arguments(" -1", Acks.All)]
    [Arguments("0", Acks.None)]
    [Arguments("1", Acks.Leader)]
    [Arguments("All", Acks.All)]
    [Arguments("leader", Acks.Leader)]
    public async Task AddProducerFromConfluentConfig_TranslatesAcks(string configuredValue, Acks expected)
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092",
            ["Config:Acks"] = configuredValue,
            ["Config:EnableIdempotence"] = "false"
        });

        services.AddDekaf(builder => builder.AddProducerFromConfluentConfig<string, string>(
            configuration.GetSection("Config")));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions options = GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>());
        await Assert.That(options.Acks).IsEqualTo(expected);
    }

    [Test]
    [Arguments("-2")]
    [Arguments("-5")]
    [Arguments("--1")]
    [Arguments("1-")]
    public async Task AddProducerFromConfluentConfig_InvalidNumericAcks_FailsFast(string configuredValue)
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092",
            ["Config:Acks"] = configuredValue
        });

        await Assert.That(() => services.AddDekaf(builder =>
                builder.AddProducerFromConfluentConfig<string, string>(configuration.GetSection("Config"))))
            .Throws<NotSupportedException>()
            .WithMessageContaining("Acks");
    }

    [Test]
    public async Task AddProducerFromConfluentConfig_NumericAcksAllowsFluentOverride()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092",
            ["Config:Acks"] = "-1",
            ["Config:EnableIdempotence"] = "false"
        });

        services.AddDekaf(builder => builder.AddProducerFromConfluentConfig<string, string>(
            configuration.GetSection("Config"),
            (_, producer) => producer.WithAcks(Acks.Leader)));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions options = GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>());
        await Assert.That(options.Acks).IsEqualTo(Acks.Leader);
    }

    [Test]
    public async Task AddProducerFromConfluentConfig_TransactionalIdEnablesIdempotenceByDefault()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092",
            ["Config:TransactionalId"] = "transactional-producer"
        });

        services.AddDekaf(builder => builder.AddProducerFromConfluentConfig<string, string>(
            configuration.GetSection("Config")));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions options = GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>());
        await Assert.That(options.EnableIdempotence).IsTrue();
        await Assert.That(options.TransactionalId).IsEqualTo("transactional-producer");
    }

    [Test]
    public async Task AddProducerFromConfluentConfig_DefaultCompressionLevelUsesCodecDefault()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092",
            ["Config:CompressionType"] = "Gzip",
            ["Config:CompressionLevel"] = "-1"
        });

        services.AddDekaf(builder => builder.AddProducerFromConfluentConfig<string, string>(
            configuration.GetSection("Config")));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions options = GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>());
        await Assert.That(options.CompressionType).IsEqualTo(CompressionType.Gzip);
        await Assert.That(options.CompressionLevel).IsNull();
    }

    [Test]
    [Arguments("fnv1a", PartitionerType.Fnv1A)]
    [Arguments("fnv1a_random", PartitionerType.Fnv1ARandom)]
    [Arguments("fnv1a-random", PartitionerType.Fnv1ARandom)]
    public async Task AddProducerFromConfluentConfig_TranslatesFnvPartitioners(
        string configuredValue,
        PartitionerType expected)
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092",
            ["Config:Partitioner"] = configuredValue
        });

        services.AddDekaf(builder => builder.AddProducerFromConfluentConfig<string, string>(
            configuration.GetSection("Config")));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions options = GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>());
        await Assert.That(options.Partitioner).IsEqualTo(expected);
    }

    [Test]
    public async Task AddProducerFromConfluentConfig_UnsupportedProperty_FailsFast()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092",
            ["Config:EnableBackgroundPoll"] = "false"
        });

        await Assert.That(() => services.AddDekaf(builder =>
                builder.AddProducerFromConfluentConfig<string, string>(configuration.GetSection("Config"))))
            .Throws<NotSupportedException>()
            .WithMessageContaining("EnableBackgroundPoll");
    }

    [Test]
    [Arguments("MessageTimeoutMs", "0")]
    [Arguments("SocketNagleDisable", "false")]
    [Arguments("CompressionType", "Brotli")]
    [Arguments("Partitioner", "RoundRobin")]
    public async Task AddProducerFromConfluentConfig_InexactValue_FailsFast(
        string property,
        string value)
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092",
            [$"Config:{property}"] = value
        });

        await Assert.That(() => services.AddDekaf(builder =>
                builder.AddProducerFromConfluentConfig<string, string>(configuration.GetSection("Config"))))
            .Throws<NotSupportedException>()
            .WithMessageContaining(property);
    }

    [Test]
    public async Task AddProducerFromConfluentConfig_ZeroConnectionIdle_DisablesReaping()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092",
            ["Config:ConnectionsMaxIdleMs"] = "0"
        });

        services.AddDekaf(builder => builder.AddProducerFromConfluentConfig<string, string>(
            configuration.GetSection("Config")));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions options = GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>());
        await Assert.That(options.ConnectionsMaxIdleMs).IsEqualTo(-1);
    }

    [Test]
    public async Task AddProducerFromConfluentConfig_TranslatesOidcSecurity()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092",
            ["Config:SecurityProtocol"] = "SaslSsl",
            ["Config:SaslMechanism"] = "OAuthBearer",
            ["Config:SaslOauthbearerMethod"] = "Oidc",
            ["Config:SaslOauthbearerGrantType"] = "ClientCredentials",
            ["Config:SaslOauthbearerTokenEndpointUrl"] = "https://identity.example/token",
            ["Config:SaslOauthbearerClientId"] = "client-id",
            ["Config:SaslOauthbearerClientSecret"] = "client-secret",
            ["Config:SaslOauthbearerScope"] = "kafka"
        });

        services.AddDekaf(builder => builder.AddProducerFromConfluentConfig<string, string>(
            configuration.GetSection("Config")));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions options = GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>());
        await Assert.That(options.SaslMechanism).IsEqualTo(SaslMechanism.OAuthBearer);
        await Assert.That(options.OAuthBearerConfig!.TokenEndpointUrl)
            .IsEqualTo("https://identity.example/token");
        await Assert.That(options.OAuthBearerConfig.ClientId).IsEqualTo("client-id");
        await Assert.That(options.OAuthBearerConfig.ClientSecret).IsEqualTo("client-secret");
        await Assert.That(options.OAuthBearerConfig.Scope).IsEqualTo("kafka");
    }

    [Test]
    [Arguments("0", SaslMechanism.Gssapi)]
    [Arguments("1", SaslMechanism.Plain)]
    [Arguments("2", SaslMechanism.ScramSha256)]
    [Arguments("3", SaslMechanism.ScramSha512)]
    [Arguments("4", SaslMechanism.OAuthBearer)]
    [Arguments("GSSAPI", SaslMechanism.Gssapi)]
    [Arguments("PLAIN", SaslMechanism.Plain)]
    [Arguments("SCRAM-SHA-256", SaslMechanism.ScramSha256)]
    [Arguments("SCRAM-SHA-512", SaslMechanism.ScramSha512)]
    [Arguments("OAUTHBEARER", SaslMechanism.OAuthBearer)]
    public async Task AddProducerFromConfluentConfig_TranslatesSaslMechanismWithConfluentNumbering(
        string configuredValue,
        SaslMechanism expected)
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092",
            ["Config:SecurityProtocol"] = "SaslPlaintext",
            ["Config:SaslMechanism"] = configuredValue,
            ["Config:SaslUsername"] = "user",
            ["Config:SaslPassword"] = "password",
            ["Config:SaslOauthbearerMethod"] = "Oidc",
            ["Config:SaslOauthbearerTokenEndpointUrl"] = "https://identity.example/token",
            ["Config:SaslOauthbearerClientId"] = "client-id"
        });

        services.AddDekaf(builder => builder.AddProducerFromConfluentConfig<string, string>(
            configuration.GetSection("Config")));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions options = GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>());
        await Assert.That(options.SaslMechanism).IsEqualTo(expected);
    }

    [Test]
    [Arguments("5")]
    [Arguments("-1")]
    [Arguments("None")]
    [Arguments("AwsMskIam")]
    public async Task AddProducerFromConfluentConfig_UnsupportedSaslMechanism_FailsFast(string configuredValue)
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092",
            ["Config:SecurityProtocol"] = "SaslPlaintext",
            ["Config:SaslMechanism"] = configuredValue,
            ["Config:SaslUsername"] = "user",
            ["Config:SaslPassword"] = "password"
        });

        await Assert.That(() => services.AddDekaf(builder =>
                builder.AddProducerFromConfluentConfig<string, string>(
                    configuration.GetSection("Config"))))
            .Throws<NotSupportedException>()
            .WithMessageContaining("SaslMechanism");
    }

    [Test]
    [Arguments("0", false)]
    [Arguments("1", true)]
    [Arguments("None", false)]
    [Arguments("https", true)]
    public async Task AddProducerFromConfluentConfig_TranslatesSslEndpointIdentificationAlgorithm(
        string configuredValue,
        bool expected)
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092",
            ["Config:SecurityProtocol"] = "Ssl",
            ["Config:SslEndpointIdentificationAlgorithm"] = configuredValue
        });

        services.AddDekaf(builder => builder.AddProducerFromConfluentConfig<string, string>(
            configuration.GetSection("Config")));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions options = GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>());
        await Assert.That(options.TlsConfig!.ValidateServerCertificateHostName).IsEqualTo(expected);
    }

    [Test]
    [Arguments("2")]
    [Arguments("-1")]
    [Arguments("Strict")]
    public async Task AddProducerFromConfluentConfig_UnsupportedSslEndpointIdentificationAlgorithm_FailsFast(
        string configuredValue)
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092",
            ["Config:SecurityProtocol"] = "Ssl",
            ["Config:SslEndpointIdentificationAlgorithm"] = configuredValue
        });

        await Assert.That(() => services.AddDekaf(builder =>
                builder.AddProducerFromConfluentConfig<string, string>(
                    configuration.GetSection("Config"))))
            .Throws<NotSupportedException>()
            .WithMessageContaining("SslEndpointIdentificationAlgorithm");
    }

    [Test]
    [Arguments("SslCaLocation", "ca.pem", "TLS")]
    [Arguments("SaslUsername", "user", "SASL")]
    public async Task AddProducerFromConfluentConfig_SecuritySettingWithoutProtocol_FailsFast(
        string property,
        string value,
        string expectedMessage)
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092",
            [$"Config:{property}"] = value
        });

        await Assert.That(() => services.AddDekaf(builder =>
                builder.AddProducerFromConfluentConfig<string, string>(
                    configuration.GetSection("Config"))))
            .Throws<InvalidOperationException>()
            .WithMessageContaining(expectedMessage);
    }

    [Test]
    public async Task AddProducerFromConfluentConfig_CertificateAndKeystore_FailsFast()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092",
            ["Config:SecurityProtocol"] = "Ssl",
            ["Config:SslCertificateLocation"] = "client.pem",
            ["Config:SslKeystoreLocation"] = "client.p12"
        });

        await Assert.That(() => services.AddDekaf(builder =>
                builder.AddProducerFromConfluentConfig<string, string>(
                    configuration.GetSection("Config"))))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("cannot both be configured");
    }

    [Test]
    [Arguments("SaslUsername", "user")]
    [Arguments("SaslPassword", "password")]
    public async Task AddProducerFromConfluentConfig_IncompletePlainCredentials_FailsFast(
        string property,
        string value)
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092",
            ["Config:SecurityProtocol"] = "SaslPlaintext",
            ["Config:SaslMechanism"] = "Plain",
            [$"Config:{property}"] = value
        });

        await Assert.That(() => services.AddDekaf(builder =>
                builder.AddProducerFromConfluentConfig<string, string>(
                    configuration.GetSection("Config"))))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("SaslUsername and SaslPassword");
    }

    [Test]
    public async Task AddProducer_WithTypedConnectionsMaxIdleBelowMinusOne_Throws()
    {
        var services = new ServiceCollection();
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ConnectionsMaxIdleMs = -2
        };

        await Assert.That(() => services.AddDekaf(builder => builder.AddProducer<string, string>(options)))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(null)]
    [Arguments(256UL * 1024 * 1024)]
    [Arguments(1024UL * 1024)]
    public async Task AddProducer_WithTypedOptions_OnlyExplicitLimitDisablesAutoTuning(ulong? limit)
    {
        var services = new ServiceCollection();
        ProducerOptions options = limit is ulong value
            ? new ProducerOptions { BootstrapServers = ["localhost:9092"], BufferMemory = value }
            : new ProducerOptions { BootstrapServers = ["localhost:9092"] };
        services.AddDekaf(builder => builder.AddProducer<string, string>(options));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions bound = GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>());

        await Assert.That(bound.IsAutoTuned).IsEqualTo(limit is null);

        if (limit.HasValue)
        {
            await Assert.That(bound.BufferMemory).IsEqualTo(limit.Value);
        }
    }

    [Test]
    public async Task AddProducer_WithTypedOptions_BindsOptions()
    {
        var services = new ServiceCollection();
        Func<CancellationToken, ValueTask<SaslCredentials>> credentialProvider =
            _ => ValueTask.FromResult(new SaslCredentials("rotated-user", "rotated-password"));
        var options = new ProducerOptions
        {
            BootstrapServers = ["broker1:9092"],
            ClientId = "typed-producer",
            ConnectionsMaxIdleMs = -1,
            LingerMs = 7,
            RequestTimeoutMs = 4_000,
            ResponseTimeoutMs = 3_000,
            DeliveryTimeoutMs = 5_000,
            DeliveryLatencyTargetMs = 23,
            MetadataMaxIdleMs = 1000,
            EnableAdaptiveConnections = false,
            IgnorePartitionerKeys = true,
            EnableAdaptivePartitioning = false,
            PartitionerAvailabilityTimeoutMs = 1250,
            ClientRack = "rack-a",
            EnableRackAwarePartitioning = true,
            ConnectionTimeout = TimeSpan.FromSeconds(7),
            ConnectionTimeoutMax = TimeSpan.FromSeconds(21),
            UseTls = true,
            SaslMechanism = SaslMechanism.ScramSha512,
            SaslUsername = "producer-user",
            SaslPassword = "producer-password",
            SaslScramTokenAuth = true,
            SaslScramMaxIterations = 8192,
            SaslCredentialProvider = credentialProvider
        };

        services.AddDekaf(builder => builder.AddProducer<string, string>(options, producer => producer.WithClientId("override-producer")));

        ServiceProvider provider = services.BuildServiceProvider();
        IKafkaProducer<string, string> producer = provider.GetRequiredService<IKafkaProducer<string, string>>();
        ProducerOptions boundOptions = GetProducerOptions(producer);

        await Assert.That(boundOptions.BootstrapServers[0]).IsEqualTo("broker1:9092");
        await Assert.That(boundOptions.ClientId).IsEqualTo("override-producer");
        await Assert.That(boundOptions.ConnectionsMaxIdleMs).IsEqualTo(-1);
        await Assert.That(boundOptions.LingerMs).IsEqualTo(7);
        await Assert.That(boundOptions.RequestTimeoutMs).IsEqualTo(4_000);
        await Assert.That(boundOptions.ResponseTimeoutMs).IsEqualTo(3_000);
        await Assert.That(boundOptions.DeliveryTimeoutMs).IsEqualTo(5_000);
        await Assert.That(boundOptions.DeliveryLatencyTargetMs).IsEqualTo(23);
        await Assert.That(boundOptions.MetadataMaxIdleMs).IsEqualTo(1000);
        await Assert.That(boundOptions.EnableTwoPhaseCommit).IsFalse();
        await Assert.That(boundOptions.InlineTransactionCompletions).IsTrue();
        await Assert.That(boundOptions.EnableAdaptiveConnections).IsFalse();
        await Assert.That(boundOptions.IgnorePartitionerKeys).IsTrue();
        await Assert.That(boundOptions.EnableAdaptivePartitioning).IsFalse();
        await Assert.That(boundOptions.PartitionerAvailabilityTimeoutMs).IsEqualTo(1250);
        await Assert.That(boundOptions.ClientRack).IsEqualTo("rack-a");
        await Assert.That(boundOptions.EnableRackAwarePartitioning).IsTrue();
        await Assert.That(boundOptions.ConnectionTimeout).IsEqualTo(TimeSpan.FromSeconds(7));
        await Assert.That(boundOptions.ConnectionTimeoutMax).IsEqualTo(TimeSpan.FromSeconds(21));
        await Assert.That(boundOptions.UseTls).IsTrue();
        await Assert.That(boundOptions.SaslMechanism).IsEqualTo(SaslMechanism.ScramSha512);
        await Assert.That(boundOptions.SaslUsername).IsEqualTo("producer-user");
        await Assert.That(boundOptions.SaslPassword).IsEqualTo("producer-password");
        await Assert.That(boundOptions.SaslScramTokenAuth).IsTrue();
        await Assert.That(boundOptions.SaslScramMaxIterations).IsEqualTo(8192);
        await Assert.That((object?)boundOptions.SaslCredentialProvider).IsSameReferenceAs(credentialProvider);
    }

    [Test]
    public async Task AddProducer_WithTypedOptions_KeepsMaxRecordsPerBatch()
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder => builder.AddProducer<string, string>(new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            MaxRecordsPerBatch = 150
        }));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions options = GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>());

        await Assert.That(options.MaxRecordsPerBatch).IsEqualTo(150);
    }

    [Test]
    public async Task AddProducer_WithTypedOptions_KeepsMaxBufferedRecords()
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder => builder.AddProducer<string, string>(new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            MaxBufferedRecords = 1500
        }));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions options = GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>());

        await Assert.That(options.MaxBufferedRecords).IsEqualTo(1500);
    }

    [Test]
    [Arguments("0", 0)]
    [Arguments("2500", 2500)]
    public async Task AddProducerFromConfluentConfig_TranslatesQueueBufferingMaxMessages(string value, int expected)
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Confluent:BootstrapServers"] = "broker1:9092",
            ["Confluent:QueueBufferingMaxMessages"] = value
        });

        services.AddDekaf(builder => builder.AddProducerFromConfluentConfig<string, string>(
            configuration.GetSection("Confluent")));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions options = GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>());

        await Assert.That(options.MaxBufferedRecords).IsEqualTo(expected);
    }

    [Test]
    public async Task AddProducerFromConfluentConfig_NegativeQueueBufferingMaxMessages_Throws()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Confluent:BootstrapServers"] = "broker1:9092",
            ["Confluent:QueueBufferingMaxMessages"] = "-1"
        });

        await Assert.That(async () =>
        {
            services.AddDekaf(builder => builder.AddProducerFromConfluentConfig<string, string>(
                configuration.GetSection("Confluent")));
            await using ServiceProvider provider = services.BuildServiceProvider();
            provider.GetRequiredService<IKafkaProducer<string, string>>();
        }).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task AddProducer_WithTypedLongLingerAndOmittedTimeouts_RaisesDeliveryTimeout()
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder => builder.AddProducer<string, string>(new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            LingerMs = 120_000
        }));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions options = GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>());

        await Assert.That(options.RequestTimeoutMs).IsEqualTo(15_000);
        await Assert.That(options.DeliveryTimeoutMs).IsEqualTo(135_000);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AddProducer_WithTypedLongLingerAndExplicitDefaultTimeout_Throws(bool setRequestTimeout)
    {
        var services = new ServiceCollection();
        ProducerOptions options = setRequestTimeout
            ? new ProducerOptions { BootstrapServers = ["localhost:9092"], LingerMs = 120_000, RequestTimeoutMs = 15_000 }
            : new ProducerOptions { BootstrapServers = ["localhost:9092"], LingerMs = 120_000, DeliveryTimeoutMs = 120_000 };
        services.AddDekaf(builder => builder.AddProducer<string, string>(options));

        await using ServiceProvider provider = services.BuildServiceProvider();
        await Assert.That(() => provider.GetRequiredService<IKafkaProducer<string, string>>())
            .Throws<InvalidOperationException>()
            .WithMessageContaining("RequestTimeoutMs (15000) + LingerMs (120000) = 135000");
    }

    [Test]
    public async Task AddProducer_WithZeroMetadataMaxIdle_RejectsTypedOptionsAndConfiguration()
    {
        var services = new ServiceCollection();
        var options = new ProducerOptions { BootstrapServers = ["localhost:9092"], MetadataMaxIdleMs = 0 };
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["BootstrapServers"] = "localhost:9092",
            ["MetadataMaxIdleMs"] = "0"
        });

        await Assert.That(() => services.AddDekaf(builder => builder.AddProducer<string, string>(options)))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => services.AddDekaf(builder => builder.AddProducer<string, string>(configuration)))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AddProducer_WithOmittedPartitionerSettings_UsesDefaults(bool useTypedOptions)
    {
        var services = new ServiceCollection();

        if (useTypedOptions)
        {
            var options = new ProducerOptions { BootstrapServers = ["broker1:9092"] };
            services.AddDekaf(builder => builder.AddProducer<string, string>(options));
        }
        else
        {
            IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
            {
                ["Kafka:BootstrapServers"] = "broker1:9092"
            });
            services.AddDekaf(builder => builder.AddProducer<string, string>(configuration.GetSection("Kafka")));
        }

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions boundOptions = GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>());

        await Assert.That(boundOptions.IgnorePartitionerKeys).IsFalse();
        await Assert.That(boundOptions.EnableAdaptivePartitioning).IsTrue();
        await Assert.That(boundOptions.PartitionerAvailabilityTimeoutMs).IsEqualTo(0);
    }

    [Test]
    public async Task AddProducer_WithTypedNegativePartitionerAvailabilityTimeout_Throws()
    {
        var services = new ServiceCollection();
        var options = new ProducerOptions
        {
            BootstrapServers = ["broker1:9092"],
            PartitionerAvailabilityTimeoutMs = -1
        };

        await Assert.That(() => services.AddDekaf(builder => builder.AddProducer<string, string>(options)))
            .Throws<ArgumentOutOfRangeException>()
            .WithMessageContaining("Partitioner availability timeout must be zero (disabled) or at least one millisecond");
    }

    [Test]
    public async Task AddProducer_WithConfiguredNegativePartitionerAvailabilityTimeout_Throws()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Kafka:BootstrapServers"] = "broker1:9092",
            ["Kafka:PartitionerAvailabilityTimeoutMs"] = "-1"
        });

        await Assert.That(() => services.AddDekaf(builder =>
                builder.AddProducer<string, string>(configuration.GetSection("Kafka"))))
            .Throws<ArgumentOutOfRangeException>()
            .WithMessageContaining("Partitioner availability timeout must be zero (disabled) or at least one millisecond");
    }

    [Test]
    public async Task AddProducer_WithTypedOptions_BindsTransactionSettings()
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder => builder.AddProducer<string, string>(new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            TransactionalId = "orders",
            EnableTwoPhaseCommit = true,
            InlineTransactionCompletions = false
        }));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions options = GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>());

        await Assert.That(options.EnableTwoPhaseCommit).IsTrue();
        await Assert.That(options.InlineTransactionCompletions).IsFalse();
    }

    [Test]
    public async Task AddProducer_WithConfigurationSection_BindsTransactionSettings()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Kafka:BootstrapServers"] = "localhost:9092",
            ["Kafka:TransactionalId"] = "orders",
            ["Kafka:EnableTwoPhaseCommit"] = "true",
            ["Kafka:InlineTransactionCompletions"] = "false"
        });

        services.AddDekaf(builder => builder.AddProducer<string, string>(configuration.GetSection("Kafka")));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions options = GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>());

        await Assert.That(options.EnableTwoPhaseCommit).IsTrue();
        await Assert.That(options.InlineTransactionCompletions).IsFalse();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AddProducer_WithTwoPhaseCommitWithoutTransactionalId_Throws(bool useTypedOptions)
    {
        var services = new ServiceCollection();

        if (useTypedOptions)
        {
            services.AddDekaf(builder => builder.AddProducer<string, string>(new ProducerOptions
            {
                BootstrapServers = ["localhost:9092"],
                EnableTwoPhaseCommit = true
            }));
        }
        else
        {
            IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
            {
                ["Kafka:BootstrapServers"] = "localhost:9092",
                ["Kafka:EnableTwoPhaseCommit"] = "true"
            });

            services.AddDekaf(builder => builder.AddProducer<string, string>(configuration.GetSection("Kafka")));
        }

        await using ServiceProvider provider = services.BuildServiceProvider();
        await Assert.That(() => provider.GetRequiredService<IKafkaProducer<string, string>>())
            .Throws<InvalidOperationException>()
            .WithMessageContaining("Two-phase commit requires TransactionalId");
    }

    [Test]
    public async Task AddProducer_WithTypedOptionsAndOnlyReconnectBackoff_UsesFixedBackoff()
    {
        var services = new ServiceCollection();
        var options = new ProducerOptions
        {
            BootstrapServers = ["broker1:9092"],
            ReconnectBackoffMs = 125
        };

        services.AddDekaf(builder => builder.AddProducer<string, string>(options));

        ServiceProvider provider = services.BuildServiceProvider();
        IKafkaProducer<string, string> producer = provider.GetRequiredService<IKafkaProducer<string, string>>();
        ProducerOptions boundOptions = GetProducerOptions(producer);

        await Assert.That(boundOptions.ReconnectBackoffMs).IsEqualTo(125);
        await Assert.That(boundOptions.ReconnectBackoffMaxMs).IsEqualTo(125);
    }

    [Test]
    public async Task TypedConsumerAndAdminOptions_WithOnlyReconnectBackoff_UseFixedBackoff()
    {
        var services = new ServiceCollection();
        var consumerOptions = new ConsumerOptions
        {
            BootstrapServers = ["broker1:9092"],
            GroupId = "group",
            ReconnectBackoffMs = 145
        };
        var adminOptions = new AdminClientOptions
        {
            BootstrapServers = ["broker1:9092"],
            ReconnectBackoffMs = 155
        };

        services.AddDekaf(builder =>
        {
            builder.AddConsumer<string, string>(consumerOptions);
            builder.AddAdminClient(adminOptions);
        });

        ServiceProvider provider = services.BuildServiceProvider();
        IKafkaConsumer<string, string> consumer = provider.GetRequiredService<IKafkaConsumer<string, string>>();
        IAdminClient admin = provider.GetRequiredService<IAdminClient>();
        ConsumerOptions boundConsumerOptions = GetConsumerOptions(consumer);
        AdminClientOptions boundAdminOptions = GetAdminOptions(admin);

        await Assert.That(boundConsumerOptions.ReconnectBackoffMs).IsEqualTo(145);
        await Assert.That(boundConsumerOptions.ReconnectBackoffMaxMs).IsEqualTo(145);
        await Assert.That(boundAdminOptions.ReconnectBackoffMs).IsEqualTo(155);
        await Assert.That(boundAdminOptions.ReconnectBackoffMaxMs).IsEqualTo(155);
    }

    [Test]
    public async Task TypedProducerOptions_WithOmittedMaximum_RaiseConnectionLimit()
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder => builder.AddProducer<string, string>(new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            ConnectionsPerBroker = 6
        }));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions options = GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>());

        await Assert.That(options.EnableAdaptiveConnections).IsTrue();
        await Assert.That(options.ConnectionsPerBroker).IsEqualTo(6);
        await Assert.That(options.MaxConnectionsPerBroker).IsEqualTo(6);
    }

    [Test]
    public async Task TypedConsumerOptions_WithOmittedMaximum_RaiseConnectionLimit()
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder => builder.AddConsumer<string, string>(new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            GroupId = "orders",
            ConnectionsPerBroker = 6
        }));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ConsumerOptions options = GetConsumerOptions(provider.GetRequiredService<IKafkaConsumer<string, string>>());

        await Assert.That(options.EnableAdaptiveConnections).IsTrue();
        await Assert.That(options.ConnectionsPerBroker).IsEqualTo(6);
        await Assert.That(options.MaxConnectionsPerBroker).IsEqualTo(6);
    }

    [Test]
    public async Task TypedClientOptions_PreserveExplicitConnectionLimits()
    {
        await using ServiceProvider provider = RegisterTypedClientsWithConnectionLimits(8, 9);

        await Assert.That(GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>())
            .MaxConnectionsPerBroker).IsEqualTo(8);
        await Assert.That(GetConsumerOptions(provider.GetRequiredService<IKafkaConsumer<string, string>>())
            .MaxConnectionsPerBroker).IsEqualTo(9);
    }

    [Test]
    public async Task TypedClientOptions_WithExplicitDefaultMaximumBelowInitialCount_Throw()
    {
        await using ServiceProvider provider = RegisterTypedClientsWithConnectionLimits(
            ProducerOptions.DefaultMaxConnectionsPerBroker, ConsumerOptions.DefaultMaxConnectionsPerBroker);

        await Assert.That(() => provider.GetRequiredService<IKafkaProducer<string, string>>())
            .Throws<InvalidOperationException>()
            .WithMessageContaining("must be >= ConnectionsPerBroker (6)");
        await Assert.That(() => provider.GetRequiredService<IKafkaConsumer<string, string>>())
            .Throws<InvalidOperationException>()
            .WithMessageContaining("must be >= ConnectionsPerBroker (6)");
    }

    private static ServiceProvider RegisterTypedClientsWithConnectionLimits(int producerMaximum, int consumerMaximum)
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder =>
        {
            builder.AddProducer<string, string>(new ProducerOptions
            {
                BootstrapServers = ["localhost:9092"],
                ConnectionsPerBroker = 6,
                MaxConnectionsPerBroker = producerMaximum
            });
            builder.AddConsumer<string, string>(new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                GroupId = "orders",
                ConnectionsPerBroker = 6,
                MaxConnectionsPerBroker = consumerMaximum
            });
        });

        return services.BuildServiceProvider();
    }

    [Test]
    public async Task TypedClientOptions_PreserveBootstrapResolveTimeout()
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder =>
        {
            builder.AddProducer<string, string>(new ProducerOptions
            {
                BootstrapServers = ["broker1:9092"],
                BootstrapResolveTimeoutMs = 11000
            });
            builder.AddConsumer<string, string>(new ConsumerOptions
            {
                BootstrapServers = ["broker1:9092"],
                GroupId = "group",
                BootstrapResolveTimeoutMs = 12000
            });
            builder.AddAdminClient(new AdminClientOptions
            {
                BootstrapServers = ["broker1:9092"],
                BootstrapResolveTimeoutMs = 13000
            });
        });

        await using ServiceProvider provider = services.BuildServiceProvider();

        await Assert.That(GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>())
            .BootstrapResolveTimeoutMs).IsEqualTo(11000);
        await Assert.That(GetConsumerOptions(provider.GetRequiredService<IKafkaConsumer<string, string>>())
            .BootstrapResolveTimeoutMs).IsEqualTo(12000);
        await Assert.That(GetAdminOptions(provider.GetRequiredService<IAdminClient>())
            .BootstrapResolveTimeoutMs).IsEqualTo(13000);
    }

    [Test]
    public async Task AddProducer_WithTypedOptionsAndIdempotenceDisabled_UsesNonIdempotentMaxInFlightDefault()
    {
        var services = new ServiceCollection();
        var options = new ProducerOptions
        {
            BootstrapServers = ["broker1:9092"],
            EnableIdempotence = false
        };

        services.AddDekaf(builder => builder.AddProducer<string, string>(options));

        ServiceProvider provider = services.BuildServiceProvider();
        IKafkaProducer<string, string> producer = provider.GetRequiredService<IKafkaProducer<string, string>>();
        ProducerOptions boundOptions = GetProducerOptions(producer);

        await Assert.That(boundOptions.MaxInFlightRequestsPerConnection)
            .IsEqualTo(ProducerOptions.NonIdempotentDefaultMaxInFlightRequestsPerConnection);
    }

    [Test]
    public async Task AddProducer_WithTypedOptionsAndExplicitDefaultMaxInFlight_PreservesValue()
    {
        var services = new ServiceCollection();
        var options = new ProducerOptions
        {
            BootstrapServers = ["broker1:9092"],
            EnableIdempotence = false,
            MaxInFlightRequestsPerConnection = ProducerOptions.IdempotentMaxInFlightRequestsPerConnection
        };

        services.AddDekaf(builder => builder.AddProducer<string, string>(options));

        ServiceProvider provider = services.BuildServiceProvider();
        IKafkaProducer<string, string> producer = provider.GetRequiredService<IKafkaProducer<string, string>>();
        ProducerOptions boundOptions = GetProducerOptions(producer);

        await Assert.That(boundOptions.MaxInFlightRequestsPerConnection)
            .IsEqualTo(ProducerOptions.IdempotentMaxInFlightRequestsPerConnection);
    }

    [Test]
    public async Task AddProducer_WithTypedOptionsAndMismatchedInterceptor_ThrowsInvalidOperationException()
    {
        var services = new ServiceCollection();
        var options = new ProducerOptions
        {
            BootstrapServers = ["broker1:9092"],
            Interceptors = [new TestConsumerInterceptor()]
        };

        await Assert.That(() => services.AddDekaf(builder => builder.AddProducer<string, string>(options)))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("does not implement IProducerInterceptor<String, String>");
    }

    #endregion

    #region AddConsumer Tests

    [Test]
    public async Task AddConsumerFromConfluentConfig_TranslatesAspireConsumerAndSecurityOptions()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Aspire:Confluent:Kafka:Consumer:Config:BootstrapServers"] = "broker1:9092,broker2:9092",
            ["Aspire:Confluent:Kafka:Consumer:Config:ClientId"] = "aspire-consumer",
            ["Aspire:Confluent:Kafka:Consumer:Config:GroupId"] = "orders",
            ["Aspire:Confluent:Kafka:Consumer:Config:GroupInstanceId"] = "orders-1",
            ["Aspire:Confluent:Kafka:Consumer:Config:GroupProtocol"] = "Consumer",
            ["Aspire:Confluent:Kafka:Consumer:Config:PartitionAssignmentStrategy"] = "Range",
            ["Aspire:Confluent:Kafka:Consumer:Config:EnableAutoCommit"] = "false",
            ["Aspire:Confluent:Kafka:Consumer:Config:EnableAutoOffsetStore"] = "false",
            ["Aspire:Confluent:Kafka:Consumer:Config:AutoCommitIntervalMs"] = "7000",
            ["Aspire:Confluent:Kafka:Consumer:Config:AutoOffsetReset"] = "Earliest",
            ["Aspire:Confluent:Kafka:Consumer:Config:FetchMinBytes"] = "1024",
            ["Aspire:Confluent:Kafka:Consumer:Config:FetchMaxBytes"] = "2097152",
            ["Aspire:Confluent:Kafka:Consumer:Config:MaxPartitionFetchBytes"] = "1048576",
            ["Aspire:Confluent:Kafka:Consumer:Config:FetchWaitMaxMs"] = "350",
            ["Aspire:Confluent:Kafka:Consumer:Config:MaxPollIntervalMs"] = "240000",
            ["Aspire:Confluent:Kafka:Consumer:Config:QueuedMinMessages"] = "1200",
            ["Aspire:Confluent:Kafka:Consumer:Config:QueuedMaxMessagesKbytes"] = "8192",
            ["Aspire:Confluent:Kafka:Consumer:Config:EnablePartitionEof"] = "true",
            ["Aspire:Confluent:Kafka:Consumer:Config:CheckCrcs"] = "true",
            ["Aspire:Confluent:Kafka:Consumer:Config:IsolationLevel"] = "ReadUncommitted",
            ["Aspire:Confluent:Kafka:Consumer:Config:SocketConnectionSetupTimeoutMs"] = "20000",
            ["Aspire:Confluent:Kafka:Consumer:Config:SecurityProtocol"] = "SaslSsl",
            ["Aspire:Confluent:Kafka:Consumer:Config:SaslMechanism"] = "Plain",
            ["Aspire:Confluent:Kafka:Consumer:Config:SaslUsername"] = "user",
            ["Aspire:Confluent:Kafka:Consumer:Config:SaslPassword"] = "password",
            ["Aspire:Confluent:Kafka:Consumer:Config:SslCaLocation"] = "ca.pem"
        });

        services.AddDekaf(builder => builder.AddConsumerFromConfluentConfig<string, string>(
            configuration.GetSection("Aspire:Confluent:Kafka:Consumer:Config")));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ConsumerOptions options = GetConsumerOptions(provider.GetRequiredService<IKafkaConsumer<string, string>>());

        await Assert.That(options.BootstrapServers).IsEquivalentTo(["broker1:9092", "broker2:9092"]);
        await Assert.That(options.ClientId).IsEqualTo("aspire-consumer");
        await Assert.That(options.GroupId).IsEqualTo("orders");
        await Assert.That(options.GroupInstanceId).IsEqualTo("orders-1");
        await Assert.That(options.GroupRemoteAssignor).IsEqualTo("range");
        await Assert.That(options.OffsetCommitMode).IsEqualTo(OffsetCommitMode.Manual);
        await Assert.That(options.EnableAutoOffsetStore).IsFalse();
        await Assert.That(options.OffsetStoreTiming).IsEqualTo(OffsetStoreTiming.OnDelivery);
        await Assert.That(options.AutoCommitIntervalMs).IsEqualTo(7000);
        await Assert.That(options.AutoOffsetReset).IsEqualTo(AutoOffsetReset.Earliest);
        await Assert.That(options.FetchMinBytes).IsEqualTo(1024);
        await Assert.That(options.FetchMaxBytes).IsEqualTo(2097152);
        await Assert.That(options.MaxPartitionFetchBytes).IsEqualTo(1048576);
        await Assert.That(options.FetchMaxWaitMs).IsEqualTo(350);
        await Assert.That(options.MaxPollIntervalMs).IsEqualTo(240000);
        await Assert.That(options.QueuedMinMessages).IsEqualTo(1200);
        await Assert.That(options.QueuedMaxMessagesKbytes).IsEqualTo(8192);
        await Assert.That(options.EnablePartitionEof).IsTrue();
        await Assert.That(options.CheckCrcs).IsTrue();
        await Assert.That(options.IsolationLevel).IsEqualTo(IsolationLevel.ReadUncommitted);
        await Assert.That(options.ConnectionTimeout).IsEqualTo(TimeSpan.FromSeconds(20));
        await Assert.That(options.UseTls).IsTrue();
        await Assert.That(options.TlsConfig!.CaCertificatePath).IsEqualTo("ca.pem");
        await Assert.That(options.SaslMechanism).IsEqualTo(SaslMechanism.Plain);
        await Assert.That(options.SaslUsername).IsEqualTo("user");
        await Assert.That(options.SaslPassword).IsEqualTo("password");
    }

    [Test]
    public async Task AddConsumerFromConfluentConfig_UsesConfluentConsumerDefaults()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092",
            ["Config:GroupId"] = "orders"
        });

        services.AddDekaf(builder => builder.AddConsumerFromConfluentConfig<string, string>(
            configuration.GetSection("Config")));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ConsumerOptions options = GetConsumerOptions(provider.GetRequiredService<IKafkaConsumer<string, string>>());

        await Assert.That(options.OffsetCommitMode).IsEqualTo(OffsetCommitMode.Auto);
        await Assert.That(options.EnableAutoOffsetStore).IsTrue();
        await Assert.That(options.OffsetStoreTiming).IsEqualTo(OffsetStoreTiming.OnDelivery);
        await Assert.That(options.FetchMaxWaitMs).IsEqualTo(500);
        await Assert.That(options.CheckCrcs).IsFalse();
        await Assert.That(options.IsolationLevel).IsEqualTo(IsolationLevel.ReadCommitted);
    }

    [Test]
    [Arguments("0", AutoOffsetReset.Latest)]
    [Arguments("1", AutoOffsetReset.Earliest)]
    [Arguments("2", AutoOffsetReset.None)]
    [Arguments("\"0\"", AutoOffsetReset.Latest)]
    [Arguments("\"1\"", AutoOffsetReset.Earliest)]
    [Arguments("\"2\"", AutoOffsetReset.None)]
    [Arguments("\"Latest\"", AutoOffsetReset.Latest)]
    [Arguments("\"Earliest\"", AutoOffsetReset.Earliest)]
    [Arguments("\"Error\"", AutoOffsetReset.None)]
    public async Task AddConsumerFromConfluentConfig_TranslatesAutoOffsetResetWithConfluentNumbering(
        string jsonValue,
        AutoOffsetReset expected)
    {
        var services = new ServiceCollection();
        string json = $$"""
            {
              "Config": {
                "BootstrapServers": "broker1:9092",
                "GroupId": "orders",
                "AutoOffsetReset": {{jsonValue}}
              }
            }
            """;
        using var jsonStream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        IConfigurationRoot configuration = new ConfigurationBuilder().AddJsonStream(jsonStream).Build();

        services.AddDekaf(builder => builder.AddConsumerFromConfluentConfig<string, string>(
            configuration.GetSection("Config")));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ConsumerOptions options = GetConsumerOptions(provider.GetRequiredService<IKafkaConsumer<string, string>>());
        await Assert.That(options.AutoOffsetReset).IsEqualTo(expected);
    }

    [Test]
    public async Task AddConsumerFromConfluentConfig_KeyedRegistration_FluentConfigurationWins()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092",
            ["Config:GroupId"] = "json-group",
            ["Config:ClientId"] = "json-client",
            ["Config:AutoOffsetReset"] = "1"
        });

        services.AddDekaf(builder => builder.AddConsumerFromConfluentConfig<string, string>(
            "orders",
            configuration.GetSection("Config"),
            consumer => consumer.WithClientId("fluent-client").WithAutoOffsetReset(AutoOffsetReset.Latest)));

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKafkaConsumer<string, string> consumer = provider.GetRequiredKeyedService<IKafkaConsumer<string, string>>("orders");
        ConsumerOptions options = GetConsumerOptions(consumer);

        await Assert.That(options.GroupId).IsEqualTo("json-group");
        await Assert.That(options.ClientId).IsEqualTo("fluent-client");
        await Assert.That(options.AutoOffsetReset).IsEqualTo(AutoOffsetReset.Latest);
    }

    [Test]
    public async Task AddConfluentConfigs_NestedAspireJson_BindsDefaultAndNamedClients()
    {
        const string Json = """
            {
              "ConnectionStrings": {
                "kafka": "aspire-default:9092",
                "orders": "aspire-orders:9092"
              },
              "Aspire": {
                "Confluent": {
                  "Kafka": {
                    "Producer": {
                      "Config": {
                        "BootstrapServers": "json-default:9092",
                        "ClientId": "default-producer",
                        "Acks": "All",
                        "MessageSendMaxRetries": 7
                      },
                      "orders": {
                        "Config": {
                          "BootstrapServers": "json-orders:9092",
                          "ClientId": "orders-producer",
                          "CompressionType": "Lz4"
                        }
                      }
                    },
                    "Consumer": {
                      "Config": {
                        "BootstrapServers": "json-default:9092",
                        "ClientId": "default-consumer",
                        "GroupId": "default-group",
                        "AutoOffsetReset": "Latest",
                        "FetchMinBytes": 4096
                      },
                      "orders": {
                        "Config": {
                          "BootstrapServers": "json-orders:9092",
                          "ClientId": "orders-consumer",
                          "GroupId": "orders-group",
                          "AutoOffsetReset": "Earliest"
                        }
                      }
                    }
                  }
                }
              }
            }
            """;
        using var jsonStream = new MemoryStream(Encoding.UTF8.GetBytes(Json));
        IConfigurationRoot configuration = new ConfigurationBuilder()
            .AddJsonStream(jsonStream)
            .Build();
        IConfigurationRoot ordersProducerConfiguration = new ConfigurationBuilder()
            .AddConfiguration(configuration.GetSection("Aspire:Confluent:Kafka:Producer:Config"))
            .AddConfiguration(configuration.GetSection("Aspire:Confluent:Kafka:Producer:orders:Config"))
            .Build();
        IConfigurationRoot ordersConsumerConfiguration = new ConfigurationBuilder()
            .AddConfiguration(configuration.GetSection("Aspire:Confluent:Kafka:Consumer:Config"))
            .AddConfiguration(configuration.GetSection("Aspire:Confluent:Kafka:Consumer:orders:Config"))
            .Build();
        var services = new ServiceCollection();

        services.AddDekaf(builder =>
        {
            builder.AddProducerFromConfluentConfig<string, string>(
                configuration.GetSection("Aspire:Confluent:Kafka:Producer:Config"),
                producer => producer.WithBootstrapServers(configuration.GetConnectionString("kafka")!));
            builder.AddConsumerFromConfluentConfig<string, string>(
                configuration.GetSection("Aspire:Confluent:Kafka:Consumer:Config"),
                consumer => consumer.WithBootstrapServers(configuration.GetConnectionString("kafka")!));
            builder.AddProducerFromConfluentConfig<string, string>(
                "orders",
                ordersProducerConfiguration,
                producer => producer.WithBootstrapServers(configuration.GetConnectionString("orders")!));
            builder.AddConsumerFromConfluentConfig<string, string>(
                "orders",
                ordersConsumerConfiguration,
                consumer => consumer.WithBootstrapServers(configuration.GetConnectionString("orders")!));
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions defaultProducer = GetProducerOptions(
            provider.GetRequiredService<IKafkaProducer<string, string>>());
        ConsumerOptions defaultConsumer = GetConsumerOptions(
            provider.GetRequiredService<IKafkaConsumer<string, string>>());
        ProducerOptions ordersProducer = GetProducerOptions(
            provider.GetRequiredKeyedService<IKafkaProducer<string, string>>("orders"));
        ConsumerOptions ordersConsumer = GetConsumerOptions(
            provider.GetRequiredKeyedService<IKafkaConsumer<string, string>>("orders"));

        await Assert.That(defaultProducer.BootstrapServers).IsEquivalentTo(["aspire-default:9092"]);
        await Assert.That(defaultProducer.ClientId).IsEqualTo("default-producer");
        await Assert.That(defaultProducer.Acks).IsEqualTo(Acks.All);
        await Assert.That(defaultConsumer.BootstrapServers).IsEquivalentTo(["aspire-default:9092"]);
        await Assert.That(defaultConsumer.GroupId).IsEqualTo("default-group");
        await Assert.That(defaultConsumer.AutoOffsetReset).IsEqualTo(AutoOffsetReset.Latest);
        await Assert.That(ordersProducer.BootstrapServers).IsEquivalentTo(["aspire-orders:9092"]);
        await Assert.That(ordersProducer.ClientId).IsEqualTo("orders-producer");
        await Assert.That(ordersProducer.CompressionType).IsEqualTo(CompressionType.Lz4);
        await Assert.That(ordersProducer.Acks).IsEqualTo(Acks.All);
        await Assert.That(ordersProducer.Retries).IsEqualTo(7);
        await Assert.That(ordersConsumer.BootstrapServers).IsEquivalentTo(["aspire-orders:9092"]);
        await Assert.That(ordersConsumer.ClientId).IsEqualTo("orders-consumer");
        await Assert.That(ordersConsumer.GroupId).IsEqualTo("orders-group");
        await Assert.That(ordersConsumer.AutoOffsetReset).IsEqualTo(AutoOffsetReset.Earliest);
        await Assert.That(ordersConsumer.FetchMinBytes).IsEqualTo(4096);
    }

    [Test]
    public async Task AddConsumerFromConfluentConfig_ZeroAutoCommitInterval_DisablesAutoCommit()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092",
            ["Config:AutoCommitIntervalMs"] = "0"
        });

        services.AddDekaf(builder => builder.AddConsumerFromConfluentConfig<string, string>(
            configuration.GetSection("Config")));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ConsumerOptions options = GetConsumerOptions(provider.GetRequiredService<IKafkaConsumer<string, string>>());
        await Assert.That(options.OffsetCommitMode).IsEqualTo(OffsetCommitMode.Manual);
    }

    [Test]
    [Arguments("0")]
    [Arguments("-1")]
    public async Task AddConsumer_WithConfigurationSection_NonPositiveAutoCommitInterval_Throws(string interval)
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Kafka:Consumers:Orders:BootstrapServers:0"] = "broker1:9092",
            ["Kafka:Consumers:Orders:AutoCommitIntervalMs"] = interval
        });

        await Assert.That(async () =>
        {
            services.AddDekaf(builder => builder.AddConsumer<string, string>(
                configuration.GetSection("Kafka:Consumers:Orders")));
            await using ServiceProvider provider = services.BuildServiceProvider();
            provider.GetRequiredService<IKafkaConsumer<string, string>>();
        }).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments("FetchErrorBackoffMs")]
    [Arguments("MaxInFlight")]
    [Arguments("MessageMaxBytes")]
    [Arguments("RequestTimeoutMs")]
    public async Task AddConsumerFromConfluentConfig_UnsupportedProperty_FailsFast(string property)
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092",
            [$"Config:{property}"] = "500"
        });

        await Assert.That(() => services.AddDekaf(builder =>
                builder.AddConsumerFromConfluentConfig<string, string>(configuration.GetSection("Config"))))
            .Throws<NotSupportedException>()
            .WithMessageContaining(property);
    }

    [Test]
    [Arguments("GroupProtocol", "Classic")]
    [Arguments("PartitionAssignmentStrategy", "CooperativeSticky")]
    [Arguments("GroupRemoteAssignor", "roundrobin")]
    [Arguments("ConsumeResultFields", "headers")]
    public async Task AddConsumerFromConfluentConfig_InexactValue_FailsFast(
        string property,
        string value)
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Config:BootstrapServers"] = "broker1:9092",
            [$"Config:{property}"] = value
        });

        await Assert.That(() => services.AddDekaf(builder =>
                builder.AddConsumerFromConfluentConfig<string, string>(configuration.GetSection("Config"))))
            .Throws<NotSupportedException>()
            .WithMessageContaining(property);
    }

    [Test]
    public async Task AddConsumer_RegistersAsSingleton()
    {
        var services = new ServiceCollection();

        services.AddDekaf(builder =>
        {
            builder.AddConsumer<string, string>(c => c
                .WithBootstrapServers("localhost:9092")
                .WithGroupId("test-group"));
        });

        ServiceDescriptor? descriptor = services.FirstOrDefault(d => d.ServiceType == typeof(IKafkaConsumer<string, string>));
        await Assert.That(descriptor).IsNotNull();
        await Assert.That(descriptor!.Lifetime).IsEqualTo(ServiceLifetime.Singleton);
    }

    [Test]
    public async Task AddConsumer_WithServiceKeys_RegistersDistinctKeyedConsumers()
    {
        var services = new ServiceCollection();

        services.AddDekaf(builder =>
        {
            builder.AddConsumer<string, string>("orders", c => c
                .WithBootstrapServers("localhost:9092")
                .WithGroupId("orders-group"));
            builder.AddConsumer<string, string>("payments", c => c
                .WithBootstrapServers("localhost:9092")
                .WithGroupId("payments-group"));
        });

        ServiceProvider provider = services.BuildServiceProvider();
        IKafkaConsumer<string, string> orders = provider.GetRequiredKeyedService<IKafkaConsumer<string, string>>("orders");
        IKafkaConsumer<string, string> payments = provider.GetRequiredKeyedService<IKafkaConsumer<string, string>>("payments");

        await Assert.That(orders).IsNotSameReferenceAs(payments);
        await Assert.That(GetConsumerOptions(orders).GroupId).IsEqualTo("orders-group");
        await Assert.That(GetConsumerOptions(payments).GroupId).IsEqualTo("payments-group");
        await Assert.That(provider.GetServices<IKafkaConsumer<string, string>>().Count()).IsEqualTo(0);
    }

    [Test]
    public async Task AddConsumer_WithTypedConnectionsMaxIdleBelowMinusOne_Throws()
    {
        var services = new ServiceCollection();
        var options = new ConsumerOptions
        {
            BootstrapServers = ["localhost:9092"],
            GroupId = "group",
            ConnectionsMaxIdleMs = -2
        };

        await Assert.That(() => services.AddDekaf(builder => builder.AddConsumer<string, string>(options)))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(null)]
    [Arguments(65536)]
    [Arguments(8192)]
    public async Task AddConsumer_WithTypedOptions_OnlyExplicitLimitDisablesAutoTuning(int? limit)
    {
        var services = new ServiceCollection();
        ConsumerOptions options = limit is int value
            ? new ConsumerOptions { BootstrapServers = ["localhost:9092"], QueuedMaxMessagesKbytes = value }
            : new ConsumerOptions { BootstrapServers = ["localhost:9092"] };
        services.AddDekaf(builder => builder.AddConsumer<string, string>(options));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ConsumerOptions bound = GetConsumerOptions(provider.GetRequiredService<IKafkaConsumer<string, string>>());

        await Assert.That(bound.IsAutoTuned).IsEqualTo(limit is null);

        if (limit.HasValue)
        {
            await Assert.That(bound.QueuedMaxMessagesKbytes).IsEqualTo(limit.Value);
        }
    }

    [Test]
    public async Task AddConsumer_WithTypedOptions_BindsOptions()
    {
        var services = new ServiceCollection();
        IOffsetCommitObserver observer = Substitute.For<IOffsetCommitObserver>();
        Func<CancellationToken, ValueTask<SaslCredentials>> credentialProvider =
            _ => ValueTask.FromResult(new SaslCredentials("rotated-user", "rotated-password"));
        var filter = new RejectAllRecords();
        var options = new ConsumerOptions
        {
            BootstrapServers = ["broker1:9092"],
            ClientId = "typed-consumer",
            ConnectionsMaxIdleMs = 0,
            GroupId = "typed-group",
            OffsetStoreTiming = OffsetStoreTiming.OnDelivery,
            RecordFilter = filter,
            CommitObserver = observer,
            FetchMinBytes = 4096,
            PartitionStopTimeout = TimeSpan.FromMilliseconds(150),
            DefaultApiTimeoutMs = 12_345,
            EnableAdaptiveConnections = false,
            ConnectionTimeout = TimeSpan.FromSeconds(8),
            ConnectionTimeoutMax = TimeSpan.FromSeconds(24),
            UseTls = true,
            SaslMechanism = SaslMechanism.ScramSha256,
            SaslUsername = "consumer-user",
            SaslPassword = "consumer-password",
            SaslScramTokenAuth = true,
            SaslScramMaxIterations = 8192,
            SaslCredentialProvider = credentialProvider
        };

        services.AddDekaf(builder => builder.AddConsumer<string, string>(options, consumer => consumer.WithGroupId("override-group")));

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKafkaConsumer<string, string> consumer = provider.GetRequiredService<IKafkaConsumer<string, string>>();
        ConsumerOptions boundOptions = GetConsumerOptions(consumer);

        await Assert.That(boundOptions.BootstrapServers[0]).IsEqualTo("broker1:9092");
        await Assert.That(boundOptions.ClientId).IsEqualTo("typed-consumer");
        await Assert.That(boundOptions.ConnectionsMaxIdleMs).IsEqualTo(0);
        await Assert.That(boundOptions.GroupId).IsEqualTo("override-group");
        await Assert.That(boundOptions.OffsetStoreTiming).IsEqualTo(OffsetStoreTiming.OnDelivery);
        await Assert.That(boundOptions.RecordFilter).IsSameReferenceAs(filter);
        await Assert.That(boundOptions.CommitObserver).IsSameReferenceAs(observer);
        await Assert.That(boundOptions.FetchMinBytes).IsEqualTo(4096);
        await Assert.That(boundOptions.PartitionStopTimeout).IsEqualTo(TimeSpan.FromMilliseconds(150));
        await Assert.That(boundOptions.DefaultApiTimeoutMs).IsEqualTo(12_345);
        await Assert.That(boundOptions.EnableAdaptiveConnections).IsFalse();
        await Assert.That(boundOptions.ConnectionTimeout).IsEqualTo(TimeSpan.FromSeconds(8));
        await Assert.That(boundOptions.ConnectionTimeoutMax).IsEqualTo(TimeSpan.FromSeconds(24));
        await Assert.That(boundOptions.UseTls).IsTrue();
        await Assert.That(boundOptions.SaslMechanism).IsEqualTo(SaslMechanism.ScramSha256);
        await Assert.That(boundOptions.SaslUsername).IsEqualTo("consumer-user");
        await Assert.That(boundOptions.SaslPassword).IsEqualTo("consumer-password");
        await Assert.That(boundOptions.SaslScramTokenAuth).IsTrue();
        await Assert.That(boundOptions.SaslScramMaxIterations).IsEqualTo(8192);
        await Assert.That((object?)boundOptions.SaslCredentialProvider).IsSameReferenceAs(credentialProvider);
    }

    [Test]
    [Arguments(null, false, 100)]
    [Arguments(null, true, 1000)]
    [Arguments(100, true, 100)]
    [Arguments(64, false, 64)]
    [Arguments(3072, false, 3072)]
    public async Task AddConsumer_BindsFetchBufferMemory(int? budgetMiB, bool highThroughput, int expectedMiB)
    {
        const long MiB = 1024 * 1024;
        var services = new ServiceCollection();
        var settings = new Dictionary<string, string?> { ["BootstrapServers"] = "localhost:9092" };
        ConsumerOptions options;

        if (budgetMiB is int budget)
        {
            long bytes = budget * MiB;
            settings["FetchBufferMemoryBytes"] = bytes.ToString(CultureInfo.InvariantCulture);
            options = new ConsumerOptions { BootstrapServers = ["localhost:9092"], FetchBufferMemoryBytes = bytes };
        }
        else
        {
            options = new ConsumerOptions { BootstrapServers = ["localhost:9092"] };
        }

        Action<ConsumerBuilder<string, string>>? configure = highThroughput
            ? consumer => consumer.ForHighThroughput()
            : null;
        services.AddDekaf(builder =>
        {
            builder.AddConsumer<string, string>("typed", options, configure);
            builder.AddConsumer<string, string>("configuration", BuildConfiguration(settings), configure);
        });

        await using ServiceProvider provider = services.BuildServiceProvider();

        foreach (string key in new[] { "typed", "configuration" })
        {
            ConsumerOptions bound = GetConsumerOptions(
                provider.GetRequiredKeyedService<IKafkaConsumer<string, string>>(key));
            await Assert.That(bound.FetchBufferMemoryBytes).IsEqualTo(expectedMiB * MiB);
        }
    }

    [Test]
    public async Task AddConsumer_WithFetchBufferMemoryBelowFetchMaxBytes_RejectsBothRegistrations()
    {
        var services = new ServiceCollection();
        var options = new ConsumerOptions { BootstrapServers = ["localhost:9092"], FetchBufferMemoryBytes = 1 };
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["BootstrapServers"] = "localhost:9092",
            ["FetchBufferMemoryBytes"] = "1"
        });
        services.AddDekaf(builder =>
        {
            builder.AddConsumer<string, string>("typed", options);
            builder.AddConsumer<string, string>("configuration", configuration);
        });

        await using ServiceProvider provider = services.BuildServiceProvider();

        foreach (string key in new[] { "typed", "configuration" })
        {
            await Assert.That(() => provider.GetRequiredKeyedService<IKafkaConsumer<string, string>>(key))
                .Throws<ArgumentOutOfRangeException>()
                .WithMessageContaining("FetchMaxBytes");
        }
    }

    [Test]
    public async Task AddConsumer_WithTypedOptionsWithoutCommitObserver_LeavesObserverNull()
    {
        var services = new ServiceCollection();
        var options = new ConsumerOptions { BootstrapServers = ["localhost:9092"], GroupId = "typed-group" };
        services.AddDekaf(builder => builder.AddConsumer<string, string>(options));

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKafkaConsumer<string, string> consumer = provider.GetRequiredService<IKafkaConsumer<string, string>>();

        await Assert.That(GetConsumerOptions(consumer).CommitObserver).IsNull();
    }

    [Test]
    [Arguments(-1L)]
    [Arguments(0L)]
    [Arguments(TimeSpan.TicksPerMillisecond - 1)]
    [Arguments(((long)int.MaxValue + 1) * TimeSpan.TicksPerMillisecond)]
    public async Task AddConsumer_WithOutOfRangePartitionStopTimeout_Throws(long ticks)
    {
        var services = new ServiceCollection();
        var timeout = TimeSpan.FromTicks(ticks);
        var options = new ConsumerOptions
        {
            BootstrapServers = ["broker1:9092"],
            GroupId = "orders",
            PartitionStopTimeout = timeout
        };
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Kafka:BootstrapServers"] = "broker1:9092",
            ["Kafka:GroupId"] = "orders",
            ["Kafka:PartitionStopTimeout"] = timeout.ToString("c")
        });

        await Assert.That(() => services.AddDekaf(builder => builder.AddConsumer<string, string>(options)))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => services.AddDekaf(builder => builder.AddConsumer<string, string>(configuration.GetSection("Kafka"))))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task AddConsumer_WithTypedDurationMissing_ThrowsInvalidOperationException()
    {
        var services = new ServiceCollection();
        var options = new ConsumerOptions
        {
            BootstrapServers = ["broker1:9092"],
            GroupId = "typed-group",
            AutoOffsetReset = AutoOffsetReset.ByDuration
        };

        await Assert.That(() => services.AddDekaf(builder => builder.AddConsumer<string, string>(options)))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("AutoOffsetResetDuration is required");
    }

    [Test]
    [Arguments(0)]
    [Arguments(24)]
    public async Task AddConsumer_WithTypedDuration_PreservesDuration(int hours)
    {
        var services = new ServiceCollection();
        var duration = TimeSpan.FromHours(hours);
        services.AddDekaf(builder => builder.AddConsumer<string, string>(new ConsumerOptions
        {
            BootstrapServers = ["broker1:9092"],
            GroupId = "typed-group",
            AutoOffsetReset = AutoOffsetReset.ByDuration,
            AutoOffsetResetDuration = duration
        }));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ConsumerOptions options = GetConsumerOptions(provider.GetRequiredService<IKafkaConsumer<string, string>>());

        await Assert.That(options.AutoOffsetReset).IsEqualTo(AutoOffsetReset.ByDuration);
        await Assert.That(options.AutoOffsetResetDuration).IsEqualTo(duration);
    }

    [Test]
    public async Task AddConsumer_WithTypedNewPartitionDurationMissing_ThrowsInvalidOperationException()
    {
        var services = new ServiceCollection();
        var options = new ConsumerOptions
        {
            BootstrapServers = ["broker1:9092"],
            GroupId = "typed-group",
            AutoOffsetResetNewPartitions = AutoOffsetReset.ByDuration
        };

        await Assert.That(() => services.AddDekaf(builder => builder.AddConsumer<string, string>(options)))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("AutoOffsetResetNewPartitionsDuration is required");
    }

    [Test]
    public async Task AddConsumer_WithTypedOptionsAndMismatchedInterceptor_ThrowsInvalidOperationException()
    {
        var services = new ServiceCollection();
        var options = new ConsumerOptions
        {
            BootstrapServers = ["broker1:9092"],
            GroupId = "typed-group",
            Interceptors = [new TestProducerInterceptor()]
        };

        await Assert.That(() => services.AddDekaf(builder => builder.AddConsumer<string, string>(options)))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("does not implement IConsumerInterceptor<String, String>");
    }

    [Test]
    public async Task AddConsumer_WithServiceKeyAndConfigurationSection_BindsOptions()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Kafka:Consumers:Orders:BootstrapServers"] = "broker1:9092",
            ["Kafka:Consumers:Orders:GroupId"] = "orders-group"
        });

        services.AddDekaf(builder =>
        {
            builder.AddConsumer<string, string>(
                "orders",
                configuration.GetSection("Kafka:Consumers:Orders"));
        });

        ServiceProvider provider = services.BuildServiceProvider();
        IKafkaConsumer<string, string> consumer = provider.GetRequiredKeyedService<IKafkaConsumer<string, string>>("orders");
        ConsumerOptions options = GetConsumerOptions(consumer);

        await Assert.That(options.BootstrapServers[0]).IsEqualTo("broker1:9092");
        await Assert.That(options.GroupId).IsEqualTo("orders-group");
        await Assert.That(options.ClientRack).IsNull();
    }

    #endregion

    #region AddAdminClient Tests

    [Test]
    public async Task AddAdminClient_RegistersAsSingleton()
    {
        var services = new ServiceCollection();

        services.AddDekaf(builder => builder.AddAdminClient(a => a.WithBootstrapServers("localhost:9092")));

        ServiceDescriptor? descriptor = services.FirstOrDefault(d => d.ServiceType == typeof(IAdminClient));
        await Assert.That(descriptor).IsNotNull();
        await Assert.That(descriptor!.Lifetime).IsEqualTo(ServiceLifetime.Singleton);
    }

    [Test]
    public async Task AddAdminClient_WithTypedConnectionsMaxIdleBelowMinusOne_Throws()
    {
        var services = new ServiceCollection();
        var options = new AdminClientOptions
        {
            BootstrapServers = ["localhost:9092"],
            ConnectionsMaxIdleMs = -2
        };

        await Assert.That(() => services.AddDekaf(builder => builder.AddAdminClient(options)))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task AddAdminClient_WithTypedOptions_BindsOptions()
    {
        var services = new ServiceCollection();
        Func<CancellationToken, ValueTask<SaslCredentials>> credentialProvider =
            _ => ValueTask.FromResult(new SaslCredentials("rotated-user", "rotated-password"));
        var options = new AdminClientOptions
        {
            BootstrapServers = ["broker1:9092"],
            ClientId = "typed-admin",
            ConnectionsMaxIdleMs = 60_000,
            RequestTimeoutMs = 12345,
            ConnectionTimeout = TimeSpan.FromSeconds(9),
            ConnectionTimeoutMax = TimeSpan.FromSeconds(27),
            UseTls = true,
            SaslMechanism = SaslMechanism.ScramSha512,
            SaslUsername = "admin-user",
            SaslPassword = "admin-password",
            SaslScramTokenAuth = true,
            SaslScramMaxIterations = 8192,
            SaslCredentialProvider = credentialProvider
        };

        services.AddDekaf(builder => builder.AddAdminClient(options, admin => admin.WithClientId("override-admin")));

        ServiceProvider provider = services.BuildServiceProvider();
        IAdminClient admin = provider.GetRequiredService<IAdminClient>();
        AdminClientOptions boundOptions = GetAdminOptions(admin);

        await Assert.That(boundOptions.BootstrapServers[0]).IsEqualTo("broker1:9092");
        await Assert.That(boundOptions.ClientId).IsEqualTo("override-admin");
        await Assert.That(boundOptions.ConnectionsMaxIdleMs).IsEqualTo(60_000);
        await Assert.That(boundOptions.RequestTimeoutMs).IsEqualTo(12345);
        await Assert.That(boundOptions.ConnectionTimeout).IsEqualTo(TimeSpan.FromSeconds(9));
        await Assert.That(boundOptions.ConnectionTimeoutMax).IsEqualTo(TimeSpan.FromSeconds(27));
        await Assert.That(boundOptions.UseTls).IsTrue();
        await Assert.That(boundOptions.SaslMechanism).IsEqualTo(SaslMechanism.ScramSha512);
        await Assert.That(boundOptions.SaslUsername).IsEqualTo("admin-user");
        await Assert.That(boundOptions.SaslPassword).IsEqualTo("admin-password");
        await Assert.That(boundOptions.SaslScramTokenAuth).IsTrue();
        await Assert.That(boundOptions.SaslScramMaxIterations).IsEqualTo(8192);
        await Assert.That((object?)boundOptions.SaslCredentialProvider).IsSameReferenceAs(credentialProvider);
    }

    #endregion

    #region Full Builder Surface Tests

    [Test]
    public async Task AddProducer_CallbackExposesCoreProducerBuilder()
    {
        var services = new ServiceCollection();
        ProducerBuilder<string, string>? capturedBuilder = null;

        services.AddDekaf(builder =>
        {
            builder.AddProducer<string, string>(p =>
            {
                capturedBuilder = p;
                p.WithBootstrapServers("localhost:9092")
                    .WithLinger(TimeSpan.FromMilliseconds(5))
                    .WithBatchSize(64 * 1024)
                    .WithSaslScramSha512("user", "password")
                    .UseLz4Compression();
            });
        });

        await Assert.That(capturedBuilder).IsNotNull();
        await Assert.That(capturedBuilder).IsTypeOf<ProducerBuilder<string, string>>();
    }

    [Test]
    public async Task AddConsumer_CallbackExposesCoreConsumerBuilder()
    {
        var services = new ServiceCollection();
        ConsumerBuilder<string, string>? capturedBuilder = null;

        services.AddDekaf(builder =>
        {
            builder.AddConsumer<string, string>(c =>
            {
                capturedBuilder = c;
                c.WithBootstrapServers("localhost:9092")
                    .WithGroupId("test-group")
                    .WithGroupRemoteAssignor("uniform")
                    .WithFetchMinBytes(1024)
                    .WithAdaptiveConnections(maxConnections: 6)
                    .SubscribeTo("orders");
            });
        });

        await Assert.That(capturedBuilder).IsNotNull();
        await Assert.That(capturedBuilder).IsTypeOf<ConsumerBuilder<string, string>>();
    }

    [Test]
    public async Task AddConsumer_WithDeadLetterQueue_RegistersOptions()
    {
        var services = new ServiceCollection();

        services.AddDekaf(builder =>
        {
            builder.AddConsumer<string, string>(
                c => c
                    .WithBootstrapServers("localhost:9092")
                    .WithGroupId("test-group"),
                dlq => dlq
                    .WithTopicSuffix(".dead")
                    .WithMaxFailures(3));
        });

        ServiceProvider serviceProvider = services.BuildServiceProvider();
        DeadLetterOptions options = serviceProvider.GetRequiredKeyedService<DeadLetterOptions>(
            typeof(IKafkaConsumer<string, string>));

        await Assert.That(options.TopicSuffix).IsEqualTo(".dead");
        await Assert.That(options.MaxFailures).IsEqualTo(3);
        await Assert.That(options.BootstrapServers).IsEqualTo("localhost:9092");

        // Deliberately no unkeyed registration: one consumer's DLQ config must never leak
        // into another service via plain DeadLetterOptions constructor injection.
        await Assert.That(serviceProvider.GetService<DeadLetterOptions>()).IsNull();
    }

    [Test]
    public async Task AddConsumer_WithRetryTopics_RegistersRetryTopicOptions()
    {
        var services = new ServiceCollection();

        services.AddDekaf(builder =>
        {
            builder.AddConsumer<string, string>(
                c => c
                    .WithBootstrapServers("localhost:9092")
                    .WithGroupId("test-group"),
                dlq => dlq
                    .WithRetryTopics(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)));
        });

        ServiceProvider serviceProvider = services.BuildServiceProvider();
        DeadLetterOptions options = serviceProvider.GetRequiredKeyedService<DeadLetterOptions>(
            typeof(IKafkaConsumer<string, string>));

        await Assert.That(options.RetryTopics).IsNotNull();
        await Assert.That(options.RetryTopics!.GetRetryTopic("orders", TimeSpan.FromSeconds(5)))
            .IsEqualTo("orders-retry-5s");
        await Assert.That(options.RetryTopics.GetRetryTopic("orders", TimeSpan.FromSeconds(30)))
            .IsEqualTo("orders-retry-30s");
    }

    #endregion

    #region Configuration Binding Tests

    [Test]
    public async Task AddProducer_WithConfigurationSection_BindsConfiguredOptions()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Kafka:Producers:Orders:BootstrapServers"] = "broker1:9092, broker2:9092",
            ["Kafka:Producers:Orders:ClientId"] = "orders-producer",
            ["Kafka:Producers:Orders:Acks"] = "Leader",
            ["Kafka:Producers:Orders:LingerMs"] = "5",
            ["Kafka:Producers:Orders:BatchSize"] = "65536",
            ["Kafka:Producers:Orders:MaxRecordsPerBatch"] = "250",
            ["Kafka:Producers:Orders:BufferMemory"] = "1048576",
            ["Kafka:Producers:Orders:MaxBufferedRecords"] = "750",
            ["Kafka:Producers:Orders:MaxInFlightRequestsPerConnection"] = "2",
            ["Kafka:Producers:Orders:Retries"] = "7",
            ["Kafka:Producers:Orders:RetryBackoffMs"] = "25",
            ["Kafka:Producers:Orders:RetryBackoffMaxMs"] = "250",
            ["Kafka:Producers:Orders:MaxBlockMs"] = "1000",
            ["Kafka:Producers:Orders:TopicMetadataPropagationTimeoutMs"] = "500",
            ["Kafka:Producers:Orders:DeliveryLatencyTargetMs"] = "17",
            ["Kafka:Producers:Orders:DeliveryTimeoutMs"] = "4000",
            ["Kafka:Producers:Orders:RequestTimeoutMs"] = "3000",
            ["Kafka:Producers:Orders:ResponseTimeoutMs"] = "2500",
            ["Kafka:Producers:Orders:ReconnectBackoffMs"] = "75",
            ["Kafka:Producers:Orders:ReconnectBackoffMaxMs"] = "750",
            ["Kafka:Producers:Orders:ConnectionTimeout"] = "00:00:07",
            ["Kafka:Producers:Orders:ConnectionTimeoutMax"] = "00:00:21",
            ["Kafka:Producers:Orders:EnableIdempotence"] = "false",
            ["Kafka:Producers:Orders:ConnectionsPerBroker"] = "3",
            ["Kafka:Producers:Orders:MaxConnectionsPerBroker"] = "6",
            ["Kafka:Producers:Orders:CompressionType"] = "Gzip",
            ["Kafka:Producers:Orders:CompressionLevel"] = "4",
            ["Kafka:Producers:Orders:Partitioner"] = "RoundRobin",
            ["Kafka:Producers:Orders:IgnorePartitionerKeys"] = "true",
            ["Kafka:Producers:Orders:EnableAdaptivePartitioning"] = "false",
            ["Kafka:Producers:Orders:PartitionerAvailabilityTimeoutMs"] = "1250",
            ["Kafka:Producers:Orders:ClientRack"] = "rack-a",
            ["Kafka:Producers:Orders:EnableRackAwarePartitioning"] = "true",
            ["Kafka:Producers:Orders:UseTls"] = "true",
            ["Kafka:Producers:Orders:SaslMechanism"] = "ScramSha512",
            ["Kafka:Producers:Orders:SaslUsername"] = "user",
            ["Kafka:Producers:Orders:SaslPassword"] = "password",
            ["Kafka:Producers:Orders:SaslScramTokenAuth"] = "true",
            ["Kafka:Producers:Orders:SaslScramMaxIterations"] = "8192",
            ["Kafka:Producers:Orders:SocketSendBufferBytes"] = "1024",
            ["Kafka:Producers:Orders:SocketReceiveBufferBytes"] = "2048",
            ["Kafka:Producers:Orders:ValueTaskSourcePoolSize"] = "128",
            ["Kafka:Producers:Orders:ArenaCapacity"] = "131072",
            ["Kafka:Producers:Orders:InitialBatchRecordCapacity"] = "32",
            ["Kafka:Producers:Orders:BufferMemoryAllocationStrategy"] = "Incremental",
            ["Kafka:Producers:Orders:MetadataRecoveryStrategy"] = "None",
            ["Kafka:Producers:Orders:MetadataMaxIdleMs"] = "1500",
            ["Kafka:Producers:Orders:MetadataClusterCheckEnabled"] = "false",
            ["Kafka:Producers:Orders:AllowAutoCreateTopics"] = "false",
            ["Kafka:Producers:Orders:EnableMetricsPush"] = "false",
            ["Kafka:Producers:Orders:MetadataRecoveryRebootstrapTriggerMs"] = "60000",
            ["Kafka:Producers:Orders:ClientDnsLookup"] = "ResolveCanonicalBootstrapServersOnly",
            ["Kafka:Producers:Orders:BootstrapResolveTimeoutMs"] = "11000"
        });

        services.AddDekaf(builder => builder.AddProducer<string, string>(configuration.GetSection("Kafka:Producers:Orders")));

        ServiceProvider provider = services.BuildServiceProvider();
        IKafkaProducer<string, string> producer = provider.GetRequiredService<IKafkaProducer<string, string>>();
        ProducerOptions options = GetProducerOptions(producer);

        await Assert.That(options.BootstrapServers.Count).IsEqualTo(2);
        await Assert.That(options.BootstrapServers[0]).IsEqualTo("broker1:9092");
        await Assert.That(options.BootstrapServers[1]).IsEqualTo("broker2:9092");
        await Assert.That(options.ClientId).IsEqualTo("orders-producer");
        await Assert.That(options.Acks).IsEqualTo(Acks.Leader);
        await Assert.That(options.LingerMs).IsEqualTo(5);
        await Assert.That(options.BatchSize).IsEqualTo(65536);
        await Assert.That(options.MaxRecordsPerBatch).IsEqualTo(250);
        await Assert.That(options.BufferMemory).IsEqualTo(1048576UL);
        await Assert.That(options.MaxBufferedRecords).IsEqualTo(750);
        await Assert.That(options.IsAutoTuned).IsFalse();
        await Assert.That(options.MaxInFlightRequestsPerConnection).IsEqualTo(2);
        await Assert.That(options.Retries).IsEqualTo(7);
        await Assert.That(options.RetryBackoffMs).IsEqualTo(25);
        await Assert.That(options.RetryBackoffMaxMs).IsEqualTo(250);
        await Assert.That(options.MaxBlockMs).IsEqualTo(1000);
        await Assert.That(options.TopicMetadataPropagationTimeoutMs).IsEqualTo(500);
        await Assert.That(options.DeliveryLatencyTargetMs).IsEqualTo(17);
        await Assert.That(options.EnableTwoPhaseCommit).IsFalse();
        await Assert.That(options.InlineTransactionCompletions).IsTrue();
        await Assert.That(options.DeliveryTimeoutMs).IsEqualTo(4000);
        await Assert.That(options.RequestTimeoutMs).IsEqualTo(3000);
        await Assert.That(options.ResponseTimeoutMs).IsEqualTo(2500);
        await Assert.That(options.ReconnectBackoffMs).IsEqualTo(75);
        await Assert.That(options.ReconnectBackoffMaxMs).IsEqualTo(750);
        await Assert.That(options.ConnectionTimeout).IsEqualTo(TimeSpan.FromSeconds(7));
        await Assert.That(options.ConnectionTimeoutMax).IsEqualTo(TimeSpan.FromSeconds(21));
        await Assert.That(options.EnableIdempotence).IsFalse();
        await Assert.That(options.ConnectionsPerBroker).IsEqualTo(3);
        await Assert.That(options.MaxConnectionsPerBroker).IsEqualTo(6);
        await Assert.That(options.CompressionType).IsEqualTo(CompressionType.Gzip);
        await Assert.That(options.CompressionLevel).IsEqualTo(4);
        await Assert.That(options.Partitioner).IsEqualTo(PartitionerType.RoundRobin);
        await Assert.That(options.IgnorePartitionerKeys).IsTrue();
        await Assert.That(options.EnableAdaptivePartitioning).IsFalse();
        await Assert.That(options.PartitionerAvailabilityTimeoutMs).IsEqualTo(1250);
        await Assert.That(options.ClientRack).IsEqualTo("rack-a");
        await Assert.That(options.EnableRackAwarePartitioning).IsTrue();
        await Assert.That(options.UseTls).IsTrue();
        await Assert.That(options.SaslMechanism).IsEqualTo(SaslMechanism.ScramSha512);
        await Assert.That(options.SaslUsername).IsEqualTo("user");
        await Assert.That(options.SaslPassword).IsEqualTo("password");
        await Assert.That(options.SaslScramTokenAuth).IsTrue();
        await Assert.That(options.SaslScramMaxIterations).IsEqualTo(8192);
        await Assert.That(options.SocketSendBufferBytes).IsEqualTo(1024);
        await Assert.That(options.SocketReceiveBufferBytes).IsEqualTo(2048);
        await Assert.That(options.ValueTaskSourcePoolSize).IsEqualTo(128);
        await Assert.That(options.ArenaCapacity).IsEqualTo(131072);
        await Assert.That(options.InitialBatchRecordCapacity).IsEqualTo(32);
        await Assert.That(options.BufferMemoryAllocationStrategy)
            .IsEqualTo(BufferMemoryAllocationStrategy.Incremental);
        await Assert.That(options.MetadataRecoveryStrategy).IsEqualTo(MetadataRecoveryStrategy.None);
        await Assert.That(options.MetadataClusterCheckEnabled).IsFalse();
        await Assert.That(options.AllowAutoCreateTopics).IsFalse();
        await Assert.That(options.EnableMetricsPush).IsFalse();
        await Assert.That(options.MetadataRecoveryRebootstrapTriggerMs).IsEqualTo(60000);
        await Assert.That(options.MetadataMaxIdleMs).IsEqualTo(1500);
        await Assert.That(options.ClientDnsLookup).IsEqualTo(ClientDnsLookup.ResolveCanonicalBootstrapServersOnly);
        await Assert.That(options.BootstrapResolveTimeoutMs).IsEqualTo(11000);
    }

    [Test]
    [Arguments("12345", 12345)]
    [Arguments("0", 0)]
    [Arguments("-1", -1)]
    [Arguments(null, ConnectionOptions.DefaultConnectionsMaxIdleMs)]
    public async Task NativeConfiguration_BindsConnectionsMaxIdleMs(string? configured, int expected)
    {
        var values = new Dictionary<string, string?>
        {
            ["BootstrapServers"] = "localhost:9092",
            ["GroupId"] = "group"
        };

        if (configured is not null)
        {
            values["ConnectionsMaxIdleMs"] = configured;
        }

        IConfiguration configuration = BuildConfiguration(values);
        var services = new ServiceCollection();
        services.AddDekaf(builder =>
        {
            builder.AddProducer<string, string>(configuration);
            builder.AddConsumer<string, string>(configuration);
            builder.AddAdminClient(configuration);
        });
        await using ServiceProvider provider = services.BuildServiceProvider();

        ProducerOptions producer = GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>());
        ConsumerOptions consumer = GetConsumerOptions(provider.GetRequiredService<IKafkaConsumer<string, string>>());
        AdminClientOptions admin = GetAdminOptions(provider.GetRequiredService<IAdminClient>());

        await Assert.That(producer.ConnectionsMaxIdleMs).IsEqualTo(expected);
        await Assert.That(consumer.ConnectionsMaxIdleMs).IsEqualTo(expected);
        await Assert.That(admin.ConnectionsMaxIdleMs).IsEqualTo(expected);
    }

    [Test]
    public async Task NativeConfiguration_RejectsConnectionsMaxIdleMsBelowMinusOne()
    {
        IConfiguration configuration = BuildConfiguration(new()
        {
            ["BootstrapServers"] = "localhost:9092",
            ["GroupId"] = "group",
            ["ConnectionsMaxIdleMs"] = "-2"
        });
        var services = new ServiceCollection();

        await Assert.That(() => services.AddDekaf(builder => builder.AddProducer<string, string>(configuration)))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => services.AddDekaf(builder => builder.AddConsumer<string, string>(configuration)))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => services.AddDekaf(builder => builder.AddAdminClient(configuration)))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task AddProducer_WithConfigurationAndOnlyReconnectBackoff_UsesFixedBackoff()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Kafka:BootstrapServers"] = "broker1:9092",
            ["Kafka:ReconnectBackoffMs"] = "135"
        });

        services.AddDekaf(builder => builder.AddProducer<string, string>(configuration.GetSection("Kafka")));

        ServiceProvider provider = services.BuildServiceProvider();
        IKafkaProducer<string, string> producer = provider.GetRequiredService<IKafkaProducer<string, string>>();
        ProducerOptions options = GetProducerOptions(producer);

        await Assert.That(options.ReconnectBackoffMs).IsEqualTo(135);
        await Assert.That(options.ReconnectBackoffMaxMs).IsEqualTo(135);
    }

    [Test]
    public async Task ConsumerAndAdminConfiguration_WithOnlyReconnectBackoff_UseFixedBackoff()
    {
        var services = new ServiceCollection();
        IConfigurationRoot consumerConfiguration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Kafka:BootstrapServers"] = "broker1:9092",
            ["Kafka:GroupId"] = "group",
            ["Kafka:ReconnectBackoffMs"] = "165"
        });
        IConfigurationRoot adminConfiguration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Kafka:BootstrapServers"] = "broker1:9092",
            ["Kafka:ReconnectBackoffMs"] = "175"
        });

        services.AddDekaf(builder =>
        {
            builder.AddConsumer<string, string>(consumerConfiguration.GetSection("Kafka"));
            builder.AddAdminClient(adminConfiguration.GetSection("Kafka"));
        });

        ServiceProvider provider = services.BuildServiceProvider();
        IKafkaConsumer<string, string> consumer = provider.GetRequiredService<IKafkaConsumer<string, string>>();
        IAdminClient admin = provider.GetRequiredService<IAdminClient>();
        ConsumerOptions consumerOptions = GetConsumerOptions(consumer);
        AdminClientOptions adminOptions = GetAdminOptions(admin);

        await Assert.That(consumerOptions.ReconnectBackoffMs).IsEqualTo(165);
        await Assert.That(consumerOptions.ReconnectBackoffMaxMs).IsEqualTo(165);
        await Assert.That(adminOptions.ReconnectBackoffMs).IsEqualTo(175);
        await Assert.That(adminOptions.ReconnectBackoffMaxMs).IsEqualTo(175);
    }

    [Test]
    public async Task AddProducer_WithAwsMskIamConfig_InferSaslMechanism()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Kafka:BootstrapServers"] = "broker1:9098",
            ["Kafka:UseTls"] = "true",
            ["Kafka:AwsMskIamConfig:Region"] = "us-east-1",
            ["Kafka:AwsMskIamConfig:ProfileName"] = "msk-prod"
        });

        services.AddDekaf(builder => builder.AddProducer<string, string>(configuration.GetSection("Kafka")));

        ServiceProvider provider = services.BuildServiceProvider();
        IKafkaProducer<string, string> producer = provider.GetRequiredService<IKafkaProducer<string, string>>();
        ProducerOptions options = GetProducerOptions(producer);

        await Assert.That(options.SaslMechanism).IsEqualTo(SaslMechanism.AwsMskIam);
        await Assert.That(options.AwsMskIamConfig).IsNotNull();
        await Assert.That(options.AwsMskIamConfig!.Region).IsEqualTo("us-east-1");
        await Assert.That(options.AwsMskIamConfig.ProfileName).IsEqualTo("msk-prod");
    }

    [Test]
    public async Task AddProducer_WithSaslScramTokenAuthAndNonScramMechanism_ThrowsInvalidOperationException()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Kafka:BootstrapServers"] = "broker1:9092",
            ["Kafka:SaslMechanism"] = "Plain",
            ["Kafka:SaslUsername"] = "user",
            ["Kafka:SaslPassword"] = "password",
            ["Kafka:SaslScramTokenAuth"] = "true"
        });

        void Act()
        {
            services.AddDekaf(builder => builder.AddProducer<string, string>(configuration.GetSection("Kafka")));
        }

        await Assert.That(Act).Throws<InvalidOperationException>()
            .WithMessageContaining("SaslScramTokenAuth requires SaslMechanism ScramSha256 or ScramSha512");
    }

    [Test]
    public async Task AddProducer_WithConfigurationSection_ZeroMaxRecordsPerBatch_MeansNoLimit()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Kafka:BootstrapServers"] = "broker1:9092",
            ["Kafka:MaxRecordsPerBatch"] = "0"
        });

        services.AddDekaf(builder => builder.AddProducer<string, string>(configuration.GetSection("Kafka")));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions options = GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>());

        await Assert.That(options.MaxRecordsPerBatch).IsEqualTo(0);
    }

    [Test]
    public async Task AddProducer_WithConfigurationSection_NegativeMaxRecordsPerBatch_Throws()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Kafka:BootstrapServers"] = "broker1:9092",
            ["Kafka:MaxRecordsPerBatch"] = "-1"
        });

        await Assert.That(async () =>
        {
            services.AddDekaf(builder => builder.AddProducer<string, string>(configuration.GetSection("Kafka")));
            await using ServiceProvider provider = services.BuildServiceProvider();
            provider.GetRequiredService<IKafkaProducer<string, string>>();
        }).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task AddProducer_WithConfigurationSection_ZeroMaxBufferedRecords_MeansNoLimit()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Kafka:BootstrapServers"] = "broker1:9092",
            ["Kafka:MaxBufferedRecords"] = "0"
        });

        services.AddDekaf(builder => builder.AddProducer<string, string>(configuration.GetSection("Kafka")));

        await using ServiceProvider provider = services.BuildServiceProvider();
        ProducerOptions options = GetProducerOptions(provider.GetRequiredService<IKafkaProducer<string, string>>());

        await Assert.That(options.MaxBufferedRecords).IsEqualTo(0);
    }

    [Test]
    public async Task AddProducer_WithConfigurationSection_NegativeMaxBufferedRecords_Throws()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Kafka:BootstrapServers"] = "broker1:9092",
            ["Kafka:MaxBufferedRecords"] = "-1"
        });

        await Assert.That(async () =>
        {
            services.AddDekaf(builder => builder.AddProducer<string, string>(configuration.GetSection("Kafka")));
            await using ServiceProvider provider = services.BuildServiceProvider();
            provider.GetRequiredService<IKafkaProducer<string, string>>();
        }).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task AddProducer_WithConfigurationSection_FluentConfigurationOverridesBoundValues()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Kafka:BootstrapServers"] = "broker1:9092",
            ["Kafka:LingerMs"] = "50",
            ["Kafka:BatchSize"] = "65536"
        });

        services.AddDekaf(builder =>
        {
            builder.AddProducer<string, string>(
                configuration.GetSection("Kafka"),
                producer => producer
                    .WithLinger(TimeSpan.FromMilliseconds(2))
                    .WithBatchSize(1024));
        });

        ServiceProvider provider = services.BuildServiceProvider();
        IKafkaProducer<string, string> producer = provider.GetRequiredService<IKafkaProducer<string, string>>();
        ProducerOptions options = GetProducerOptions(producer);

        await Assert.That(options.LingerMs).IsEqualTo(2);
        await Assert.That(options.BatchSize).IsEqualTo(1024);
        await Assert.That(options.IsAutoTuned).IsTrue();
    }

    [Test]
    public async Task AddConsumer_WithConfigurationSection_BindsConfiguredOptions()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Kafka:Consumers:Orders:BootstrapServers:0"] = "broker1:9092",
            ["Kafka:Consumers:Orders:BootstrapServers:1"] = "broker2:9092",
            ["Kafka:Consumers:Orders:ClientId"] = "orders-consumer",
            ["Kafka:Consumers:Orders:ClientRack"] = "zone-A",
            ["Kafka:Consumers:Orders:GroupId"] = "orders",
            ["Kafka:Consumers:Orders:GroupInstanceId"] = "orders-1",
            ["Kafka:Consumers:Orders:GroupRemoteAssignor"] = "uniform",
            ["Kafka:Consumers:Orders:OffsetCommitMode"] = "Manual",
            ["Kafka:Consumers:Orders:AutoCommitIntervalMs"] = "2000",
            ["Kafka:Consumers:Orders:EnableAutoOffsetStore"] = "false",
            ["Kafka:Consumers:Orders:OffsetStoreTiming"] = "OnDelivery",
            ["Kafka:Consumers:Orders:AutoOffsetReset"] = "Earliest",
            ["Kafka:Consumers:Orders:FetchMinBytes"] = "1024",
            ["Kafka:Consumers:Orders:FetchMaxBytes"] = "2097152",
            ["Kafka:Consumers:Orders:MaxPartitionFetchBytes"] = "1048576",
            ["Kafka:Consumers:Orders:MaxDecompressedBatchBytes"] = "8388608",
            ["Kafka:Consumers:Orders:FetchMaxWaitMs"] = "150",
            ["Kafka:Consumers:Orders:EnableFetchSessions"] = "false",
            ["Kafka:Consumers:Orders:MaxPollRecords"] = "250",
            ["Kafka:Consumers:Orders:MaxPollIntervalMs"] = "120000",
            ["Kafka:Consumers:Orders:SessionTimeoutMs"] = "30000",
            ["Kafka:Consumers:Orders:HeartbeatIntervalMs"] = "10000",
            ["Kafka:Consumers:Orders:RebalanceTimeoutMs"] = "45000",
            ["Kafka:Consumers:Orders:PartitionStopTimeout"] = "00:00:15",
            ["Kafka:Consumers:Orders:IsolationLevel"] = "ReadCommitted",
            ["Kafka:Consumers:Orders:RequestTimeoutMs"] = "15000",
            ["Kafka:Consumers:Orders:DefaultApiTimeoutMs"] = "25000",
            ["Kafka:Consumers:Orders:ReconnectBackoffMs"] = "80",
            ["Kafka:Consumers:Orders:ReconnectBackoffMaxMs"] = "800",
            ["Kafka:Consumers:Orders:ConnectionTimeout"] = "00:00:08",
            ["Kafka:Consumers:Orders:ConnectionTimeoutMax"] = "00:00:24",
            ["Kafka:Consumers:Orders:CheckCrcs"] = "true",
            ["Kafka:Consumers:Orders:UseTls"] = "true",
            ["Kafka:Consumers:Orders:SaslMechanism"] = "ScramSha256",
            ["Kafka:Consumers:Orders:SaslUsername"] = "user",
            ["Kafka:Consumers:Orders:SaslPassword"] = "password",
            ["Kafka:Consumers:Orders:SaslScramTokenAuth"] = "true",
            ["Kafka:Consumers:Orders:SaslScramMaxIterations"] = "8192",
            ["Kafka:Consumers:Orders:EnablePartitionEof"] = "true",
            ["Kafka:Consumers:Orders:SocketSendBufferBytes"] = "4096",
            ["Kafka:Consumers:Orders:SocketReceiveBufferBytes"] = "8192",
            ["Kafka:Consumers:Orders:QueuedMinMessages"] = "1000",
            ["Kafka:Consumers:Orders:QueuedMaxMessagesKbytes"] = "32768",
            ["Kafka:Consumers:Orders:MetadataRecoveryStrategy"] = "None",
            ["Kafka:Consumers:Orders:MetadataClusterCheckEnabled"] = "false",
            ["Kafka:Consumers:Orders:AllowAutoCreateTopics"] = "false",
            ["Kafka:Consumers:Orders:EnableMetricsPush"] = "false",
            ["Kafka:Consumers:Orders:MetadataRecoveryRebootstrapTriggerMs"] = "90000",
            ["Kafka:Consumers:Orders:ClientDnsLookup"] = "ResolveCanonicalBootstrapServersOnly",
            ["Kafka:Consumers:Orders:BootstrapResolveTimeoutMs"] = "12000",
            ["Kafka:Consumers:Orders:PrefetchPipelineDepth"] = "4",
            ["Kafka:Consumers:Orders:ConnectionsPerBroker"] = "2",
            ["Kafka:Consumers:Orders:EnableAdaptiveConnections"] = "false",
            ["Kafka:Consumers:Orders:EnableAdaptiveFetchSizing"] = "true",
            ["Kafka:Consumers:Orders:AdaptiveFetchSizingOptions:MaxFetchMaxBytes"] = "67108864",
            ["Kafka:Consumers:Orders:AdaptiveFetchSizingOptions:ShrinkThreshold"] = "4.5"
        });

        services.AddDekaf(builder =>
        {
            builder.AddConsumer<string, string>(
                configuration.GetSection("Kafka:Consumers:Orders"),
                configureDeadLetterQueue: dlq => dlq.WithTopicSuffix(".dead"));
        });

        ServiceProvider provider = services.BuildServiceProvider();
        IKafkaConsumer<string, string> consumer = provider.GetRequiredService<IKafkaConsumer<string, string>>();
        ConsumerOptions options = GetConsumerOptions(consumer);
        DeadLetterOptions deadLetterOptions = provider.GetRequiredKeyedService<DeadLetterOptions>(
            typeof(IKafkaConsumer<string, string>));

        await Assert.That(options.BootstrapServers.Count).IsEqualTo(2);
        await Assert.That(options.BootstrapServers[0]).IsEqualTo("broker1:9092");
        await Assert.That(options.BootstrapServers[1]).IsEqualTo("broker2:9092");
        await Assert.That(options.ClientId).IsEqualTo("orders-consumer");
        await Assert.That(options.ClientRack).IsEqualTo("zone-A");
        await Assert.That(options.GroupId).IsEqualTo("orders");
        await Assert.That(options.GroupInstanceId).IsEqualTo("orders-1");
        await Assert.That(options.GroupRemoteAssignor).IsEqualTo("uniform");
        await Assert.That(options.OffsetCommitMode).IsEqualTo(OffsetCommitMode.Manual);
        await Assert.That(options.AutoCommitIntervalMs).IsEqualTo(2000);
        await Assert.That(options.EnableAutoOffsetStore).IsFalse();
        await Assert.That(options.OffsetStoreTiming).IsEqualTo(OffsetStoreTiming.OnDelivery);
        await Assert.That(options.AutoOffsetReset).IsEqualTo(AutoOffsetReset.Earliest);
        await Assert.That(options.FetchMinBytes).IsEqualTo(1024);
        await Assert.That(options.FetchMaxBytes).IsEqualTo(2097152);
        await Assert.That(options.MaxPartitionFetchBytes).IsEqualTo(1048576);
        await Assert.That(options.MaxDecompressedBatchBytes).IsEqualTo(8388608);
        await Assert.That(options.FetchMaxWaitMs).IsEqualTo(150);
        await Assert.That(options.EnableFetchSessions).IsFalse();
        await Assert.That(options.MaxPollRecords).IsEqualTo(250);
        await Assert.That(options.MaxPollIntervalMs).IsEqualTo(120000);
        await Assert.That(options.SessionTimeoutMs).IsEqualTo(30000);
        await Assert.That(options.HeartbeatIntervalMs).IsEqualTo(10000);
        await Assert.That(options.RebalanceTimeoutMs).IsEqualTo(45000);
        await Assert.That(options.PartitionStopTimeout).IsEqualTo(TimeSpan.FromSeconds(15));
        await Assert.That(options.IsolationLevel).IsEqualTo(IsolationLevel.ReadCommitted);
        await Assert.That(options.RequestTimeoutMs).IsEqualTo(15000);
        await Assert.That(options.DefaultApiTimeoutMs).IsEqualTo(25000);
        await Assert.That(options.ReconnectBackoffMs).IsEqualTo(80);
        await Assert.That(options.ReconnectBackoffMaxMs).IsEqualTo(800);
        await Assert.That(options.ConnectionTimeout).IsEqualTo(TimeSpan.FromSeconds(8));
        await Assert.That(options.ConnectionTimeoutMax).IsEqualTo(TimeSpan.FromSeconds(24));
        await Assert.That(options.CheckCrcs).IsTrue();
        await Assert.That(options.UseTls).IsTrue();
        await Assert.That(options.SaslMechanism).IsEqualTo(SaslMechanism.ScramSha256);
        await Assert.That(options.SaslUsername).IsEqualTo("user");
        await Assert.That(options.SaslPassword).IsEqualTo("password");
        await Assert.That(options.SaslScramTokenAuth).IsTrue();
        await Assert.That(options.SaslScramMaxIterations).IsEqualTo(8192);
        await Assert.That(options.EnablePartitionEof).IsTrue();
        await Assert.That(options.SocketSendBufferBytes).IsEqualTo(4096);
        await Assert.That(options.SocketReceiveBufferBytes).IsEqualTo(8192);
        await Assert.That(options.QueuedMinMessages).IsEqualTo(1000);
        await Assert.That(options.QueuedMaxMessagesKbytes).IsEqualTo(32768);
        await Assert.That(options.IsAutoTuned).IsFalse();
        await Assert.That(options.MetadataRecoveryStrategy).IsEqualTo(MetadataRecoveryStrategy.None);
        await Assert.That(options.MetadataClusterCheckEnabled).IsFalse();
        await Assert.That(options.AllowAutoCreateTopics).IsFalse();
        await Assert.That(options.EnableMetricsPush).IsFalse();
        await Assert.That(options.MetadataRecoveryRebootstrapTriggerMs).IsEqualTo(90000);
        await Assert.That(options.ClientDnsLookup).IsEqualTo(ClientDnsLookup.ResolveCanonicalBootstrapServersOnly);
        await Assert.That(options.BootstrapResolveTimeoutMs).IsEqualTo(12000);
        await Assert.That(options.PrefetchPipelineDepth).IsEqualTo(4);
        await Assert.That(options.ConnectionsPerBroker).IsEqualTo(2);
        await Assert.That(options.EnableAdaptiveConnections).IsFalse();
        await Assert.That(options.EnableAdaptiveFetchSizing).IsTrue();
        await Assert.That(options.AdaptiveFetchSizingOptions).IsNotNull();
        await Assert.That(options.AdaptiveFetchSizingOptions!.MaxFetchMaxBytes).IsEqualTo(67108864);
#pragma warning disable CS0618 // Existing configuration that sets the obsolete option still binds.
        await Assert.That(options.AdaptiveFetchSizingOptions.ShrinkThreshold).IsEqualTo(4.5);
#pragma warning restore CS0618
        await Assert.That(deadLetterOptions.BootstrapServers).IsEqualTo("broker1:9092,broker2:9092");
        await Assert.That(deadLetterOptions.TopicSuffix).IsEqualTo(".dead");
    }

    [Test]
    public async Task AddConsumer_WithByDurationAutoOffsetReset_BindsIsoDuration()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Kafka:Consumers:Orders:BootstrapServers:0"] = "broker1:9092",
            ["Kafka:Consumers:Orders:AutoOffsetReset"] = "by_duration:PT24H"
        });

        services.AddDekaf(builder => builder.AddConsumer<string, string>(configuration.GetSection("Kafka:Consumers:Orders")));

        ServiceProvider provider = services.BuildServiceProvider();
        IKafkaConsumer<string, string> consumer = provider.GetRequiredService<IKafkaConsumer<string, string>>();
        ConsumerOptions options = GetConsumerOptions(consumer);

        await Assert.That(options.AutoOffsetReset).IsEqualTo(AutoOffsetReset.ByDuration);
        await Assert.That(options.AutoOffsetResetDuration).IsEqualTo(TimeSpan.FromHours(24));
    }

    [Test]
    public async Task AddConsumer_WithByDurationAutoOffsetReset_BindsSplitDuration()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Kafka:Consumers:Orders:BootstrapServers:0"] = "broker1:9092",
            ["Kafka:Consumers:Orders:AutoOffsetReset"] = "ByDuration",
            ["Kafka:Consumers:Orders:AutoOffsetResetDuration"] = "24:00:00"
        });

        services.AddDekaf(builder => builder.AddConsumer<string, string>(configuration.GetSection("Kafka:Consumers:Orders")));

        ServiceProvider provider = services.BuildServiceProvider();
        IKafkaConsumer<string, string> consumer = provider.GetRequiredService<IKafkaConsumer<string, string>>();
        ConsumerOptions options = GetConsumerOptions(consumer);

        await Assert.That(options.AutoOffsetReset).IsEqualTo(AutoOffsetReset.ByDuration);
        await Assert.That(options.AutoOffsetResetDuration).IsEqualTo(TimeSpan.FromHours(24));
    }

    [Test]
    public async Task AddConsumer_WithNewPartitionByDurationReset_BindsIndependentPolicy()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Kafka:Consumers:Orders:BootstrapServers:0"] = "broker1:9092",
            ["Kafka:Consumers:Orders:GroupId"] = "orders-group",
            ["Kafka:Consumers:Orders:AutoOffsetReset"] = "Latest",
            ["Kafka:Consumers:Orders:AutoOffsetResetNewPartitions"] = "by_duration:PT5M"
        });

        services.AddDekaf(builder => builder.AddConsumer<string, string>(configuration.GetSection("Kafka:Consumers:Orders")));

        ServiceProvider provider = services.BuildServiceProvider();
        IKafkaConsumer<string, string> consumer = provider.GetRequiredService<IKafkaConsumer<string, string>>();
        ConsumerOptions options = GetConsumerOptions(consumer);

        await Assert.That(options.AutoOffsetReset).IsEqualTo(AutoOffsetReset.Latest);
        await Assert.That(options.AutoOffsetResetNewPartitions).IsEqualTo(AutoOffsetReset.ByDuration);
        await Assert.That(options.AutoOffsetResetNewPartitionsDuration).IsEqualTo(TimeSpan.FromMinutes(5));
    }

    [Test]
    public async Task AddConsumer_WithByDurationAutoOffsetResetWithoutDuration_ThrowsInvalidOperationException()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Kafka:Consumers:Orders:BootstrapServers:0"] = "broker1:9092",
            ["Kafka:Consumers:Orders:AutoOffsetReset"] = "ByDuration"
        });

        void Act()
        {
            services.AddDekaf(builder => builder.AddConsumer<string, string>(configuration.GetSection("Kafka:Consumers:Orders")));
        }

        await Assert.That(Act).Throws<InvalidOperationException>()
            .WithMessageContaining("AutoOffsetResetDuration is required");
    }

    [Test]
    public async Task AddAdminClient_WithConfigurationSection_BindsConfiguredOptions()
    {
        var services = new ServiceCollection();
        IConfigurationRoot configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Kafka:Admin:BootstrapServers"] = "broker1:9092",
            ["Kafka:Admin:ClientId"] = "admin-client",
            ["Kafka:Admin:RequestTimeoutMs"] = "45000",
            ["Kafka:Admin:ReconnectBackoffMs"] = "90",
            ["Kafka:Admin:ReconnectBackoffMaxMs"] = "900",
            ["Kafka:Admin:ConnectionTimeout"] = "00:00:09",
            ["Kafka:Admin:ConnectionTimeoutMax"] = "00:00:27",
            ["Kafka:Admin:UseTls"] = "true",
            ["Kafka:Admin:SaslMechanism"] = "ScramSha512",
            ["Kafka:Admin:SaslUsername"] = "admin",
            ["Kafka:Admin:SaslPassword"] = "secret",
            ["Kafka:Admin:SaslScramTokenAuth"] = "true",
            ["Kafka:Admin:SaslScramMaxIterations"] = "8192",
            ["Kafka:Admin:MetadataRecoveryStrategy"] = "None",
            ["Kafka:Admin:MetadataClusterCheckEnabled"] = "false",
            ["Kafka:Admin:MetadataRecoveryRebootstrapTriggerMs"] = "120000",
            ["Kafka:Admin:ClientDnsLookup"] = "ResolveCanonicalBootstrapServersOnly",
            ["Kafka:Admin:BootstrapResolveTimeoutMs"] = "13000"
        });

        services.AddDekaf(builder => builder.AddAdminClient(configuration.GetSection("Kafka:Admin")));

        ServiceProvider provider = services.BuildServiceProvider();
        IAdminClient admin = provider.GetRequiredService<IAdminClient>();
        AdminClientOptions options = GetAdminOptions(admin);

        await Assert.That(options.BootstrapServers.Count).IsEqualTo(1);
        await Assert.That(options.BootstrapServers[0]).IsEqualTo("broker1:9092");
        await Assert.That(options.ClientId).IsEqualTo("admin-client");
        await Assert.That(options.RequestTimeoutMs).IsEqualTo(45000);
        await Assert.That(options.ReconnectBackoffMs).IsEqualTo(90);
        await Assert.That(options.ReconnectBackoffMaxMs).IsEqualTo(900);
        await Assert.That(options.ConnectionTimeout).IsEqualTo(TimeSpan.FromSeconds(9));
        await Assert.That(options.ConnectionTimeoutMax).IsEqualTo(TimeSpan.FromSeconds(27));
        await Assert.That(options.UseTls).IsTrue();
        await Assert.That(options.SaslMechanism).IsEqualTo(SaslMechanism.ScramSha512);
        await Assert.That(options.SaslUsername).IsEqualTo("admin");
        await Assert.That(options.SaslPassword).IsEqualTo("secret");
        await Assert.That(options.SaslScramTokenAuth).IsTrue();
        await Assert.That(options.SaslScramMaxIterations).IsEqualTo(8192);
        await Assert.That(options.MetadataRecoveryStrategy).IsEqualTo(MetadataRecoveryStrategy.None);
        await Assert.That(options.MetadataClusterCheckEnabled).IsFalse();
        await Assert.That(options.MetadataRecoveryRebootstrapTriggerMs).IsEqualTo(120000);
        await Assert.That(options.ClientDnsLookup).IsEqualTo(ClientDnsLookup.ResolveCanonicalBootstrapServersOnly);
        await Assert.That(options.BootstrapResolveTimeoutMs).IsEqualTo(13000);
    }

    #endregion

    #region AdminClientServiceBuilder Chaining Tests

    [Test]
    public async Task AdminClientServiceBuilder_WithBootstrapServers_ReturnsSelf()
    {
        var builder = new AdminClientServiceBuilder();
        AdminClientServiceBuilder result = builder.WithBootstrapServers("localhost:9092");
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task AdminClientServiceBuilder_WithClientId_ReturnsSelf()
    {
        var builder = new AdminClientServiceBuilder();
        AdminClientServiceBuilder result = builder.WithClientId("admin");
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    [Test]
    public async Task AdminClientServiceBuilder_UseTls_ReturnsSelf()
    {
        var builder = new AdminClientServiceBuilder();
        AdminClientServiceBuilder result = builder.UseTls();
        await Assert.That(result).IsSameReferenceAs(builder);
    }

    #endregion

    #region IInitializableKafkaClient Registration Tests

    [Test]
    public async Task AddProducer_RegistersAsInitializableKafkaClient()
    {
        var services = new ServiceCollection();

        services.AddDekaf(builder => builder.AddProducer<string, string>(p => p.WithBootstrapServers("localhost:9092")));

        var descriptors = services.Where(d => d.ServiceType == typeof(IInitializableKafkaClient)).ToList();
        await Assert.That(descriptors.Count).IsEqualTo(1);
        await Assert.That(descriptors[0].Lifetime).IsEqualTo(ServiceLifetime.Singleton);
    }

    [Test]
    public async Task AddConsumer_RegistersAsInitializableKafkaClient()
    {
        var services = new ServiceCollection();

        services.AddDekaf(builder =>
        {
            builder.AddConsumer<string, string>(c => c
                .WithBootstrapServers("localhost:9092")
                .WithGroupId("test-group"));
        });

        var descriptors = services.Where(d => d.ServiceType == typeof(IInitializableKafkaClient)).ToList();
        await Assert.That(descriptors.Count).IsEqualTo(1);
        await Assert.That(descriptors[0].Lifetime).IsEqualTo(ServiceLifetime.Singleton);
    }

    [Test]
    public async Task AddProducerAndConsumer_RegistersBothAsInitializableKafkaClient()
    {
        var services = new ServiceCollection();

        services.AddDekaf(builder =>
        {
            builder.AddProducer<string, string>(p => p.WithBootstrapServers("localhost:9092"));
            builder.AddConsumer<string, string>(c => c
                .WithBootstrapServers("localhost:9092")
                .WithGroupId("test-group"));
        });

        var descriptors = services.Where(d => d.ServiceType == typeof(IInitializableKafkaClient)).ToList();
        await Assert.That(descriptors.Count).IsEqualTo(2);
    }

    [Test]
    public async Task AddKeyedProducerAndConsumer_RegisterAsInitializableKafkaClients()
    {
        var services = new ServiceCollection();

        services.AddDekaf(builder =>
        {
            builder.AddProducer<string, string>("orders", p => p.WithBootstrapServers("localhost:9092"));
            builder.AddConsumer<string, string>("orders", c => c
                .WithBootstrapServers("localhost:9092")
                .WithGroupId("orders"));
        });

        ServiceProvider provider = services.BuildServiceProvider();
        IKafkaProducer<string, string> producer = provider.GetRequiredKeyedService<IKafkaProducer<string, string>>("orders");
        IKafkaConsumer<string, string> consumer = provider.GetRequiredKeyedService<IKafkaConsumer<string, string>>("orders");
        var initializables = provider.GetServices<IInitializableKafkaClient>().ToList();

        await Assert.That(initializables.Count).IsEqualTo(2);
        await Assert.That(initializables).Contains(producer);
        await Assert.That(initializables).Contains(consumer);
    }

    #endregion

    #region IHostedService Registration Tests

    [Test]
    public async Task AddDekaf_RegistersHostedService()
    {
        var services = new ServiceCollection();

        services.AddDekaf(_ =>
        {
        });

        var descriptors = services.Where(d => d.ServiceType == typeof(IHostedService)).ToList();
        await Assert.That(descriptors.Count).IsEqualTo(1);
    }

    [Test]
    public async Task AddDekaf_CalledMultipleTimes_RegistersHostedServiceOnce()
    {
        var services = new ServiceCollection();

        services.AddDekaf(_ =>
        {
        });
        services.AddDekaf(_ =>
        {
        });

        var descriptors = services.Where(d => d.ServiceType == typeof(IHostedService)).ToList();
        await Assert.That(descriptors.Count).IsEqualTo(1);
    }

    #endregion

    #region DekafBuilder Chaining Tests

    [Test]
    public async Task DekafBuilder_AddProducer_ReturnsSelf()
    {
        var services = new ServiceCollection();
        DekafBuilder? capturedBuilder = null;
        DekafBuilder? capturedResult = null;

        services.AddDekaf(builder =>
        {
            capturedBuilder = builder;
            capturedResult = builder.AddProducer<string, string>(p => p.WithBootstrapServers("localhost:9092"));
        });

        await Assert.That(capturedResult).IsSameReferenceAs(capturedBuilder);
    }

    [Test]
    public async Task DekafBuilder_AddConsumer_ReturnsSelf()
    {
        var services = new ServiceCollection();
        DekafBuilder? capturedBuilder = null;
        DekafBuilder? capturedResult = null;

        services.AddDekaf(builder =>
        {
            capturedBuilder = builder;
            capturedResult = builder.AddConsumer<string, string>(c => c
                .WithBootstrapServers("localhost:9092")
                .WithGroupId("test"));
        });

        await Assert.That(capturedResult).IsSameReferenceAs(capturedBuilder);
    }

    [Test]
    public async Task DekafBuilder_AddAdminClient_ReturnsSelf()
    {
        var services = new ServiceCollection();
        DekafBuilder? capturedBuilder = null;
        DekafBuilder? capturedResult = null;

        services.AddDekaf(builder =>
        {
            capturedBuilder = builder;
            capturedResult = builder.AddAdminClient(a => a.WithBootstrapServers("localhost:9092"));
        });

        await Assert.That(capturedResult).IsSameReferenceAs(capturedBuilder);
    }

    #endregion

    #region Global Interceptor Registration Tests

    [Test]
    public async Task DekafBuilder_AddGlobalProducerInterceptor_ReturnsSelf()
    {
        var services = new ServiceCollection();
        DekafBuilder? capturedBuilder = null;
        DekafBuilder? capturedResult = null;

        services.AddDekaf(builder =>
        {
            capturedBuilder = builder;
            capturedResult = builder.AddGlobalProducerInterceptor<TestProducerInterceptor>();
        });

        await Assert.That(capturedResult).IsSameReferenceAs(capturedBuilder);
    }

    [Test]
    public async Task DekafBuilder_AddGlobalConsumerInterceptor_ReturnsSelf()
    {
        var services = new ServiceCollection();
        DekafBuilder? capturedBuilder = null;
        DekafBuilder? capturedResult = null;

        services.AddDekaf(builder =>
        {
            capturedBuilder = builder;
            capturedResult = builder.AddGlobalConsumerInterceptor<TestConsumerInterceptor>();
        });

        await Assert.That(capturedResult).IsSameReferenceAs(capturedBuilder);
    }

    [Test]
    public async Task DekafBuilder_AddGlobalProducerInterceptor_NullType_ThrowsArgumentNullException()
    {
        var services = new ServiceCollection();

        await Assert.That(() =>
        {
            services.AddDekaf(builder => builder.AddGlobalProducerInterceptor(null!));
        }).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task DekafBuilder_AddGlobalConsumerInterceptor_NullType_ThrowsArgumentNullException()
    {
        var services = new ServiceCollection();

        await Assert.That(() =>
        {
            services.AddDekaf(builder => builder.AddGlobalConsumerInterceptor(null!));
        }).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task DekafBuilder_GlobalAndPerInstanceInterceptors_ProducerRegistered()
    {
        var services = new ServiceCollection();

        services.AddDekaf(builder =>
        {
            builder.AddGlobalProducerInterceptor<TestProducerInterceptor>();
            builder.AddProducer<string, string>(p =>
            {
                p.WithBootstrapServers("localhost:9092");
                p.AddInterceptor(new TestProducerInterceptor());
            });
        });

        ServiceDescriptor? descriptor = services.FirstOrDefault(d => d.ServiceType == typeof(IKafkaProducer<string, string>));
        await Assert.That(descriptor).IsNotNull();
    }

    [Test]
    public async Task DekafBuilder_GlobalAndPerInstanceInterceptors_ConsumerRegistered()
    {
        var services = new ServiceCollection();

        services.AddDekaf(builder =>
        {
            builder.AddGlobalConsumerInterceptor<TestConsumerInterceptor>();
            builder.AddConsumer<string, string>(c =>
            {
                c.WithBootstrapServers("localhost:9092")
                    .WithGroupId("test-group");
                c.AddInterceptor(new TestConsumerInterceptor());
            });
        });

        ServiceDescriptor? descriptor = services.FirstOrDefault(d => d.ServiceType == typeof(IKafkaConsumer<string, string>));
        await Assert.That(descriptor).IsNotNull();
    }

    #endregion

    private static IConfigurationRoot BuildConfiguration(Dictionary<string, string?> values)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
    }

    private static ProducerOptions GetProducerOptions<TKey, TValue>(IKafkaProducer<TKey, TValue> producer)
    {
        System.Reflection.FieldInfo field = producer.GetType().GetField("_options", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find _options field");
        return (ProducerOptions)field.GetValue(producer)!;
    }

    private static ConsumerOptions GetConsumerOptions<TKey, TValue>(IKafkaConsumer<TKey, TValue> consumer)
    {
        System.Reflection.FieldInfo field = consumer.GetType().GetField("_options", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find _options field");
        return (ConsumerOptions)field.GetValue(consumer)!;
    }

    private static AdminClientOptions GetAdminOptions(IAdminClient admin)
    {
        System.Reflection.FieldInfo field = admin.GetType().GetField("_options", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find _options field");
        return (AdminClientOptions)field.GetValue(admin)!;
    }

    private sealed class RejectAllRecords : IConsumerRecordFilter
    {
        public bool ShouldDeserialize(scoped in ConsumerRecordFilterContext context)
        {
            return false;
        }
    }

    private sealed record RegistrationSettings(
        string BootstrapServers,
        string ProducerClientId,
        string ConsumerGroupId,
        string AdminClientId);

    #region Test Interceptor Implementations

    private sealed class TestProducerInterceptor : IProducerInterceptor<string, string>
    {
        public ProducerMessage<string, string> OnSend(ProducerMessage<string, string> message)
        {
            return message;
        }
        public void OnAcknowledgement(RecordMetadata metadata, Exception? exception)
        {
        }
    }

    private sealed class TestConsumerInterceptor : IConsumerInterceptor<string, string>
    {
        public ConsumeResult<string, string> OnConsume(ConsumeResult<string, string> result)
        {
            return result;
        }
        public void OnCommit(IReadOnlyList<TopicPartitionOffset> offsets)
        {
        }
    }

    #endregion
}
