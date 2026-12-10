using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Security;
using System.Xml;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Consumer.DeadLetter;
using Dekaf.Internal;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Security;
using Dekaf.Security.Sasl;
using Dekaf.ShareConsumer;
using Dekaf.Telemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Dekaf.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering Dekaf services.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Adds Dekaf services to the service collection.
    /// Registers a hosted service that automatically initializes all Kafka clients at host startup.
    /// </summary>
    public static IServiceCollection AddDekaf(this IServiceCollection services, Action<DekafBuilder> configure)
    {
        var builder = new DekafBuilder(services);

        // Register the initialization hosted service before running the callback: hosted services
        // start in registration order, so this guarantees all Dekaf clients are initialized before
        // any hosted consumer service registered inside the callback (e.g. via AddConsumerService)
        // starts processing. The consumer that such a service owns is the exception: the service
        // initializes it with its own transient-failure retry (see HostedServiceOwnedClient).
        // TryAddEnumerable avoids duplicates if AddDekaf is called multiple times.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, DekafInitializationService>());

        configure(builder);

        return services;
    }
}

/// <summary>
/// Computes the keyed-DI keys shared between consumer registration and the hosting helpers,
/// so the key convention cannot drift between the two assemblies.
/// </summary>
internal static class DekafConsumerRegistrationKeys
{
    internal static object DeadLetterOptionsKey<TKey, TValue>(object? serviceKey)
    {
        return serviceKey ?? typeof(IKafkaConsumer<TKey, TValue>);
    }
}

/// <summary>
/// Builder for configuring Dekaf services.
/// </summary>
public sealed class DekafBuilder
{
    internal const string ConfigurationBindingRequiresDynamicCode =
        "IConfiguration binding uses Microsoft.Extensions.Configuration.Binder. Use typed options overloads for NativeAOT.";
    internal const string ConfigurationBindingRequiresUnreferencedCode =
        "IConfiguration binding may require members that are trimmed. Use typed options overloads for NativeAOT.";
    private const string DynamicInterceptorRequiresDynamicCode =
        "Type-based global interceptors can close generic types and activate them dynamically. Use closed factory overloads for NativeAOT.";
    private const string DynamicInterceptorRequiresUnreferencedCode =
        "Type-based global interceptor activation may require constructors that are trimmed. Use closed factory overloads for NativeAOT.";

    private readonly IServiceCollection _services;
    private readonly List<Func<IServiceProvider, Type, Type, object?>> _globalProducerInterceptorFactories = [];
    private readonly List<Func<IServiceProvider, Type, Type, object?>> _globalConsumerInterceptorFactories = [];

    internal DekafBuilder(IServiceCollection services)
    {
        _services = services;
    }

    /// <summary>
    /// Gets the underlying service collection, for registrations that go beyond Dekaf clients
    /// (e.g. hosted services layered on top of a registered consumer).
    /// </summary>
    public IServiceCollection Services => _services;

    /// <summary>
    /// Registers a global producer interceptor type that will be applied to all producers.
    /// Global interceptors execute before per-instance interceptors, in registration order.
    /// The interceptor is constructed via <see cref="ActivatorUtilities"/> for DI constructor injection support.
    /// </summary>
    /// <param name="interceptorType">
    /// The interceptor type. Can be an open generic type definition (e.g., <c>typeof(TracingInterceptor&lt;,&gt;)</c>)
    /// which will be closed with the producer's TKey/TValue, or a concrete type implementing
    /// <see cref="IProducerInterceptor{TKey, TValue}"/> for specific type combinations.
    /// </param>
    /// <returns>The builder instance for method chaining.</returns>
    [RequiresDynamicCode(DynamicInterceptorRequiresDynamicCode)]
    [RequiresUnreferencedCode(DynamicInterceptorRequiresUnreferencedCode)]
    public DekafBuilder AddGlobalProducerInterceptor(Type interceptorType)
    {
        ArgumentNullException.ThrowIfNull(interceptorType);
        _globalProducerInterceptorFactories.Add((serviceProvider, keyType, valueType) =>
        {
            Type closedType = interceptorType.IsGenericTypeDefinition
                ? interceptorType.MakeGenericType(keyType, valueType)
                : interceptorType;
            return ActivatorUtilities.CreateInstance(serviceProvider, closedType);
        });
        return this;
    }

    /// <summary>
    /// Registers a global producer interceptor instance for one closed producer key/value pair.
    /// </summary>
    /// <typeparam name="TKey">Producer key type.</typeparam>
    /// <typeparam name="TValue">Producer value type.</typeparam>
    /// <param name="interceptor">The interceptor instance to apply.</param>
    /// <returns>The builder instance for method chaining.</returns>
    public DekafBuilder AddGlobalProducerInterceptor<TKey, TValue>(
        IProducerInterceptor<TKey, TValue> interceptor)
    {
        ArgumentNullException.ThrowIfNull(interceptor);
        return AddGlobalProducerInterceptor<TKey, TValue>(_ => interceptor);
    }

    /// <summary>
    /// Registers a global producer interceptor factory for one closed producer key/value pair.
    /// </summary>
    /// <typeparam name="TKey">Producer key type.</typeparam>
    /// <typeparam name="TValue">Producer value type.</typeparam>
    /// <param name="factory">Factory used to create the interceptor from the service provider.</param>
    /// <returns>The builder instance for method chaining.</returns>
    public DekafBuilder AddGlobalProducerInterceptor<TKey, TValue>(
        Func<IServiceProvider, IProducerInterceptor<TKey, TValue>> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _globalProducerInterceptorFactories.Add((serviceProvider, keyType, valueType) =>
            keyType == typeof(TKey) && valueType == typeof(TValue)
                ? factory(serviceProvider)
                : null);
        return this;
    }

    /// <summary>
    /// Registers a global producer interceptor type for one closed producer key/value pair.
    /// The interceptor is resolved from the service provider.
    /// </summary>
    /// <typeparam name="TKey">Producer key type.</typeparam>
    /// <typeparam name="TValue">Producer value type.</typeparam>
    /// <typeparam name="TInterceptor">The registered interceptor service type.</typeparam>
    /// <returns>The builder instance for method chaining.</returns>
    public DekafBuilder AddGlobalProducerInterceptor<TKey, TValue, TInterceptor>()
        where TInterceptor : class, IProducerInterceptor<TKey, TValue>
    {
        return AddGlobalProducerInterceptor<TKey, TValue>(static serviceProvider =>
            serviceProvider.GetRequiredService<TInterceptor>());
    }

    /// <summary>
    /// Registers a global producer interceptor type that will be applied to all producers.
    /// </summary>
    /// <typeparam name="T">The concrete interceptor type.</typeparam>
    /// <returns>The builder instance for method chaining.</returns>
    [RequiresDynamicCode(DynamicInterceptorRequiresDynamicCode)]
    [RequiresUnreferencedCode(DynamicInterceptorRequiresUnreferencedCode)]
    public DekafBuilder AddGlobalProducerInterceptor<T>()
    {
        return AddGlobalProducerInterceptor(typeof(T));
    }

    /// <summary>
    /// Registers a global consumer interceptor type that will be applied to all consumers.
    /// Global interceptors execute before per-instance interceptors, in registration order.
    /// The interceptor is constructed via <see cref="ActivatorUtilities"/> for DI constructor injection support.
    /// </summary>
    /// <param name="interceptorType">
    /// The interceptor type. Can be an open generic type definition (e.g., <c>typeof(TracingInterceptor&lt;,&gt;)</c>)
    /// which will be closed with the consumer's TKey/TValue, or a concrete type implementing
    /// <see cref="IConsumerInterceptor{TKey, TValue}"/> for specific type combinations.
    /// </param>
    /// <returns>The builder instance for method chaining.</returns>
    [RequiresDynamicCode(DynamicInterceptorRequiresDynamicCode)]
    [RequiresUnreferencedCode(DynamicInterceptorRequiresUnreferencedCode)]
    public DekafBuilder AddGlobalConsumerInterceptor(Type interceptorType)
    {
        ArgumentNullException.ThrowIfNull(interceptorType);
        _globalConsumerInterceptorFactories.Add((serviceProvider, keyType, valueType) =>
        {
            Type closedType = interceptorType.IsGenericTypeDefinition
                ? interceptorType.MakeGenericType(keyType, valueType)
                : interceptorType;
            return ActivatorUtilities.CreateInstance(serviceProvider, closedType);
        });
        return this;
    }

    /// <summary>
    /// Registers a global consumer interceptor instance for one closed consumer key/value pair.
    /// </summary>
    /// <typeparam name="TKey">Consumer key type.</typeparam>
    /// <typeparam name="TValue">Consumer value type.</typeparam>
    /// <param name="interceptor">The interceptor instance to apply.</param>
    /// <returns>The builder instance for method chaining.</returns>
    public DekafBuilder AddGlobalConsumerInterceptor<TKey, TValue>(
        IConsumerInterceptor<TKey, TValue> interceptor)
    {
        ArgumentNullException.ThrowIfNull(interceptor);
        return AddGlobalConsumerInterceptor<TKey, TValue>(_ => interceptor);
    }

    /// <summary>
    /// Registers a global consumer interceptor factory for one closed consumer key/value pair.
    /// </summary>
    /// <typeparam name="TKey">Consumer key type.</typeparam>
    /// <typeparam name="TValue">Consumer value type.</typeparam>
    /// <param name="factory">Factory used to create the interceptor from the service provider.</param>
    /// <returns>The builder instance for method chaining.</returns>
    public DekafBuilder AddGlobalConsumerInterceptor<TKey, TValue>(
        Func<IServiceProvider, IConsumerInterceptor<TKey, TValue>> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _globalConsumerInterceptorFactories.Add((serviceProvider, keyType, valueType) =>
            keyType == typeof(TKey) && valueType == typeof(TValue)
                ? factory(serviceProvider)
                : null);
        return this;
    }

    /// <summary>
    /// Registers a global consumer interceptor type for one closed consumer key/value pair.
    /// The interceptor is resolved from the service provider.
    /// </summary>
    /// <typeparam name="TKey">Consumer key type.</typeparam>
    /// <typeparam name="TValue">Consumer value type.</typeparam>
    /// <typeparam name="TInterceptor">The registered interceptor service type.</typeparam>
    /// <returns>The builder instance for method chaining.</returns>
    public DekafBuilder AddGlobalConsumerInterceptor<TKey, TValue, TInterceptor>()
        where TInterceptor : class, IConsumerInterceptor<TKey, TValue>
    {
        return AddGlobalConsumerInterceptor<TKey, TValue>(static serviceProvider =>
            serviceProvider.GetRequiredService<TInterceptor>());
    }

    /// <summary>
    /// Registers a global consumer interceptor type that will be applied to all consumers.
    /// </summary>
    /// <typeparam name="T">The concrete interceptor type.</typeparam>
    /// <returns>The builder instance for method chaining.</returns>
    [RequiresDynamicCode(DynamicInterceptorRequiresDynamicCode)]
    [RequiresUnreferencedCode(DynamicInterceptorRequiresUnreferencedCode)]
    public DekafBuilder AddGlobalConsumerInterceptor<T>()
    {
        return AddGlobalConsumerInterceptor(typeof(T));
    }

    /// <summary>
    /// Adds a producer to the service collection.
    /// </summary>
    /// <param name="configure">Configures the full producer builder surface.</param>
    public DekafBuilder AddProducer<TKey, TValue>(Action<ProducerBuilder<TKey, TValue>> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var builder = new ProducerBuilder<TKey, TValue>();
        configure(builder);
        return AddProducerCore(serviceKey: null, isKeyed: false, _ => builder);
    }

    /// <summary>
    /// Adds a producer configured from typed options.
    /// </summary>
    /// <param name="options">Producer options to apply.</param>
    /// <param name="configure">Optional additional producer configuration.</param>
    public DekafBuilder AddProducer<TKey, TValue>(
        ProducerOptions options,
        Action<ProducerBuilder<TKey, TValue>>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        return AddProducer<TKey, TValue>(producer =>
        {
            DekafOptionsBinding.ApplyProducer(options, producer);
            configure?.Invoke(producer);
        });
    }

    /// <summary>
    /// Adds a keyed producer to the service collection.
    /// </summary>
    /// <param name="serviceKey">Key used to resolve the producer through keyed DI.</param>
    /// <param name="configure">Configures the full producer builder surface.</param>
    public DekafBuilder AddProducer<TKey, TValue>(
        object serviceKey,
        Action<ProducerBuilder<TKey, TValue>> configure)
    {
        ArgumentNullException.ThrowIfNull(serviceKey);
        ArgumentNullException.ThrowIfNull(configure);
        var builder = new ProducerBuilder<TKey, TValue>();
        configure(builder);
        return AddProducerCore(serviceKey, isKeyed: true, _ => builder);
    }

    /// <summary>
    /// Adds a keyed producer configured from typed options.
    /// </summary>
    /// <param name="serviceKey">Key used to resolve the producer through keyed DI.</param>
    /// <param name="options">Producer options to apply.</param>
    /// <param name="configure">Optional additional producer configuration.</param>
    public DekafBuilder AddProducer<TKey, TValue>(
        object serviceKey,
        ProducerOptions options,
        Action<ProducerBuilder<TKey, TValue>>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(serviceKey);
        ArgumentNullException.ThrowIfNull(options);

        return AddProducer<TKey, TValue>(serviceKey, producer =>
        {
            DekafOptionsBinding.ApplyProducer(options, producer);
            configure?.Invoke(producer);
        });
    }

    internal DekafBuilder AddProviderConfiguredProducer<TKey, TValue>(
        object? serviceKey,
        bool isKeyed,
        Action<IServiceProvider, ProducerBuilder<TKey, TValue>> configure)
    {
        return AddProducerCore(serviceKey, isKeyed, serviceProvider =>
        {
            var builder = new ProducerBuilder<TKey, TValue>();
            configure(serviceProvider, builder);
            return builder;
        });
    }

    private DekafBuilder AddProducerCore<TKey, TValue>(
        object? serviceKey,
        bool isKeyed,
        Func<IServiceProvider, ProducerBuilder<TKey, TValue>> builderFactory)
    {
        List<Func<IServiceProvider, Type, Type, object?>> globalFactories = _globalProducerInterceptorFactories;

        if (isKeyed)
        {
            _services.AddKeyedSingleton<IKafkaProducer<TKey, TValue>>(
                serviceKey!,
                (sp, _) => BuildProducer(sp, builderFactory(sp), globalFactories));

            // Register as IInitializableKafkaClient (resolves the same keyed singleton instance).
            _services.AddSingleton<IInitializableKafkaClient>(sp =>
                sp.GetRequiredKeyedService<IKafkaProducer<TKey, TValue>>(serviceKey!));
        }
        else
        {
            _services.AddSingleton<IKafkaProducer<TKey, TValue>>(sp =>
                BuildProducer(sp, builderFactory(sp), globalFactories));

            // Register as IInitializableKafkaClient (resolves the same singleton instance).
            _services.AddSingleton<IInitializableKafkaClient>(sp =>
                sp.GetRequiredService<IKafkaProducer<TKey, TValue>>());
        }

        return this;
    }

    /// <summary>
    /// Adds a producer configured from an <see cref="IConfiguration"/> section.
    /// Fluent configuration runs after binding, so it can override config values and add services such as serializers.
    /// </summary>
    /// <param name="configuration">Configuration section using <see cref="ProducerOptions"/> property names.</param>
    /// <param name="configure">Optional additional producer configuration.</param>
    [RequiresDynamicCode(ConfigurationBindingRequiresDynamicCode)]
    [RequiresUnreferencedCode(ConfigurationBindingRequiresUnreferencedCode)]
    public DekafBuilder AddProducer<TKey, TValue>(
        IConfiguration configuration,
        Action<ProducerBuilder<TKey, TValue>>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        return AddProducer<TKey, TValue>(producer =>
        {
            DekafConfigurationBinding.ApplyProducer(configuration, producer);
            configure?.Invoke(producer);
        });
    }

    /// <summary>
    /// Adds a keyed producer configured from an <see cref="IConfiguration"/> section.
    /// Fluent configuration runs after binding, so it can override config values and add services such as serializers.
    /// </summary>
    /// <param name="serviceKey">Key used to resolve the producer through keyed DI.</param>
    /// <param name="configuration">Configuration section using <see cref="ProducerOptions"/> property names.</param>
    /// <param name="configure">Optional additional producer configuration.</param>
    [RequiresDynamicCode(ConfigurationBindingRequiresDynamicCode)]
    [RequiresUnreferencedCode(ConfigurationBindingRequiresUnreferencedCode)]
    public DekafBuilder AddProducer<TKey, TValue>(
        object serviceKey,
        IConfiguration configuration,
        Action<ProducerBuilder<TKey, TValue>>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(serviceKey);
        ArgumentNullException.ThrowIfNull(configuration);

        return AddProducer<TKey, TValue>(serviceKey, producer =>
        {
            DekafConfigurationBinding.ApplyProducer(configuration, producer);
            configure?.Invoke(producer);
        });
    }

    /// <summary>
    /// Adds a producer configured from an <see cref="IConfiguration"/> section shaped like
    /// Confluent.Kafka <c>ProducerConfig</c>. Fluent configuration runs after translation.
    /// </summary>
    /// <remarks>
    /// This adapter does not reference Confluent.Kafka. Settings without an exact Dekaf
    /// equivalent are rejected instead of being silently ignored.
    /// </remarks>
    /// <param name="configuration">The Confluent <c>ProducerConfig</c> JSON section.</param>
    /// <param name="configure">Optional additional producer configuration.</param>
    [RequiresDynamicCode(ConfigurationBindingRequiresDynamicCode)]
    [RequiresUnreferencedCode(ConfigurationBindingRequiresUnreferencedCode)]
    public DekafBuilder AddProducerFromConfluentConfig<TKey, TValue>(
        IConfiguration configuration,
        Action<ProducerBuilder<TKey, TValue>>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        return AddProducer<TKey, TValue>(producer =>
        {
            ConfluentConfigurationBinding.ApplyProducer(configuration, producer);
            configure?.Invoke(producer);
        });
    }

    /// <summary>
    /// Adds a keyed producer configured from an <see cref="IConfiguration"/> section shaped
    /// like Confluent.Kafka <c>ProducerConfig</c>. Fluent configuration runs after translation.
    /// </summary>
    /// <param name="serviceKey">Key used to resolve the producer through keyed DI.</param>
    /// <param name="configuration">The Confluent <c>ProducerConfig</c> JSON section.</param>
    /// <param name="configure">Optional additional producer configuration.</param>
    [RequiresDynamicCode(ConfigurationBindingRequiresDynamicCode)]
    [RequiresUnreferencedCode(ConfigurationBindingRequiresUnreferencedCode)]
    public DekafBuilder AddProducerFromConfluentConfig<TKey, TValue>(
        object serviceKey,
        IConfiguration configuration,
        Action<ProducerBuilder<TKey, TValue>>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(serviceKey);
        ArgumentNullException.ThrowIfNull(configuration);

        return AddProducer<TKey, TValue>(serviceKey, producer =>
        {
            ConfluentConfigurationBinding.ApplyProducer(configuration, producer);
            configure?.Invoke(producer);
        });
    }

    /// <summary>
    /// Adds a consumer to the service collection.
    /// </summary>
    /// <param name="configure">Configures the full consumer builder surface.</param>
    /// <param name="configureDeadLetterQueue">Optional dead letter queue configuration for hosted consumer services.</param>
    public DekafBuilder AddConsumer<TKey, TValue>(
        Action<ConsumerBuilder<TKey, TValue>> configure,
        Action<DeadLetterQueueBuilder>? configureDeadLetterQueue = null)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return AddConsumerCore(serviceKey: null, isKeyed: false, configure, configureDeadLetterQueue);
    }

    /// <summary>
    /// Adds a consumer configured from typed options.
    /// </summary>
    /// <param name="options">Consumer options to apply.</param>
    /// <param name="configure">Optional additional consumer configuration.</param>
    /// <param name="configureDeadLetterQueue">Optional dead letter queue configuration for hosted consumer services.</param>
    public DekafBuilder AddConsumer<TKey, TValue>(
        ConsumerOptions options,
        Action<ConsumerBuilder<TKey, TValue>>? configure = null,
        Action<DeadLetterQueueBuilder>? configureDeadLetterQueue = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        return AddConsumer<TKey, TValue>(
            consumer =>
            {
                DekafOptionsBinding.ApplyConsumer(options, consumer);
                configure?.Invoke(consumer);
            },
            configureDeadLetterQueue);
    }

    /// <summary>
    /// Adds a keyed consumer to the service collection.
    /// </summary>
    /// <param name="serviceKey">Key used to resolve the consumer through keyed DI.</param>
    /// <param name="configure">Configures the full consumer builder surface.</param>
    /// <param name="configureDeadLetterQueue">Optional dead letter queue configuration for hosted consumer services.</param>
    public DekafBuilder AddConsumer<TKey, TValue>(
        object serviceKey,
        Action<ConsumerBuilder<TKey, TValue>> configure,
        Action<DeadLetterQueueBuilder>? configureDeadLetterQueue = null)
    {
        ArgumentNullException.ThrowIfNull(serviceKey);
        ArgumentNullException.ThrowIfNull(configure);
        return AddConsumerCore(serviceKey, isKeyed: true, configure, configureDeadLetterQueue);
    }

    /// <summary>
    /// Adds a keyed consumer configured from typed options.
    /// </summary>
    /// <param name="serviceKey">Key used to resolve the consumer through keyed DI.</param>
    /// <param name="options">Consumer options to apply.</param>
    /// <param name="configure">Optional additional consumer configuration.</param>
    /// <param name="configureDeadLetterQueue">Optional dead letter queue configuration for hosted consumer services.</param>
    public DekafBuilder AddConsumer<TKey, TValue>(
        object serviceKey,
        ConsumerOptions options,
        Action<ConsumerBuilder<TKey, TValue>>? configure = null,
        Action<DeadLetterQueueBuilder>? configureDeadLetterQueue = null)
    {
        ArgumentNullException.ThrowIfNull(serviceKey);
        ArgumentNullException.ThrowIfNull(options);

        return AddConsumer<TKey, TValue>(
            serviceKey,
            consumer =>
            {
                DekafOptionsBinding.ApplyConsumer(options, consumer);
                configure?.Invoke(consumer);
            },
            configureDeadLetterQueue);
    }

    /// <summary>
    /// Adds a consumer configured from an <see cref="IConfiguration"/> section shaped like
    /// Confluent.Kafka <c>ConsumerConfig</c>. Fluent configuration runs after translation.
    /// </summary>
    /// <remarks>
    /// This adapter does not reference Confluent.Kafka. Settings without an exact Dekaf
    /// equivalent are rejected instead of being silently ignored.
    /// </remarks>
    /// <param name="configuration">The Confluent <c>ConsumerConfig</c> JSON section.</param>
    /// <param name="configure">Optional additional consumer configuration.</param>
    /// <param name="configureDeadLetterQueue">Optional dead letter queue configuration for hosted consumer services.</param>
    [RequiresDynamicCode(ConfigurationBindingRequiresDynamicCode)]
    [RequiresUnreferencedCode(ConfigurationBindingRequiresUnreferencedCode)]
    public DekafBuilder AddConsumerFromConfluentConfig<TKey, TValue>(
        IConfiguration configuration,
        Action<ConsumerBuilder<TKey, TValue>>? configure = null,
        Action<DeadLetterQueueBuilder>? configureDeadLetterQueue = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        return AddConsumer<TKey, TValue>(
            consumer =>
            {
                ConfluentConfigurationBinding.ApplyConsumer(configuration, consumer);
                configure?.Invoke(consumer);
            },
            configureDeadLetterQueue);
    }

    /// <summary>
    /// Adds a keyed consumer configured from an <see cref="IConfiguration"/> section shaped like
    /// Confluent.Kafka <c>ConsumerConfig</c>. Fluent configuration runs after translation.
    /// </summary>
    /// <param name="serviceKey">Key used to resolve the consumer through keyed DI.</param>
    /// <param name="configuration">The Confluent <c>ConsumerConfig</c> JSON section.</param>
    /// <param name="configure">Optional additional consumer configuration.</param>
    /// <param name="configureDeadLetterQueue">Optional dead letter queue configuration for hosted consumer services.</param>
    [RequiresDynamicCode(ConfigurationBindingRequiresDynamicCode)]
    [RequiresUnreferencedCode(ConfigurationBindingRequiresUnreferencedCode)]
    public DekafBuilder AddConsumerFromConfluentConfig<TKey, TValue>(
        object serviceKey,
        IConfiguration configuration,
        Action<ConsumerBuilder<TKey, TValue>>? configure = null,
        Action<DeadLetterQueueBuilder>? configureDeadLetterQueue = null)
    {
        ArgumentNullException.ThrowIfNull(serviceKey);
        ArgumentNullException.ThrowIfNull(configuration);

        return AddConsumer<TKey, TValue>(
            serviceKey,
            consumer =>
            {
                ConfluentConfigurationBinding.ApplyConsumer(configuration, consumer);
                configure?.Invoke(consumer);
            },
            configureDeadLetterQueue);
    }

    internal DekafBuilder AddProviderConfiguredConsumer<TKey, TValue>(
        object? serviceKey,
        bool isKeyed,
        Action<IServiceProvider, ConsumerBuilder<TKey, TValue>> configure,
        Action<DeadLetterQueueBuilder>? configureDeadLetterQueue)
    {
        object stateKey = new object();
        List<Func<IServiceProvider, Type, Type, object?>> globalFactories = _globalConsumerInterceptorFactories;
        _services.AddKeyedSingleton<ProviderConfiguredConsumerState<TKey, TValue>>(
            stateKey,
            (_, _) => new ProviderConfiguredConsumerState<TKey, TValue>(
                serviceKey,
                isKeyed,
                configure,
                configureDeadLetterQueue,
                globalFactories));

        if (isKeyed)
        {
            _services.Add(new ConsumerDescriptor<TKey, TValue>(serviceKey!, BuildConsumer, GetConfiguration));
            _services.AddSingleton<IInitializableKafkaClient>(serviceProvider =>
                serviceProvider.GetRequiredKeyedService<IKafkaConsumer<TKey, TValue>>(serviceKey!));
        }
        else
        {
            _services.Add(new ConsumerDescriptor<TKey, TValue>(BuildConsumer, GetConfiguration));
            _services.AddSingleton<IInitializableKafkaClient>(serviceProvider =>
                serviceProvider.GetRequiredService<IKafkaConsumer<TKey, TValue>>());
        }

        if (configureDeadLetterQueue is not null)
        {
            _services.AddKeyedSingleton<DeadLetterOptions>(
                DekafConsumerRegistrationKeys.DeadLetterOptionsKey<TKey, TValue>(serviceKey),
                (serviceProvider, _) => serviceProvider
                    .GetRequiredKeyedService<ProviderConfiguredConsumerState<TKey, TValue>>(stateKey)
                    .BuildDeadLetterOptions(serviceProvider));
        }

        return this;

        IKafkaConsumer<TKey, TValue> BuildConsumer(IServiceProvider serviceProvider)
        {
            return serviceProvider
                .GetRequiredKeyedService<ProviderConfiguredConsumerState<TKey, TValue>>(stateKey)
                .BuildConsumer(serviceProvider);
        }

        ConsumerRegistrationConfiguration GetConfiguration(IServiceProvider serviceProvider)
        {
            return serviceProvider
                .GetRequiredKeyedService<ProviderConfiguredConsumerState<TKey, TValue>>(stateKey)
                .ConfigureBuilder(serviceProvider)
                .GetRegistrationConfiguration();
        }
    }

    private DekafBuilder AddConsumerCore<TKey, TValue>(
        object? serviceKey,
        bool isKeyed,
        Action<ConsumerBuilder<TKey, TValue>> configure,
        Action<DeadLetterQueueBuilder>? configureDeadLetterQueue)
    {
        var builder = new ConsumerBuilder<TKey, TValue>();
        configure(builder);

        List<Func<IServiceProvider, Type, Type, object?>> globalFactories = _globalConsumerInterceptorFactories;

        if (isKeyed)
        {
            _services.Add(new ConsumerDescriptor<TKey, TValue>(
                serviceKey!,
                sp => BuildConsumer(sp, builder, globalFactories),
                _ => builder.GetRegistrationConfiguration()));

            // Register as IInitializableKafkaClient (resolves the same keyed singleton instance).
            _services.AddSingleton<IInitializableKafkaClient>(sp =>
                sp.GetRequiredKeyedService<IKafkaConsumer<TKey, TValue>>(serviceKey!));
        }
        else
        {
            _services.Add(new ConsumerDescriptor<TKey, TValue>(
                sp => BuildConsumer(sp, builder, globalFactories),
                _ => builder.GetRegistrationConfiguration()));

            // Register as IInitializableKafkaClient (resolves the same singleton instance).
            _services.AddSingleton<IInitializableKafkaClient>(sp =>
                sp.GetRequiredService<IKafkaConsumer<TKey, TValue>>());
        }

        if (configureDeadLetterQueue is not null)
        {
            var dlqBuilder = new DeadLetterQueueBuilder();
            configureDeadLetterQueue(dlqBuilder);

            string? bootstrapServers = builder.BootstrapServersString;
            if (bootstrapServers is not null)
            {
                dlqBuilder.WithDefaultBootstrapServers(bootstrapServers);
            }

            DeadLetterOptions dlqOptions = dlqBuilder.Build();

            // Keyed-only registration ties the options to this specific consumer registration.
            // AddConsumerService resolves this key and passes the options to the service's
            // constructor; a deliberately-absent unkeyed registration means one consumer's DLQ
            // config can never leak into another service via plain DeadLetterOptions injection.
            // Hosted services registered manually with AddHostedService should resolve via
            // [FromKeyedServices(typeof(IKafkaConsumer<TKey, TValue>))] (or the service key).
            _services.AddKeyedSingleton(
                DekafConsumerRegistrationKeys.DeadLetterOptionsKey<TKey, TValue>(serviceKey), dlqOptions);
        }

        return this;
    }

    /// <summary>
    /// Adds a consumer configured from an <see cref="IConfiguration"/> section.
    /// Fluent configuration runs after binding, so it can override config values and add services such as deserializers.
    /// </summary>
    /// <param name="configuration">Configuration section using <see cref="ConsumerOptions"/> property names.</param>
    /// <param name="configure">Optional additional consumer configuration.</param>
    /// <param name="configureDeadLetterQueue">Optional dead letter queue configuration for hosted consumer services.</param>
    [RequiresDynamicCode(ConfigurationBindingRequiresDynamicCode)]
    [RequiresUnreferencedCode(ConfigurationBindingRequiresUnreferencedCode)]
    public DekafBuilder AddConsumer<TKey, TValue>(
        IConfiguration configuration,
        Action<ConsumerBuilder<TKey, TValue>>? configure = null,
        Action<DeadLetterQueueBuilder>? configureDeadLetterQueue = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        return AddConsumer<TKey, TValue>(
            consumer =>
            {
                DekafConfigurationBinding.ApplyConsumer(configuration, consumer);
                configure?.Invoke(consumer);
            },
            configureDeadLetterQueue);
    }

    /// <summary>
    /// Adds a keyed consumer configured from an <see cref="IConfiguration"/> section.
    /// Fluent configuration runs after binding, so it can override config values and add services such as deserializers.
    /// </summary>
    /// <param name="serviceKey">Key used to resolve the consumer through keyed DI.</param>
    /// <param name="configuration">Configuration section using <see cref="ConsumerOptions"/> property names.</param>
    /// <param name="configure">Optional additional consumer configuration.</param>
    /// <param name="configureDeadLetterQueue">Optional dead letter queue configuration for hosted consumer services.</param>
    [RequiresDynamicCode(ConfigurationBindingRequiresDynamicCode)]
    [RequiresUnreferencedCode(ConfigurationBindingRequiresUnreferencedCode)]
    public DekafBuilder AddConsumer<TKey, TValue>(
        object serviceKey,
        IConfiguration configuration,
        Action<ConsumerBuilder<TKey, TValue>>? configure = null,
        Action<DeadLetterQueueBuilder>? configureDeadLetterQueue = null)
    {
        ArgumentNullException.ThrowIfNull(serviceKey);
        ArgumentNullException.ThrowIfNull(configuration);

        return AddConsumer<TKey, TValue>(
            serviceKey,
            consumer =>
            {
                DekafConfigurationBinding.ApplyConsumer(configuration, consumer);
                configure?.Invoke(consumer);
            },
            configureDeadLetterQueue);
    }

    /// <summary>
    /// Adds an admin client to the service collection.
    /// </summary>
    public DekafBuilder AddAdminClient(Action<AdminClientServiceBuilder> configure)
    {
        var builder = new AdminClientServiceBuilder();
        configure(builder);

        _services.AddSingleton<IAdminClient>(sp =>
        {
            ILoggerFactory? loggerFactory = sp.GetService<Microsoft.Extensions.Logging.ILoggerFactory>();
            return builder.Build(loggerFactory);
        });

        return this;
    }

    /// <summary>
    /// Adds a keyed admin client to the service collection.
    /// </summary>
    /// <param name="serviceKey">Key used to resolve the admin client through keyed DI.</param>
    /// <param name="configure">Configures the admin client.</param>
    public DekafBuilder AddAdminClient(object serviceKey, Action<AdminClientServiceBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(serviceKey);
        ArgumentNullException.ThrowIfNull(configure);

        return AddProviderConfiguredAdminClient((_, admin) => configure(admin), serviceKey);
    }

    internal DekafBuilder AddProviderConfiguredAdminClient(
        Action<IServiceProvider, AdminClientServiceBuilder> configure,
        object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(configure);

        IAdminClient Create(IServiceProvider serviceProvider)
        {
            var builder = new AdminClientServiceBuilder();
            configure(serviceProvider, builder);
            ILoggerFactory? loggerFactory = serviceProvider.GetService<ILoggerFactory>();
            return builder.Build(loggerFactory);
        }

        if (serviceKey is null)
        {
            _services.AddSingleton<IAdminClient>(Create);
        }
        else
        {
            _services.AddKeyedSingleton<IAdminClient>(serviceKey, (serviceProvider, _) => Create(serviceProvider));
        }

        return this;
    }

    /// <summary>
    /// Adds an admin client configured from typed options.
    /// </summary>
    /// <param name="options">Admin client options to apply.</param>
    /// <param name="configure">Optional additional admin client configuration.</param>
    public DekafBuilder AddAdminClient(
        AdminClientOptions options,
        Action<AdminClientServiceBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        return AddAdminClient(admin =>
        {
            admin.ApplyOptions(options);
            configure?.Invoke(admin);
        });
    }

    /// <summary>
    /// Adds a keyed admin client configured from typed options.
    /// </summary>
    /// <param name="serviceKey">Key used to resolve the admin client through keyed DI.</param>
    /// <param name="options">Admin client options to apply.</param>
    /// <param name="configure">Optional additional admin client configuration.</param>
    public DekafBuilder AddAdminClient(
        object serviceKey,
        AdminClientOptions options,
        Action<AdminClientServiceBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        return AddAdminClient(serviceKey, admin =>
        {
            admin.ApplyOptions(options);
            configure?.Invoke(admin);
        });
    }

    /// <summary>
    /// Adds an admin client configured from an <see cref="IConfiguration"/> section.
    /// Fluent configuration runs after binding, so it can override config values.
    /// </summary>
    /// <param name="configuration">Configuration section using <see cref="AdminClientOptions"/> property names.</param>
    /// <param name="configure">Optional additional admin client configuration.</param>
    [RequiresDynamicCode(ConfigurationBindingRequiresDynamicCode)]
    [RequiresUnreferencedCode(ConfigurationBindingRequiresUnreferencedCode)]
    public DekafBuilder AddAdminClient(
        IConfiguration configuration,
        Action<AdminClientServiceBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        return AddAdminClient(admin =>
        {
            admin.ApplyConfiguration(configuration);
            configure?.Invoke(admin);
        });
    }

    /// <summary>
    /// Adds a keyed admin client configured from an <see cref="IConfiguration"/> section.
    /// Fluent configuration runs after binding, so it can override config values.
    /// </summary>
    /// <param name="serviceKey">Key used to resolve the admin client through keyed DI.</param>
    /// <param name="configuration">Configuration section using <see cref="AdminClientOptions"/> property names.</param>
    /// <param name="configure">Optional additional admin client configuration.</param>
    [RequiresDynamicCode(ConfigurationBindingRequiresDynamicCode)]
    [RequiresUnreferencedCode(ConfigurationBindingRequiresUnreferencedCode)]
    public DekafBuilder AddAdminClient(
        object serviceKey,
        IConfiguration configuration,
        Action<AdminClientServiceBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        return AddAdminClient(serviceKey, admin =>
        {
            admin.ApplyConfiguration(configuration);
            configure?.Invoke(admin);
        });
    }

    private static IKafkaProducer<TKey, TValue> BuildProducer<TKey, TValue>(
        IServiceProvider serviceProvider,
        ProducerBuilder<TKey, TValue> builder,
        IReadOnlyList<Func<IServiceProvider, Type, Type, object?>> globalFactories)
    {
        ILoggerFactory? loggerFactory = serviceProvider.GetService<ILoggerFactory>();

        List<IProducerInterceptor<TKey, TValue>>? globalInterceptors = null;
        if (globalFactories.Count > 0)
        {
            globalInterceptors = new List<IProducerInterceptor<TKey, TValue>>(globalFactories.Count);
            foreach (Func<IServiceProvider, Type, Type, object?> factory in globalFactories)
            {
                object? interceptor = factory(serviceProvider, typeof(TKey), typeof(TValue));
                if (interceptor is null)
                {
                    continue;
                }

                if (interceptor is not IProducerInterceptor<TKey, TValue> typedInterceptor)
                {
                    throw new InvalidOperationException(
                        $"Global producer interceptor '{interceptor.GetType().FullName}' does not implement IProducerInterceptor<{typeof(TKey).Name}, {typeof(TValue).Name}>.");
                }

                globalInterceptors.Add(typedInterceptor);
            }
        }

        return builder.BuildForServiceProvider(loggerFactory, globalInterceptors);
    }

    private static IKafkaConsumer<TKey, TValue> BuildConsumer<TKey, TValue>(
        IServiceProvider serviceProvider,
        ConsumerBuilder<TKey, TValue> builder,
        IReadOnlyList<Func<IServiceProvider, Type, Type, object?>> globalFactories)
    {
        ILoggerFactory? loggerFactory = serviceProvider.GetService<ILoggerFactory>();

        List<IConsumerInterceptor<TKey, TValue>>? globalInterceptors = null;
        if (globalFactories.Count > 0)
        {
            globalInterceptors = new List<IConsumerInterceptor<TKey, TValue>>(globalFactories.Count);
            foreach (Func<IServiceProvider, Type, Type, object?> factory in globalFactories)
            {
                object? interceptor = factory(serviceProvider, typeof(TKey), typeof(TValue));
                if (interceptor is null)
                {
                    continue;
                }

                if (interceptor is not IConsumerInterceptor<TKey, TValue> typedInterceptor)
                {
                    throw new InvalidOperationException(
                        $"Global consumer interceptor '{interceptor.GetType().FullName}' does not implement IConsumerInterceptor<{typeof(TKey).Name}, {typeof(TValue).Name}>.");
                }

                globalInterceptors.Add(typedInterceptor);
            }
        }

        return builder.BuildForServiceProvider(loggerFactory, globalInterceptors);
    }

    /// <summary>Lets an in-memory replacement read the configuration of the consumer it replaces.</summary>
    private sealed class ConsumerDescriptor<TKey, TValue> : ServiceDescriptor, IConsumerConfigurationRegistration
    {
        private readonly Func<IServiceProvider, ConsumerRegistrationConfiguration> _getConfiguration;

        public ConsumerDescriptor(
            Func<IServiceProvider, IKafkaConsumer<TKey, TValue>> build,
            Func<IServiceProvider, ConsumerRegistrationConfiguration> getConfiguration)
            : base(typeof(IKafkaConsumer<TKey, TValue>), build, ServiceLifetime.Singleton)
        {
            _getConfiguration = getConfiguration;
        }

        public ConsumerDescriptor(
            object serviceKey,
            Func<IServiceProvider, IKafkaConsumer<TKey, TValue>> build,
            Func<IServiceProvider, ConsumerRegistrationConfiguration> getConfiguration)
            : base(typeof(IKafkaConsumer<TKey, TValue>), serviceKey, (provider, _) => build(provider), ServiceLifetime.Singleton)
        {
            _getConfiguration = getConfiguration;
        }

        public ConsumerRegistrationConfiguration GetConfiguration(IServiceProvider provider)
        {
            return _getConfiguration(provider);
        }
    }

    private sealed class ProviderConfiguredConsumerState<TKey, TValue>(
        object? serviceKey,
        bool isKeyed,
        Action<IServiceProvider, ConsumerBuilder<TKey, TValue>> configure,
        Action<DeadLetterQueueBuilder>? configureDeadLetterQueue,
        IReadOnlyList<Func<IServiceProvider, Type, Type, object?>> globalFactories)
    {
        private ConsumerBuilder<TKey, TValue>? _builder;

        internal IKafkaConsumer<TKey, TValue> BuildConsumer(IServiceProvider serviceProvider)
        {
            var builder = new ConsumerBuilder<TKey, TValue>();
            configure(serviceProvider, builder);
            IKafkaConsumer<TKey, TValue> consumer = DekafBuilder.BuildConsumer(serviceProvider, builder, globalFactories);
            Volatile.Write(ref _builder, builder);
            return consumer;
        }

        /// <summary>Configures the builder without building a network client, for an in-memory replacement.</summary>
        internal ConsumerBuilder<TKey, TValue> ConfigureBuilder(IServiceProvider serviceProvider)
        {
            var builder = new ConsumerBuilder<TKey, TValue>();
            configure(serviceProvider, builder);
            Volatile.Write(ref _builder, builder);
            return builder;
        }

        internal DeadLetterOptions BuildDeadLetterOptions(IServiceProvider serviceProvider)
        {
            _ = isKeyed
                ? serviceProvider.GetRequiredKeyedService<IKafkaConsumer<TKey, TValue>>(serviceKey!)
                : serviceProvider.GetRequiredService<IKafkaConsumer<TKey, TValue>>();

            // An in-memory replacement that uses registered options does not configure the builder.
            ConsumerBuilder<TKey, TValue> consumerBuilder = Volatile.Read(ref _builder) ??
                ConfigureBuilder(serviceProvider);
            var deadLetterQueueBuilder = new DeadLetterQueueBuilder();
            configureDeadLetterQueue!(deadLetterQueueBuilder);

            if (consumerBuilder.BootstrapServersString is { } bootstrapServers)
            {
                deadLetterQueueBuilder.WithDefaultBootstrapServers(bootstrapServers);
            }

            return deadLetterQueueBuilder.Build();
        }
    }
}

/// <summary>
/// Builder for configuring an admin client service.
/// </summary>
public sealed class AdminClientServiceBuilder
{
    private readonly AdminClientBuilder _builder = new();

    public AdminClientServiceBuilder WithBootstrapServers(string servers)
    {
        _builder.WithBootstrapServers(servers);
        return this;
    }

    /// <summary>
    /// Configures KRaft controller bootstrap endpoints for direct controller administration (KIP-919).
    /// This setting is mutually exclusive with <see cref="WithBootstrapServers(string)"/>.
    /// </summary>
    public AdminClientServiceBuilder WithBootstrapControllers(string controllers)
    {
        _builder.WithBootstrapControllers(controllers);
        return this;
    }

    public AdminClientServiceBuilder WithClientId(string clientId)
    {
        _builder.WithClientId(clientId);
        return this;
    }

    public AdminClientServiceBuilder UseTls()
    {
        _builder.UseTls();
        return this;
    }

    public AdminClientServiceBuilder WithClientDnsLookup(ClientDnsLookup lookup)
    {
        _builder.WithClientDnsLookup(lookup);
        return this;
    }

    /// <summary>
    /// Routes every broker connection through <paramref name="proxy"/>, replacing a proxy bound
    /// from configuration or typed options. See <see cref="ProxyConfig"/>.
    /// </summary>
    public AdminClientServiceBuilder WithProxy(ProxyConfig proxy)
    {
        _builder.WithProxy(proxy);
        return this;
    }

    /// <summary>
    /// Sets the maximum age of metadata before it is refreshed, replacing a value bound from
    /// configuration or typed options. See <see cref="AdminClientBuilder.WithMetadataMaxAge"/>.
    /// </summary>
    public AdminClientServiceBuilder WithMetadataMaxAge(TimeSpan interval)
    {
        _builder.WithMetadataMaxAge(interval);
        return this;
    }

    public AdminClientServiceBuilder WithBootstrapResolveTimeout(TimeSpan timeout)
    {
        _builder.WithBootstrapResolveTimeout(timeout);
        return this;
    }

    public AdminClientServiceBuilder RegisterMetricForSubscription(ApplicationTelemetryMetric metric)
    {
        _builder.RegisterMetricForSubscription(metric);
        return this;
    }

    public AdminClientServiceBuilder UnregisterMetricFromSubscription(string name)
    {
        _builder.UnregisterMetricFromSubscription(name);
        return this;
    }

    [RequiresDynamicCode(DekafConfigurationBinding.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(DekafConfigurationBinding.RequiresUnreferencedCodeMessage)]
    internal AdminClientServiceBuilder ApplyConfiguration(IConfiguration configuration)
    {
        DekafConfigurationBinding.ApplyAdmin(configuration, _builder);
        return this;
    }

    internal AdminClientServiceBuilder ApplyOptions(AdminClientOptions options)
    {
        DekafOptionsBinding.ApplyAdmin(options, _builder);
        return this;
    }

    internal IAdminClient Build(Microsoft.Extensions.Logging.ILoggerFactory? loggerFactory)
    {
        if (loggerFactory is not null)
        {
            _builder.WithLoggerFactory(loggerFactory);
        }

        return _builder.Build();
    }
}

internal static partial class DekafOptionsBinding
{
    private delegate TBuilder SaslOptionsApplier<TBuilder>(
        SaslMechanism mechanism,
        string? username,
        string? password,
        GssapiConfig? gssapiConfig,
        OAuthBearerConfig? oauthConfig,
        AwsMskIamConfig? awsMskIamConfig,
        bool saslScramTokenAuth,
        Func<CancellationToken, ValueTask<SaslCredentials>>? credentialProvider);

    public static void ApplyProducer<TKey, TValue>(
        ProducerOptions options,
        ProducerBuilder<TKey, TValue> builder)
    {
        builder.WithBootstrapServers(options.BootstrapServers.ToArray());
        if (options.ClientId is not null)
        {
            builder.WithClientId(options.ClientId);
        }

        builder.WithAcks(options.Acks);
        builder.WithLinger(TimeSpan.FromMilliseconds(options.LingerMs));
        builder.WithBatchSize(options.BatchSize);
        if (options.MaxRecordsPerBatch > 0)
        {
            builder.WithMaxRecordsPerBatch(options.MaxRecordsPerBatch);
        }

        if (options.IsBufferMemoryConfigured)
        {
            builder.WithBufferMemory(options.BufferMemory);
        }

        if (options.MaxBufferedRecords > 0)
        {
            builder.WithMaxBufferedRecords(options.MaxBufferedRecords);
        }

        builder.WithBufferMemoryAllocationStrategy(options.BufferMemoryAllocationStrategy);
        if (options.EnableIdempotence || options.IsMaxInFlightRequestsPerConnectionConfigured)
        {
            builder.WithMaxInFlightRequestsPerConnection(options.MaxInFlightRequestsPerConnection);
        }

        builder.WithRetries(options.Retries);
        builder.WithRetryBackoff(TimeSpan.FromMilliseconds(options.RetryBackoffMs));
        builder.WithRetryBackoffMax(TimeSpan.FromMilliseconds(options.RetryBackoffMaxMs));
        builder.WithMaxBlock(TimeSpan.FromMilliseconds(options.MaxBlockMs));
        if (options.TopicMetadataPropagationTimeoutMs is { } topicMetadataPropagationTimeoutMs)
        {
            builder.WithTopicMetadataPropagationTimeout(TimeSpan.FromMilliseconds(topicMetadataPropagationTimeoutMs));
        }

        builder.WithDeliveryLatencyTarget(TimeSpan.FromMilliseconds(options.DeliveryLatencyTargetMs));

        if (options.IsDeliveryTimeoutMsConfigured)
        {
            builder.WithDeliveryTimeout(TimeSpan.FromMilliseconds(options.DeliveryTimeoutMs));
        }

        if (options.IsRequestTimeoutMsConfigured)
        {
            builder.WithRequestTimeout(TimeSpan.FromMilliseconds(options.RequestTimeoutMs));
        }

        if (options.ResponseTimeoutMs is { } responseTimeoutMs)
        {
            builder.WithResponseTimeout(TimeSpan.FromMilliseconds(responseTimeoutMs));
        }

        if (options.IsReconnectBackoffMsConfigured)
        {
            builder.WithReconnectBackoff(TimeSpan.FromMilliseconds(options.ReconnectBackoffMs));
        }

        if (options.IsReconnectBackoffMaxMsConfigured)
        {
            builder.WithReconnectBackoffMax(TimeSpan.FromMilliseconds(options.ReconnectBackoffMaxMs));
        }

        builder.WithConnectionsMaxIdle(TimeSpan.FromMilliseconds(options.ConnectionsMaxIdleMs));
        ApplySocketConnectionOptions(
            options.ConnectionTimeout,
            options.EnableTcpKeepAlive,
            options.TcpKeepAliveTime,
            options.TcpKeepAliveInterval,
            options.TcpKeepAliveRetryCount,
            builder.WithConnectionTimeout,
            enabled => builder.WithTcpKeepAlive(enabled),
            (time, interval, retryCount) => builder.WithTcpKeepAlive(time, interval, retryCount));
        if (options.IsConnectionTimeoutMaxConfigured)
        {
            builder.WithConnectionTimeoutMax(options.ConnectionTimeoutMax);
        }

        builder.WithIdempotence(options.EnableIdempotence);
        builder.WithConnectionsPerBroker(options.ConnectionsPerBroker);
        if (options.TransactionalId is not null)
        {
            builder.WithTransactionalId(options.TransactionalId);
        }

        builder.WithTwoPhaseCommit(options.EnableTwoPhaseCommit);
        builder.WithInlineTransactionCompletions(options.InlineTransactionCompletions);
        builder.WithTransactionTimeout(TimeSpan.FromMilliseconds(options.TransactionTimeoutMs));
        builder.WithCloseTimeout(TimeSpan.FromMilliseconds(options.CloseTimeoutMs));
        builder.WithMaxRequestSize(options.MaxRequestSize);
        builder.UseCompression(options.CompressionType);
        if (options.CompressionLevel is { } compressionLevel)
        {
            builder.WithCompressionLevel(compressionLevel);
        }

        if (options.CustomPartitioner is not null)
        {
            builder.WithCustomPartitioner(options.CustomPartitioner);
        }
        else
        {
            builder.WithPartitioner(options.Partitioner);
        }

        builder.WithPartitionerIgnoreKeys(options.IgnorePartitionerKeys);
        builder.WithAdaptivePartitioning(options.EnableAdaptivePartitioning);
        builder.WithPartitionerAvailabilityTimeout(TimeSpan.FromMilliseconds(options.PartitionerAvailabilityTimeoutMs));

        if (options.ClientRack is not null)
        {
            builder.WithClientRack(options.ClientRack);
        }

        builder.WithRackAwarePartitioning(options.EnableRackAwarePartitioning);
        ApplyTls(options.UseTls, options.TlsConfig, () => builder.UseTls(), tlsConfig => builder.UseTls(tlsConfig));
        ApplyRemoteCertificateValidationCallback(
            options.RemoteCertificateValidationCallback,
            builder.WithRemoteCertificateValidationCallback);
        ApplySasl(
            options.SaslMechanism,
            options.SaslUsername,
            options.SaslPassword,
            options.SaslScramTokenAuth,
            options.GssapiConfig,
            options.OAuthBearerConfig,
            options.OAuthBearerTokenProvider,
            options.AwsMskIamConfig,
            options.SaslCredentialProvider,
            builder.WithSaslOptions,
            builder.WithOAuthBearer);
        builder.WithSaslScramMaxIterations(options.SaslScramMaxIterations);
        builder.WithSocketSendBufferBytes(options.SocketSendBufferBytes);
        builder.WithSocketReceiveBufferBytes(options.SocketReceiveBufferBytes);
        builder.WithValueTaskSourcePoolSize(options.ValueTaskSourcePoolSize);
        builder.WithArenaCapacity(options.ArenaCapacity);
        builder.WithInitialBatchRecordCapacity(options.InitialBatchRecordCapacity);
        builder.WithMetadataMaxIdle(TimeSpan.FromMilliseconds(options.MetadataMaxIdleMs));
        builder.WithMetadataMaxAge(ConnectionOptionValidation.MetadataMaxAgeFromMilliseconds(
            options.MetadataMaxAgeMs,
            nameof(options.MetadataMaxAgeMs)));
        builder.WithMetadataRecoveryStrategy(options.MetadataRecoveryStrategy);
        builder.WithMetadataClusterCheck(options.MetadataClusterCheckEnabled);
        builder.WithAllowAutoCreateTopics(options.AllowAutoCreateTopics);
        builder.WithMetadataRecoveryRebootstrapTrigger(TimeSpan.FromMilliseconds(options.MetadataRecoveryRebootstrapTriggerMs));
        builder.WithClientDnsLookup(options.ClientDnsLookup);

        if (options.Proxy is not null)
        {
            builder.WithProxy(options.Proxy);
        }

        builder.WithBootstrapResolveTimeout(TimeSpan.FromMilliseconds(options.BootstrapResolveTimeoutMs));
        if (!options.EnableAdaptiveConnections)
        {
            builder.WithoutAdaptiveConnections();
        }
        else if (options.IsMaxConnectionsPerBrokerConfigured)
        {
            builder.WithAdaptiveConnections(options.MaxConnectionsPerBroker);
        }

        if (options.RetryPolicy is not null)
        {
            builder.WithRetryPolicy(options.RetryPolicy);
        }

        builder.WithMetricsPush(options.EnableMetricsPush);

        foreach (ApplicationTelemetryMetric metric in options.ApplicationMetrics)
        {
            builder.RegisterMetricForSubscription(metric);
        }
        // Internal snapshots can carry interceptors when rebinding options produced by a builder.
        AddProducerInterceptors(options.Interceptors, builder);
    }

    public static void ApplyConsumer<TKey, TValue>(
        ConsumerOptions options,
        ConsumerBuilder<TKey, TValue> builder)
    {
        builder.WithBootstrapServers(options.BootstrapServers.ToArray());
        if (options.ClientId is not null)
        {
            builder.WithClientId(options.ClientId);
        }

        if (options.GroupId is not null)
        {
            builder.WithGroupId(options.GroupId);
        }

        if (options.GroupInstanceId is not null)
        {
            builder.WithGroupInstanceId(options.GroupInstanceId);
        }

        if (options.GroupRemoteAssignor is not null)
        {
            builder.WithGroupRemoteAssignor(options.GroupRemoteAssignor);
        }

        if (options.ClientRack is not null)
        {
            builder.WithClientRack(options.ClientRack);
        }

        if (options.CommitObserver is not null)
        {
            builder.WithCommitObserver(options.CommitObserver);
        }

        builder.WithOffsetCommitMode(options.OffsetCommitMode);
        builder.WithAutoCommitInterval(TimeSpan.FromMilliseconds(options.AutoCommitIntervalMs));
        builder.WithAutoOffsetStore(options.EnableAutoOffsetStore);
        builder.WithOffsetStoreTiming(options.OffsetStoreTiming);
        if (options.AutoOffsetReset == AutoOffsetReset.ByDuration)
        {
            TimeSpan duration = options.AutoOffsetResetDuration
                ?? throw new InvalidOperationException(
                    $"{nameof(ConsumerOptions.AutoOffsetResetDuration)} is required when " +
                    $"{nameof(ConsumerOptions.AutoOffsetReset)} is {nameof(AutoOffsetReset.ByDuration)}.");
            builder.WithAutoOffsetResetByDuration(duration);
        }
        else
        {
            builder.WithAutoOffsetReset(options.AutoOffsetReset);
        }

        if (options.AutoOffsetResetNewPartitions == AutoOffsetReset.ByDuration)
        {
            TimeSpan duration = options.AutoOffsetResetNewPartitionsDuration
                ?? throw new InvalidOperationException(
                    $"{nameof(ConsumerOptions.AutoOffsetResetNewPartitionsDuration)} is required when " +
                    $"{nameof(ConsumerOptions.AutoOffsetResetNewPartitions)} is {nameof(AutoOffsetReset.ByDuration)}.");
            builder.WithAutoOffsetResetNewPartitionsByDuration(duration);
        }
        else if (options.AutoOffsetResetNewPartitions is { } newPartitionPolicy)
        {
            builder.WithAutoOffsetResetNewPartitions(newPartitionPolicy);
        }

        builder.WithFetchMinBytes(options.FetchMinBytes);
        builder.WithFetchMaxBytes(options.FetchMaxBytes);

        if (options.IsFetchBufferMemoryConfigured)
        {
            builder.WithFetchBufferMemory(options.FetchBufferMemoryBytes);
        }

        builder.WithMaxPartitionFetchBytes(options.MaxPartitionFetchBytes);
        builder.WithMaxDecompressedBatchBytes(options.MaxDecompressedBatchBytes);
        builder.WithFetchMaxWait(TimeSpan.FromMilliseconds(options.FetchMaxWaitMs));
        builder.WithFetchSessions(options.EnableFetchSessions);
        builder.WithMaxPollRecords(options.MaxPollRecords);
        builder.WithMaxPollInterval(TimeSpan.FromMilliseconds(options.MaxPollIntervalMs));
        builder.WithSessionTimeout(TimeSpan.FromMilliseconds(options.SessionTimeoutMs));
        builder.WithHeartbeatInterval(TimeSpan.FromMilliseconds(options.HeartbeatIntervalMs));
        builder.WithRebalanceTimeout(TimeSpan.FromMilliseconds(options.RebalanceTimeoutMs));
        builder.WithPartitionStopTimeout(options.PartitionStopTimeout);
        builder.WithRequestTimeout(TimeSpan.FromMilliseconds(options.RequestTimeoutMs));
        builder.WithDefaultApiTimeout(TimeSpan.FromMilliseconds(options.DefaultApiTimeoutMs));
        builder.WithRetryBackoff(TimeSpan.FromMilliseconds(options.RetryBackoffMs));
        builder.WithRetryBackoffMax(TimeSpan.FromMilliseconds(options.RetryBackoffMaxMs));
        if (options.IsReconnectBackoffMsConfigured)
        {
            builder.WithReconnectBackoff(TimeSpan.FromMilliseconds(options.ReconnectBackoffMs));
        }

        if (options.IsReconnectBackoffMaxMsConfigured)
        {
            builder.WithReconnectBackoffMax(TimeSpan.FromMilliseconds(options.ReconnectBackoffMaxMs));
        }

        builder.WithConnectionsMaxIdle(TimeSpan.FromMilliseconds(options.ConnectionsMaxIdleMs));
        ApplySocketConnectionOptions(
            options.ConnectionTimeout,
            options.EnableTcpKeepAlive,
            options.TcpKeepAliveTime,
            options.TcpKeepAliveInterval,
            options.TcpKeepAliveRetryCount,
            builder.WithConnectionTimeout,
            enabled => builder.WithTcpKeepAlive(enabled),
            (time, interval, retryCount) => builder.WithTcpKeepAlive(time, interval, retryCount));
        if (options.IsConnectionTimeoutMaxConfigured)
        {
            builder.WithConnectionTimeoutMax(options.ConnectionTimeoutMax);
        }

        builder.WithCheckCrcs(options.CheckCrcs);
        ApplyTls(options.UseTls, options.TlsConfig, () => builder.UseTls(), tlsConfig => builder.UseTls(tlsConfig));
        ApplyRemoteCertificateValidationCallback(
            options.RemoteCertificateValidationCallback,
            builder.WithRemoteCertificateValidationCallback);
        ApplySasl(
            options.SaslMechanism,
            options.SaslUsername,
            options.SaslPassword,
            options.SaslScramTokenAuth,
            options.GssapiConfig,
            options.OAuthBearerConfig,
            options.OAuthBearerTokenProvider,
            options.AwsMskIamConfig,
            options.SaslCredentialProvider,
            builder.WithSaslOptions,
            builder.WithOAuthBearer);
        builder.WithSaslScramMaxIterations(options.SaslScramMaxIterations);
        if (options.ConsumerAwareRebalanceListener is not null)
        {
            builder.WithRebalanceListener(options.ConsumerAwareRebalanceListener);
        }
        else if (options.RebalanceListener is not null)
        {
            builder.WithRebalanceListener(options.RebalanceListener);
        }

        if (options.RecordFilter is not null)
        {
            builder.WithRecordFilter(options.RecordFilter);
        }

        builder.WithPartitionEof(options.EnablePartitionEof);
        builder.WithSocketSendBufferBytes(options.SocketSendBufferBytes);
        builder.WithSocketReceiveBufferBytes(options.SocketReceiveBufferBytes);
        builder.WithQueuedMinMessages(options.QueuedMinMessages);

        if (options.IsQueuedMaxMessagesKbytesConfigured)
        {
            builder.WithQueuedMaxMessagesKbytes(options.QueuedMaxMessagesKbytes);
        }

        builder.WithIsolationLevel(options.IsolationLevel);
        builder.WithMetadataMaxAge(ConnectionOptionValidation.MetadataMaxAgeFromMilliseconds(
            options.MetadataMaxAgeMs,
            nameof(options.MetadataMaxAgeMs)));
        builder.WithMetadataRecoveryStrategy(options.MetadataRecoveryStrategy);
        builder.WithMetadataClusterCheck(options.MetadataClusterCheckEnabled);
        builder.WithAllowAutoCreateTopics(options.AllowAutoCreateTopics);
        builder.WithMetadataRecoveryRebootstrapTrigger(TimeSpan.FromMilliseconds(options.MetadataRecoveryRebootstrapTriggerMs));
        builder.WithClientDnsLookup(options.ClientDnsLookup);

        if (options.Proxy is not null)
        {
            builder.WithProxy(options.Proxy);
        }

        builder.WithBootstrapResolveTimeout(TimeSpan.FromMilliseconds(options.BootstrapResolveTimeoutMs));
        builder.WithPrefetchPipelineDepth(options.PrefetchPipelineDepth);
        builder.WithConnectionsPerBroker(options.ConnectionsPerBroker);
        if (!options.EnableAdaptiveConnections)
        {
            builder.WithoutAdaptiveConnections();
        }
        else if (options.IsMaxConnectionsPerBrokerConfigured)
        {
            builder.WithAdaptiveConnections(options.MaxConnectionsPerBroker);
        }

        if (options.EnableAdaptiveFetchSizing)
        {
            builder.WithAdaptiveFetchSizing(options.AdaptiveFetchSizingOptions);
        }

        if (options.RetryPolicy is not null)
        {
            builder.WithRetryPolicy(options.RetryPolicy);
        }

        builder.WithMetricsPush(options.EnableMetricsPush);

        foreach (ApplicationTelemetryMetric metric in options.ApplicationMetrics)
        {
            builder.RegisterMetricForSubscription(metric);
        }
        // Internal snapshots can carry interceptors when rebinding options produced by a builder.
        AddConsumerInterceptors(options.Interceptors, builder);
    }

    public static void ApplyAdmin(AdminClientOptions options, AdminClientBuilder builder)
    {
        // Servers and controllers are mutually exclusive; only apply the lists that are set.
        if (options.BootstrapServers.Count > 0 || options.BootstrapControllers.Count == 0)
        {
            builder.WithBootstrapServers(options.BootstrapServers.ToArray());
        }

        if (options.BootstrapControllers.Count > 0)
        {
            builder.WithBootstrapControllers(options.BootstrapControllers.ToArray());
        }

        if (options.ClientId is not null)
        {
            builder.WithClientId(options.ClientId);
        }

        builder.WithRequestTimeout(TimeSpan.FromMilliseconds(options.RequestTimeoutMs));
        builder.WithRetryBackoff(TimeSpan.FromMilliseconds(options.RetryBackoffMs));
        builder.WithRetryBackoffMax(TimeSpan.FromMilliseconds(options.RetryBackoffMaxMs));
        if (options.IsReconnectBackoffMsConfigured)
        {
            builder.WithReconnectBackoff(TimeSpan.FromMilliseconds(options.ReconnectBackoffMs));
        }

        if (options.IsReconnectBackoffMaxMsConfigured)
        {
            builder.WithReconnectBackoffMax(TimeSpan.FromMilliseconds(options.ReconnectBackoffMaxMs));
        }

        builder.WithConnectionsMaxIdle(TimeSpan.FromMilliseconds(options.ConnectionsMaxIdleMs));
        ApplySocketConnectionOptions(
            options.ConnectionTimeout,
            options.EnableTcpKeepAlive,
            options.TcpKeepAliveTime,
            options.TcpKeepAliveInterval,
            options.TcpKeepAliveRetryCount,
            builder.WithConnectionTimeout,
            enabled => builder.WithTcpKeepAlive(enabled),
            (time, interval, retryCount) => builder.WithTcpKeepAlive(time, interval, retryCount));
        if (options.IsConnectionTimeoutMaxConfigured)
        {
            builder.WithConnectionTimeoutMax(options.ConnectionTimeoutMax);
        }

        ApplyTls(options.UseTls, options.TlsConfig, () => builder.UseTls(), tlsConfig => builder.UseTls(tlsConfig));
        ApplyRemoteCertificateValidationCallback(
            options.RemoteCertificateValidationCallback,
            builder.WithRemoteCertificateValidationCallback);
        if (options.OAuthBearerTokenProvider is not null)
        {
            builder.WithOAuthBearer(options.OAuthBearerTokenProvider);
        }
        else if (options.OAuthBearerToken is not null)
        {
            builder.WithOAuthBearer(_ => ValueTask.FromResult(options.OAuthBearerToken));
        }
        else
        {
            builder.WithSaslOptions(
                options.SaslMechanism,
                options.SaslUsername,
                options.SaslPassword,
                options.GssapiConfig,
                options.OAuthBearerConfig,
                options.AwsMskIamConfig,
                options.SaslScramTokenAuth,
                options.SaslCredentialProvider);
        }

        builder.WithSaslScramMaxIterations(options.SaslScramMaxIterations);

        builder.WithMetadataMaxAge(ConnectionOptionValidation.MetadataMaxAgeFromMilliseconds(
            options.MetadataMaxAgeMs,
            nameof(options.MetadataMaxAgeMs)));
        builder.WithMetadataRecoveryStrategy(options.MetadataRecoveryStrategy);
        builder.WithMetadataClusterCheck(options.MetadataClusterCheckEnabled);
        builder.WithMetadataRecoveryRebootstrapTrigger(TimeSpan.FromMilliseconds(options.MetadataRecoveryRebootstrapTriggerMs));
        builder.WithClientDnsLookup(options.ClientDnsLookup);

        if (options.Proxy is not null)
        {
            builder.WithProxy(options.Proxy);
        }

        builder.WithBootstrapResolveTimeout(TimeSpan.FromMilliseconds(options.BootstrapResolveTimeoutMs));
        builder.WithMetricsPush(options.EnableMetricsPush);
        foreach (ApplicationTelemetryMetric metric in options.ApplicationMetrics)
        {
            builder.RegisterMetricForSubscription(metric);
        }
    }

    private static void ApplyTls<TBuilder>(
        bool useTls,
        TlsConfig? tlsConfig,
        Func<TBuilder> useTlsBuilder,
        Func<TlsConfig, TBuilder> useTlsConfigBuilder)
    {
        if (tlsConfig is not null)
        {
            useTlsConfigBuilder(tlsConfig);
            return;
        }

        if (useTls)
        {
            useTlsBuilder();
        }
    }

    private static void ApplySocketConnectionOptions<TBuilder>(
        TimeSpan connectionTimeout,
        bool enableTcpKeepAlive,
        TimeSpan tcpKeepAliveTime,
        TimeSpan tcpKeepAliveInterval,
        int tcpKeepAliveRetryCount,
        Func<TimeSpan, TBuilder> withConnectionTimeout,
        Func<bool, TBuilder> withTcpKeepAliveEnabled,
        Func<TimeSpan, TimeSpan, int, TBuilder> withTcpKeepAlive)
    {
        withConnectionTimeout(connectionTimeout);

        if (enableTcpKeepAlive)
        {
            withTcpKeepAlive(tcpKeepAliveTime, tcpKeepAliveInterval, tcpKeepAliveRetryCount);
        }
        else
        {
            withTcpKeepAliveEnabled(false);
        }
    }

    private static void ApplyRemoteCertificateValidationCallback<TBuilder>(
        RemoteCertificateValidationCallback? remoteCertificateValidationCallback,
        Func<RemoteCertificateValidationCallback, TBuilder> withRemoteCertificateValidationCallback)
    {
        if (remoteCertificateValidationCallback is not null)
        {
            withRemoteCertificateValidationCallback(remoteCertificateValidationCallback);
        }
    }

    private static void ApplySasl<TBuilder>(
        SaslMechanism mechanism,
        string? username,
        string? password,
        bool saslScramTokenAuth,
        GssapiConfig? gssapiConfig,
        OAuthBearerConfig? oauthConfig,
        Func<CancellationToken, ValueTask<OAuthBearerToken>>? oauthTokenProvider,
        AwsMskIamConfig? awsMskIamConfig,
        Func<CancellationToken, ValueTask<SaslCredentials>>? credentialProvider,
        SaslOptionsApplier<TBuilder> withSaslOptions,
        Func<Func<CancellationToken, ValueTask<OAuthBearerToken>>, TBuilder> withOAuthBearer)
    {
        if (oauthTokenProvider is not null)
        {
            withOAuthBearer(oauthTokenProvider);
            return;
        }

        withSaslOptions(
            mechanism,
            username,
            password,
            gssapiConfig,
            oauthConfig,
            awsMskIamConfig,
            saslScramTokenAuth,
            credentialProvider);
    }

    private static void AddProducerInterceptors<TKey, TValue>(
        IReadOnlyList<object>? interceptors,
        ProducerBuilder<TKey, TValue> builder)
    {
        if (interceptors is null)
        {
            return;
        }

        foreach (object interceptor in interceptors)
        {
            if (interceptor is IProducerInterceptor<TKey, TValue> typedInterceptor)
            {
                builder.AddInterceptor(typedInterceptor);
                continue;
            }

            throw new InvalidOperationException(
                $"Configured producer interceptor '{interceptor.GetType().FullName}' does not implement IProducerInterceptor<{typeof(TKey).Name}, {typeof(TValue).Name}>.");
        }
    }

    private static void AddConsumerInterceptors<TKey, TValue>(
        IReadOnlyList<object>? interceptors,
        ConsumerBuilder<TKey, TValue> builder)
    {
        if (interceptors is null)
        {
            return;
        }

        foreach (object interceptor in interceptors)
        {
            if (interceptor is IConsumerInterceptor<TKey, TValue> typedInterceptor)
            {
                builder.AddInterceptor(typedInterceptor);
                continue;
            }

            throw new InvalidOperationException(
                $"Configured consumer interceptor '{interceptor.GetType().FullName}' does not implement IConsumerInterceptor<{typeof(TKey).Name}, {typeof(TValue).Name}>.");
        }
    }
}

// Binds Kafka options from IConfiguration via reflection-based ConfigurationBinder.Get<T>.
// The whole type is marked Requires* so the trim/AOT analyzers are satisfied internally and the
// requirement propagates to callers (the public IConfiguration overloads carry the same attributes).
[RequiresDynamicCode(DekafConfigurationBinding.RequiresDynamicCodeMessage)]
[RequiresUnreferencedCode(DekafConfigurationBinding.RequiresUnreferencedCodeMessage)]
internal static class DekafConfigurationBinding
{
    internal const string RequiresDynamicCodeMessage =
        "IConfiguration binding uses Microsoft.Extensions.Configuration.Binder. Use typed options overloads for NativeAOT.";
    internal const string RequiresUnreferencedCodeMessage =
        "IConfiguration binding may require members that are trimmed. Use typed options overloads for NativeAOT.";

    public static void ApplyProducer<TKey, TValue>(
        IConfiguration configuration,
        ProducerBuilder<TKey, TValue> builder)
    {
        if (TryGetBootstrapServers(configuration, out string[] bootstrapServers))
        {
            builder.WithBootstrapServers(bootstrapServers);
        }

        if (TryGetValue<string>(configuration, nameof(ProducerOptions.ClientId), out string clientId))
        {
            builder.WithClientId(clientId);
        }

        if (TryGetValue<Acks>(configuration, nameof(ProducerOptions.Acks), out Acks acks))
        {
            builder.WithAcks(acks);
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.LingerMs), out int lingerMs))
        {
            builder.WithLinger(TimeSpan.FromMilliseconds(lingerMs));
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.BatchSize), out int batchSize))
        {
            builder.WithBatchSize(batchSize);
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.MaxRecordsPerBatch), out int maxRecordsPerBatch))
        {
            // 0 means no limit, as on ProducerOptions; the builder only accepts a positive limit.
            ArgumentOutOfRangeException.ThrowIfNegative(maxRecordsPerBatch, nameof(ProducerOptions.MaxRecordsPerBatch));
            if (maxRecordsPerBatch > 0)
            {
                builder.WithMaxRecordsPerBatch(maxRecordsPerBatch);
            }
        }

        if (TryGetValue<ulong>(configuration, nameof(ProducerOptions.BufferMemory), out ulong bufferMemory))
        {
            builder.WithBufferMemory(bufferMemory);
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.MaxBufferedRecords), out int maxBufferedRecords))
        {
            // 0 means no limit, as on ProducerOptions; the builder only accepts a positive limit.
            ArgumentOutOfRangeException.ThrowIfNegative(maxBufferedRecords, nameof(ProducerOptions.MaxBufferedRecords));
            if (maxBufferedRecords > 0)
            {
                builder.WithMaxBufferedRecords(maxBufferedRecords);
            }
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.MaxInFlightRequestsPerConnection), out int maxInFlight))
        {
            builder.WithMaxInFlightRequestsPerConnection(maxInFlight);
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.Retries), out int retries))
        {
            builder.WithRetries(retries);
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.RetryBackoffMs), out int retryBackoffMs))
        {
            builder.WithRetryBackoff(TimeSpan.FromMilliseconds(retryBackoffMs));
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.RetryBackoffMaxMs), out int retryBackoffMaxMs))
        {
            builder.WithRetryBackoffMax(TimeSpan.FromMilliseconds(retryBackoffMaxMs));
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.MaxBlockMs), out int maxBlockMs))
        {
            builder.WithMaxBlock(TimeSpan.FromMilliseconds(maxBlockMs));
        }

        if (TryGetValue<int>(
            configuration,
            nameof(ProducerOptions.TopicMetadataPropagationTimeoutMs),
            out int topicMetadataPropagationTimeoutMs))
        {
            builder.WithTopicMetadataPropagationTimeout(TimeSpan.FromMilliseconds(topicMetadataPropagationTimeoutMs));
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.DeliveryLatencyTargetMs), out int deliveryLatencyTargetMs))
        {
            builder.WithDeliveryLatencyTarget(TimeSpan.FromMilliseconds(deliveryLatencyTargetMs));
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.DeliveryTimeoutMs), out int deliveryTimeoutMs))
        {
            builder.WithDeliveryTimeout(TimeSpan.FromMilliseconds(deliveryTimeoutMs));
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.RequestTimeoutMs), out int requestTimeoutMs))
        {
            builder.WithRequestTimeout(TimeSpan.FromMilliseconds(requestTimeoutMs));
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.ResponseTimeoutMs), out int responseTimeoutMs))
        {
            builder.WithResponseTimeout(TimeSpan.FromMilliseconds(responseTimeoutMs));
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.ReconnectBackoffMs), out int reconnectBackoffMs))
        {
            builder.WithReconnectBackoff(TimeSpan.FromMilliseconds(reconnectBackoffMs));
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.ReconnectBackoffMaxMs), out int reconnectBackoffMaxMs))
        {
            builder.WithReconnectBackoffMax(TimeSpan.FromMilliseconds(reconnectBackoffMaxMs));
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.ConnectionsMaxIdleMs), out int connectionsMaxIdleMs))
        {
            builder.WithConnectionsMaxIdle(TimeSpan.FromMilliseconds(connectionsMaxIdleMs));
        }

        ApplySocketConnectionOptions(
            configuration,
            builder.WithConnectionTimeout,
            enabled => builder.WithTcpKeepAlive(enabled),
            (time, interval, retryCount) => builder.WithTcpKeepAlive(time, interval, retryCount));
        if (TryGetValue<TimeSpan>(configuration, nameof(ProducerOptions.ConnectionTimeoutMax), out TimeSpan connectionTimeoutMax))
        {
            builder.WithConnectionTimeoutMax(connectionTimeoutMax);
        }

        if (TryGetValue<bool>(configuration, nameof(ProducerOptions.EnableIdempotence), out bool enableIdempotence))
        {
            builder.WithIdempotence(enableIdempotence);
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.ConnectionsPerBroker), out int connectionsPerBroker))
        {
            builder.WithConnectionsPerBroker(connectionsPerBroker);
        }

        if (TryGetValue<string>(configuration, nameof(ProducerOptions.TransactionalId), out string transactionalId))
        {
            builder.WithTransactionalId(transactionalId);
        }

        if (TryGetValue<bool>(configuration, nameof(ProducerOptions.EnableTwoPhaseCommit), out bool enableTwoPhaseCommit))
        {
            builder.WithTwoPhaseCommit(enableTwoPhaseCommit);
        }

        if (TryGetValue<bool>(configuration, nameof(ProducerOptions.InlineTransactionCompletions), out bool inlineTransactionCompletions))
        {
            builder.WithInlineTransactionCompletions(inlineTransactionCompletions);
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.TransactionTimeoutMs), out int transactionTimeoutMs))
        {
            builder.WithTransactionTimeout(TimeSpan.FromMilliseconds(transactionTimeoutMs));
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.CloseTimeoutMs), out int closeTimeoutMs))
        {
            builder.WithCloseTimeout(TimeSpan.FromMilliseconds(closeTimeoutMs));
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.MaxRequestSize), out int maxRequestSize))
        {
            builder.WithMaxRequestSize(maxRequestSize);
        }

        if (TryGetValue<CompressionType>(configuration, nameof(ProducerOptions.CompressionType), out CompressionType compressionType))
        {
            builder.UseCompression(compressionType);
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.CompressionLevel), out int compressionLevel))
        {
            builder.WithCompressionLevel(compressionLevel);
        }

        if (TryGetValue<PartitionerType>(configuration, nameof(ProducerOptions.Partitioner), out PartitionerType partitioner))
        {
            builder.WithPartitioner(partitioner);
        }

        if (TryGetValue<bool>(configuration, nameof(ProducerOptions.IgnorePartitionerKeys), out bool ignorePartitionerKeys))
        {
            builder.WithPartitionerIgnoreKeys(ignorePartitionerKeys);
        }

        if (TryGetValue<bool>(configuration, nameof(ProducerOptions.EnableAdaptivePartitioning), out bool enableAdaptivePartitioning))
        {
            builder.WithAdaptivePartitioning(enableAdaptivePartitioning);
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.PartitionerAvailabilityTimeoutMs), out int partitionerAvailabilityTimeoutMs))
        {
            builder.WithPartitionerAvailabilityTimeout(TimeSpan.FromMilliseconds(partitionerAvailabilityTimeoutMs));
        }

        if (TryGetValue<string>(configuration, nameof(ProducerOptions.ClientRack), out string clientRack))
        {
            builder.WithClientRack(clientRack);
        }

        if (TryGetValue<bool>(configuration, nameof(ProducerOptions.EnableRackAwarePartitioning), out bool enableRackAwarePartitioning))
        {
            builder.WithRackAwarePartitioning(enableRackAwarePartitioning);
        }

        ApplyProxy(configuration, builder.WithProxy);
        ApplyTls(configuration, () => builder.UseTls(), tlsConfig => builder.UseTls(tlsConfig));
        if (TryReadSasl(configuration, out SaslMechanism mechanism, out string? username, out string? password, out GssapiConfig? gssapi, out OAuthBearerConfig? oauth, out AwsMskIamConfig? awsMskIam, out bool saslScramTokenAuth))
        {
            builder.WithSaslOptions(mechanism, username, password, gssapi, oauth, awsMskIam, saslScramTokenAuth: saslScramTokenAuth);
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.SaslScramMaxIterations), out int maxScramIterations))
        {
            builder.WithSaslScramMaxIterations(maxScramIterations);
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.SocketSendBufferBytes), out int sendBuffer))
        {
            builder.WithSocketSendBufferBytes(sendBuffer);
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.SocketReceiveBufferBytes), out int receiveBuffer))
        {
            builder.WithSocketReceiveBufferBytes(receiveBuffer);
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.ValueTaskSourcePoolSize), out int poolSize))
        {
            builder.WithValueTaskSourcePoolSize(poolSize);
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.ArenaCapacity), out int arenaCapacity))
        {
            builder.WithArenaCapacity(arenaCapacity);
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.InitialBatchRecordCapacity), out int initialBatchRecordCapacity))
        {
            builder.WithInitialBatchRecordCapacity(initialBatchRecordCapacity);
        }

        if (TryGetValue<BufferMemoryAllocationStrategy>(configuration, nameof(ProducerOptions.BufferMemoryAllocationStrategy), out BufferMemoryAllocationStrategy allocationStrategy))
        {
            builder.WithBufferMemoryAllocationStrategy(allocationStrategy);
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.MetadataMaxIdleMs), out int metadataMaxIdleMs))
        {
            builder.WithMetadataMaxIdle(TimeSpan.FromMilliseconds(metadataMaxIdleMs));
        }

        if (TryGetValue<long>(configuration, nameof(ProducerOptions.MetadataMaxAgeMs), out long metadataMaxAgeMs))
        {
            builder.WithMetadataMaxAge(ConnectionOptionValidation.MetadataMaxAgeFromMilliseconds(
                metadataMaxAgeMs,
                nameof(ProducerOptions.MetadataMaxAgeMs)));
        }

        if (TryGetValue<MetadataRecoveryStrategy>(configuration, nameof(ProducerOptions.MetadataRecoveryStrategy), out MetadataRecoveryStrategy metadataRecoveryStrategy))
        {
            builder.WithMetadataRecoveryStrategy(metadataRecoveryStrategy);
        }

        if (TryGetValue<bool>(configuration, nameof(ProducerOptions.MetadataClusterCheckEnabled), out bool metadataClusterCheckEnabled))
        {
            builder.WithMetadataClusterCheck(metadataClusterCheckEnabled);
        }

        if (TryGetValue<bool>(configuration, nameof(ProducerOptions.EnableMetricsPush), out bool enableMetricsPush))
        {
            builder.WithMetricsPush(enableMetricsPush);
        }

        if (TryGetValue<bool>(configuration, nameof(ProducerOptions.AllowAutoCreateTopics), out bool allowAutoCreateTopics))
        {
            builder.WithAllowAutoCreateTopics(allowAutoCreateTopics);
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.MetadataRecoveryRebootstrapTriggerMs), out int rebootstrapMs))
        {
            builder.WithMetadataRecoveryRebootstrapTrigger(TimeSpan.FromMilliseconds(rebootstrapMs));
        }

        if (TryGetValue<ClientDnsLookup>(configuration, nameof(ProducerOptions.ClientDnsLookup), out ClientDnsLookup clientDnsLookup))
        {
            builder.WithClientDnsLookup(clientDnsLookup);
        }

        if (TryGetValue<int>(configuration, nameof(ProducerOptions.BootstrapResolveTimeoutMs), out int bootstrapResolveTimeoutMs))
        {
            builder.WithBootstrapResolveTimeout(TimeSpan.FromMilliseconds(bootstrapResolveTimeoutMs));
        }

        ApplyAdaptiveConnections(
            configuration,
            nameof(ProducerOptions.EnableAdaptiveConnections),
            nameof(ProducerOptions.MaxConnectionsPerBroker),
            builder.WithAdaptiveConnections,
            builder.WithoutAdaptiveConnections);
    }

    public static void ApplyConsumer<TKey, TValue>(
        IConfiguration configuration,
        ConsumerBuilder<TKey, TValue> builder)
    {
        if (TryGetBootstrapServers(configuration, out string[] bootstrapServers))
        {
            builder.WithBootstrapServers(bootstrapServers);
        }

        if (TryGetValue<string>(configuration, nameof(ConsumerOptions.ClientId), out string clientId))
        {
            builder.WithClientId(clientId);
        }

        if (TryGetValue<string>(configuration, nameof(ConsumerOptions.GroupId), out string groupId))
        {
            builder.WithGroupId(groupId);
        }

        if (TryGetValue<string>(configuration, nameof(ConsumerOptions.GroupInstanceId), out string groupInstanceId))
        {
            builder.WithGroupInstanceId(groupInstanceId);
        }

        if (TryGetValue<string>(configuration, nameof(ConsumerOptions.GroupRemoteAssignor), out string groupRemoteAssignor))
        {
            builder.WithGroupRemoteAssignor(groupRemoteAssignor);
        }

        if (TryGetValue<string>(configuration, nameof(ConsumerOptions.ClientRack), out string clientRack))
        {
            builder.WithClientRack(clientRack);
        }

        if (TryGetValue<OffsetCommitMode>(configuration, nameof(ConsumerOptions.OffsetCommitMode), out OffsetCommitMode offsetCommitMode))
        {
            builder.WithOffsetCommitMode(offsetCommitMode);
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.AutoCommitIntervalMs), out int autoCommitIntervalMs))
        {
            builder.WithAutoCommitInterval(TimeSpan.FromMilliseconds(autoCommitIntervalMs));
        }

        if (TryGetValue<bool>(configuration, nameof(ConsumerOptions.EnableAutoOffsetStore), out bool enableAutoOffsetStore))
        {
            builder.WithAutoOffsetStore(enableAutoOffsetStore);
        }

        if (TryGetValue<OffsetStoreTiming>(configuration, nameof(ConsumerOptions.OffsetStoreTiming), out OffsetStoreTiming offsetStoreTiming))
        {
            builder.WithOffsetStoreTiming(offsetStoreTiming);
        }

        if (TryGetAutoOffsetReset(
                configuration,
                nameof(ConsumerOptions.AutoOffsetReset),
                nameof(ConsumerOptions.AutoOffsetResetDuration),
                out AutoOffsetReset autoOffsetReset,
                out TimeSpan? autoOffsetResetDuration))
        {
            if (autoOffsetReset == AutoOffsetReset.ByDuration)
            {
                builder.WithAutoOffsetResetByDuration(autoOffsetResetDuration!.Value);
            }
            else
            {
                builder.WithAutoOffsetReset(autoOffsetReset);
            }
        }

        if (TryGetAutoOffsetReset(
                configuration,
                nameof(ConsumerOptions.AutoOffsetResetNewPartitions),
                nameof(ConsumerOptions.AutoOffsetResetNewPartitionsDuration),
                out AutoOffsetReset newPartitionAutoOffsetReset,
                out TimeSpan? newPartitionAutoOffsetResetDuration))
        {
            if (newPartitionAutoOffsetReset == AutoOffsetReset.ByDuration)
            {
                builder.WithAutoOffsetResetNewPartitionsByDuration(newPartitionAutoOffsetResetDuration!.Value);
            }
            else
            {
                builder.WithAutoOffsetResetNewPartitions(newPartitionAutoOffsetReset);
            }
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.FetchMinBytes), out int fetchMinBytes))
        {
            builder.WithFetchMinBytes(fetchMinBytes);
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.FetchMaxBytes), out int fetchMaxBytes))
        {
            builder.WithFetchMaxBytes(fetchMaxBytes);
        }

        if (TryGetValue<long>(configuration, nameof(ConsumerOptions.FetchBufferMemoryBytes), out long fetchBufferMemoryBytes))
        {
            builder.WithFetchBufferMemory(fetchBufferMemoryBytes);
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.MaxPartitionFetchBytes), out int maxPartitionFetchBytes))
        {
            builder.WithMaxPartitionFetchBytes(maxPartitionFetchBytes);
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.MaxDecompressedBatchBytes), out int maxDecompressedBatchBytes))
        {
            builder.WithMaxDecompressedBatchBytes(maxDecompressedBatchBytes);
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.FetchMaxWaitMs), out int fetchMaxWaitMs))
        {
            builder.WithFetchMaxWait(TimeSpan.FromMilliseconds(fetchMaxWaitMs));
        }

        if (TryGetValue<bool>(configuration, nameof(ConsumerOptions.EnableFetchSessions), out bool enableFetchSessions))
        {
            builder.WithFetchSessions(enableFetchSessions);
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.MaxPollRecords), out int maxPollRecords))
        {
            builder.WithMaxPollRecords(maxPollRecords);
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.MaxPollIntervalMs), out int maxPollIntervalMs))
        {
            builder.WithMaxPollInterval(TimeSpan.FromMilliseconds(maxPollIntervalMs));
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.SessionTimeoutMs), out int sessionTimeoutMs))
        {
            builder.WithSessionTimeout(TimeSpan.FromMilliseconds(sessionTimeoutMs));
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.HeartbeatIntervalMs), out int heartbeatIntervalMs))
        {
            builder.WithHeartbeatInterval(TimeSpan.FromMilliseconds(heartbeatIntervalMs));
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.RebalanceTimeoutMs), out int rebalanceTimeoutMs))
        {
            builder.WithRebalanceTimeout(TimeSpan.FromMilliseconds(rebalanceTimeoutMs));
        }

        if (TryGetValue<TimeSpan>(configuration, nameof(ConsumerOptions.PartitionStopTimeout), out TimeSpan partitionStopTimeout))
        {
            builder.WithPartitionStopTimeout(partitionStopTimeout);
        }

        if (TryGetValue<IsolationLevel>(configuration, nameof(ConsumerOptions.IsolationLevel), out IsolationLevel isolationLevel))
        {
            builder.WithIsolationLevel(isolationLevel);
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.RequestTimeoutMs), out int requestTimeoutMs))
        {
            builder.WithRequestTimeout(TimeSpan.FromMilliseconds(requestTimeoutMs));
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.DefaultApiTimeoutMs), out int defaultApiTimeoutMs))
        {
            builder.WithDefaultApiTimeout(TimeSpan.FromMilliseconds(defaultApiTimeoutMs));
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.RetryBackoffMs), out int retryBackoffMs))
        {
            builder.WithRetryBackoff(TimeSpan.FromMilliseconds(retryBackoffMs));
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.RetryBackoffMaxMs), out int retryBackoffMaxMs))
        {
            builder.WithRetryBackoffMax(TimeSpan.FromMilliseconds(retryBackoffMaxMs));
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.ReconnectBackoffMs), out int reconnectBackoffMs))
        {
            builder.WithReconnectBackoff(TimeSpan.FromMilliseconds(reconnectBackoffMs));
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.ReconnectBackoffMaxMs), out int reconnectBackoffMaxMs))
        {
            builder.WithReconnectBackoffMax(TimeSpan.FromMilliseconds(reconnectBackoffMaxMs));
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.ConnectionsMaxIdleMs), out int connectionsMaxIdleMs))
        {
            builder.WithConnectionsMaxIdle(TimeSpan.FromMilliseconds(connectionsMaxIdleMs));
        }

        ApplySocketConnectionOptions(
            configuration,
            builder.WithConnectionTimeout,
            enabled => builder.WithTcpKeepAlive(enabled),
            (time, interval, retryCount) => builder.WithTcpKeepAlive(time, interval, retryCount));
        if (TryGetValue<TimeSpan>(configuration, nameof(ConsumerOptions.ConnectionTimeoutMax), out TimeSpan connectionTimeoutMax))
        {
            builder.WithConnectionTimeoutMax(connectionTimeoutMax);
        }

        if (TryGetValue<bool>(configuration, nameof(ConsumerOptions.CheckCrcs), out bool checkCrcs))
        {
            builder.WithCheckCrcs(checkCrcs);
        }

        ApplyProxy(configuration, builder.WithProxy);
        ApplyTls(configuration, () => builder.UseTls(), tlsConfig => builder.UseTls(tlsConfig));
        if (TryReadSasl(configuration, out SaslMechanism mechanism, out string? username, out string? password, out GssapiConfig? gssapi, out OAuthBearerConfig? oauth, out AwsMskIamConfig? awsMskIam, out bool saslScramTokenAuth))
        {
            builder.WithSaslOptions(mechanism, username, password, gssapi, oauth, awsMskIam, saslScramTokenAuth: saslScramTokenAuth);
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.SaslScramMaxIterations), out int maxScramIterations))
        {
            builder.WithSaslScramMaxIterations(maxScramIterations);
        }

        if (TryGetValue<bool>(configuration, nameof(ConsumerOptions.EnablePartitionEof), out bool enablePartitionEof))
        {
            builder.WithPartitionEof(enablePartitionEof);
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.SocketSendBufferBytes), out int sendBuffer))
        {
            builder.WithSocketSendBufferBytes(sendBuffer);
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.SocketReceiveBufferBytes), out int receiveBuffer))
        {
            builder.WithSocketReceiveBufferBytes(receiveBuffer);
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.QueuedMinMessages), out int queuedMinMessages))
        {
            builder.WithQueuedMinMessages(queuedMinMessages);
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.QueuedMaxMessagesKbytes), out int queuedMaxMessagesKbytes))
        {
            builder.WithQueuedMaxMessagesKbytes(queuedMaxMessagesKbytes);
        }

        if (TryGetValue<long>(configuration, nameof(ConsumerOptions.MetadataMaxAgeMs), out long metadataMaxAgeMs))
        {
            builder.WithMetadataMaxAge(ConnectionOptionValidation.MetadataMaxAgeFromMilliseconds(
                metadataMaxAgeMs,
                nameof(ConsumerOptions.MetadataMaxAgeMs)));
        }

        if (TryGetValue<MetadataRecoveryStrategy>(configuration, nameof(ConsumerOptions.MetadataRecoveryStrategy), out MetadataRecoveryStrategy metadataRecoveryStrategy))
        {
            builder.WithMetadataRecoveryStrategy(metadataRecoveryStrategy);
        }

        if (TryGetValue<bool>(configuration, nameof(ConsumerOptions.MetadataClusterCheckEnabled), out bool metadataClusterCheckEnabled))
        {
            builder.WithMetadataClusterCheck(metadataClusterCheckEnabled);
        }

        if (TryGetValue<bool>(configuration, nameof(ConsumerOptions.EnableMetricsPush), out bool enableMetricsPush))
        {
            builder.WithMetricsPush(enableMetricsPush);
        }

        if (TryGetValue<bool>(configuration, nameof(ConsumerOptions.AllowAutoCreateTopics), out bool allowAutoCreateTopics))
        {
            builder.WithAllowAutoCreateTopics(allowAutoCreateTopics);
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.MetadataRecoveryRebootstrapTriggerMs), out int rebootstrapMs))
        {
            builder.WithMetadataRecoveryRebootstrapTrigger(TimeSpan.FromMilliseconds(rebootstrapMs));
        }

        if (TryGetValue<ClientDnsLookup>(configuration, nameof(ConsumerOptions.ClientDnsLookup), out ClientDnsLookup clientDnsLookup))
        {
            builder.WithClientDnsLookup(clientDnsLookup);
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.BootstrapResolveTimeoutMs), out int bootstrapResolveTimeoutMs))
        {
            builder.WithBootstrapResolveTimeout(TimeSpan.FromMilliseconds(bootstrapResolveTimeoutMs));
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.PrefetchPipelineDepth), out int prefetchPipelineDepth))
        {
            builder.WithPrefetchPipelineDepth(prefetchPipelineDepth);
        }

        if (TryGetValue<int>(configuration, nameof(ConsumerOptions.ConnectionsPerBroker), out int connectionsPerBroker))
        {
            builder.WithConnectionsPerBroker(connectionsPerBroker);
        }

        ApplyAdaptiveConnections(
            configuration,
            nameof(ConsumerOptions.EnableAdaptiveConnections),
            nameof(ConsumerOptions.MaxConnectionsPerBroker),
            builder.WithAdaptiveConnections,
            builder.WithoutAdaptiveConnections);
        ApplyAdaptiveFetchSizing(configuration, builder);
    }

    public static void ApplyAdmin(IConfiguration configuration, AdminClientBuilder builder)
    {
        if (TryGetBootstrapServers(configuration, out string[] bootstrapServers))
        {
            builder.WithBootstrapServers(bootstrapServers);
        }

        if (TryGetServerList(configuration, nameof(AdminClientOptions.BootstrapControllers), out string[] bootstrapControllers))
        {
            builder.WithBootstrapControllers(bootstrapControllers);
        }

        if (TryGetValue<string>(configuration, nameof(AdminClientOptions.ClientId), out string clientId))
        {
            builder.WithClientId(clientId);
        }

        if (TryGetValue<int>(configuration, nameof(AdminClientOptions.RequestTimeoutMs), out int requestTimeoutMs))
        {
            builder.WithRequestTimeout(TimeSpan.FromMilliseconds(requestTimeoutMs));
        }

        if (TryGetValue<int>(configuration, nameof(AdminClientOptions.RetryBackoffMs), out int retryBackoffMs))
        {
            builder.WithRetryBackoff(TimeSpan.FromMilliseconds(retryBackoffMs));
        }

        if (TryGetValue<int>(configuration, nameof(AdminClientOptions.RetryBackoffMaxMs), out int retryBackoffMaxMs))
        {
            builder.WithRetryBackoffMax(TimeSpan.FromMilliseconds(retryBackoffMaxMs));
        }

        if (TryGetValue<int>(configuration, nameof(AdminClientOptions.ReconnectBackoffMs), out int reconnectBackoffMs))
        {
            builder.WithReconnectBackoff(TimeSpan.FromMilliseconds(reconnectBackoffMs));
        }

        if (TryGetValue<int>(configuration, nameof(AdminClientOptions.ReconnectBackoffMaxMs), out int reconnectBackoffMaxMs))
        {
            builder.WithReconnectBackoffMax(TimeSpan.FromMilliseconds(reconnectBackoffMaxMs));
        }

        if (TryGetValue<int>(configuration, nameof(AdminClientOptions.ConnectionsMaxIdleMs), out int connectionsMaxIdleMs))
        {
            builder.WithConnectionsMaxIdle(TimeSpan.FromMilliseconds(connectionsMaxIdleMs));
        }

        ApplySocketConnectionOptions(
            configuration,
            builder.WithConnectionTimeout,
            enabled => builder.WithTcpKeepAlive(enabled),
            (time, interval, retryCount) => builder.WithTcpKeepAlive(time, interval, retryCount));
        if (TryGetValue<TimeSpan>(configuration, nameof(AdminClientOptions.ConnectionTimeoutMax), out TimeSpan connectionTimeoutMax))
        {
            builder.WithConnectionTimeoutMax(connectionTimeoutMax);
        }

        ApplyProxy(configuration, builder.WithProxy);
        ApplyTls(configuration, () => builder.UseTls(), tlsConfig => builder.UseTls(tlsConfig));
        if (TryReadSasl(configuration, out SaslMechanism mechanism, out string? username, out string? password, out GssapiConfig? gssapi, out OAuthBearerConfig? oauth, out AwsMskIamConfig? awsMskIam, out bool saslScramTokenAuth))
        {
            builder.WithSaslOptions(mechanism, username, password, gssapi, oauth, awsMskIam, saslScramTokenAuth: saslScramTokenAuth);
        }

        if (TryGetValue<int>(configuration, nameof(AdminClientOptions.SaslScramMaxIterations), out int maxScramIterations))
        {
            builder.WithSaslScramMaxIterations(maxScramIterations);
        }

        if (TryGetValue<long>(configuration, nameof(AdminClientOptions.MetadataMaxAgeMs), out long metadataMaxAgeMs))
        {
            builder.WithMetadataMaxAge(ConnectionOptionValidation.MetadataMaxAgeFromMilliseconds(
                metadataMaxAgeMs,
                nameof(AdminClientOptions.MetadataMaxAgeMs)));
        }

        if (TryGetValue<MetadataRecoveryStrategy>(configuration, nameof(AdminClientOptions.MetadataRecoveryStrategy), out MetadataRecoveryStrategy metadataRecoveryStrategy))
        {
            builder.WithMetadataRecoveryStrategy(metadataRecoveryStrategy);
        }

        if (TryGetValue<bool>(configuration, nameof(AdminClientOptions.MetadataClusterCheckEnabled), out bool metadataClusterCheckEnabled))
        {
            builder.WithMetadataClusterCheck(metadataClusterCheckEnabled);
        }

        if (TryGetValue<bool>(configuration, nameof(AdminClientOptions.EnableMetricsPush), out bool enableMetricsPush))
        {
            builder.WithMetricsPush(enableMetricsPush);
        }

        if (TryGetValue<int>(configuration, nameof(AdminClientOptions.MetadataRecoveryRebootstrapTriggerMs), out int rebootstrapMs))
        {
            builder.WithMetadataRecoveryRebootstrapTrigger(TimeSpan.FromMilliseconds(rebootstrapMs));
        }

        if (TryGetValue<ClientDnsLookup>(configuration, nameof(AdminClientOptions.ClientDnsLookup), out ClientDnsLookup clientDnsLookup))
        {
            builder.WithClientDnsLookup(clientDnsLookup);
        }

        if (TryGetValue<int>(configuration, nameof(AdminClientOptions.BootstrapResolveTimeoutMs), out int bootstrapResolveTimeoutMs))
        {
            builder.WithBootstrapResolveTimeout(TimeSpan.FromMilliseconds(bootstrapResolveTimeoutMs));
        }
    }

    public static void ApplyShareConsumer<TKey, TValue>(
        IConfiguration configuration,
        ShareConsumerBuilder<TKey, TValue> builder)
    {
        if (TryGetBootstrapServers(configuration, out string[] bootstrapServers))
        {
            builder.WithBootstrapServers(bootstrapServers);
        }

        if (TryGetValue<string>(configuration, nameof(ShareConsumerOptions.ClientId), out string clientId))
        {
            builder.WithClientId(clientId);
        }

        if (TryGetValue<string>(configuration, nameof(ShareConsumerOptions.GroupId), out string groupId))
        {
            builder.WithGroupId(groupId);
        }

        if (TryGetAutoOffsetReset(
                configuration,
                nameof(ShareConsumerOptions.AutoOffsetReset),
                nameof(ShareConsumerOptions.AutoOffsetResetDuration),
                out AutoOffsetReset autoOffsetReset,
                out TimeSpan? autoOffsetResetDuration))
        {
            if (autoOffsetReset == AutoOffsetReset.ByDuration)
            {
                builder.WithAutoOffsetResetByDuration(autoOffsetResetDuration!.Value);
            }
            else
            {
                builder.WithAutoOffsetReset(autoOffsetReset);
            }
        }

        if (autoOffsetReset != AutoOffsetReset.ByDuration &&
            configuration.GetSection(nameof(ShareConsumerOptions.AutoOffsetResetDuration)).Exists())
        {
            throw new InvalidOperationException(
                $"{nameof(ShareConsumerOptions.AutoOffsetResetDuration)} requires " +
                $"{nameof(ShareConsumerOptions.AutoOffsetReset)} {nameof(AutoOffsetReset.ByDuration)}.");
        }

        TryGetValue<string>(configuration, nameof(ShareConsumerOptions.DeadLetterQueueTopic), out string deadLetterQueueTopic);
        builder.WithDeadLetterQueueOptions(
            deadLetterQueueTopic,
            TryGetValue<bool>(configuration, nameof(ShareConsumerOptions.DeadLetterQueueCopyRecord), out bool copyRecord)
                ? copyRecord
                : null);
        if (TryGetValue<string>(configuration, nameof(ShareConsumerOptions.RackId), out string rackId))
        {
            builder.WithRackId(rackId);
        }

        if (TryGetValue<int>(configuration, nameof(ShareConsumerOptions.FetchMinBytes), out int fetchMinBytes))
        {
            builder.WithFetchMinBytes(fetchMinBytes);
        }

        if (TryGetValue<int>(configuration, nameof(ShareConsumerOptions.FetchMaxBytes), out int fetchMaxBytes))
        {
            builder.WithFetchMaxBytes(fetchMaxBytes);
        }

        if (TryGetValue<int>(configuration, nameof(ShareConsumerOptions.MaxPartitionFetchBytes), out int maxPartitionFetchBytes))
        {
            builder.WithMaxPartitionFetchBytes(maxPartitionFetchBytes);
        }

        if (TryGetValue<int>(configuration, nameof(ShareConsumerOptions.MaxDecompressedBatchBytes), out int maxDecompressedBatchBytes))
        {
            builder.WithMaxDecompressedBatchBytes(maxDecompressedBatchBytes);
        }

        if (TryGetValue<int>(configuration, nameof(ShareConsumerOptions.FetchMaxWaitMs), out int fetchMaxWaitMs))
        {
            builder.WithFetchMaxWaitMs(fetchMaxWaitMs);
        }

        if (TryGetValue<int>(configuration, nameof(ShareConsumerOptions.MaxPollRecords), out int maxPollRecords))
        {
            builder.WithMaxPollRecords(maxPollRecords);
        }

        if (TryGetValue<ShareAcknowledgementMode>(configuration, nameof(ShareConsumerOptions.AcknowledgementMode), out ShareAcknowledgementMode acknowledgementMode))
        {
            builder.WithAcknowledgementMode(acknowledgementMode);
        }

        if (TryGetValue<ShareAcquireMode>(configuration, nameof(ShareConsumerOptions.ShareAcquireMode), out ShareAcquireMode shareAcquireMode))
        {
            builder.WithShareAcquireMode(shareAcquireMode);
        }

        if (TryGetValue<int>(configuration, nameof(ShareConsumerOptions.SessionTimeoutMs), out int sessionTimeoutMs))
        {
            builder.WithSessionTimeoutMs(sessionTimeoutMs);
        }

        if (TryGetValue<int>(configuration, nameof(ShareConsumerOptions.HeartbeatIntervalMs), out int heartbeatIntervalMs))
        {
            builder.WithHeartbeatIntervalMs(heartbeatIntervalMs);
        }

        if (TryGetValue<int>(configuration, nameof(ShareConsumerOptions.RequestTimeoutMs), out int requestTimeoutMs))
        {
            builder.WithRequestTimeoutMs(requestTimeoutMs);
        }

        if (TryGetValue<int>(configuration, nameof(ShareConsumerOptions.RetryBackoffMs), out int retryBackoffMs))
        {
            builder.WithRetryBackoff(TimeSpan.FromMilliseconds(retryBackoffMs));
        }

        if (TryGetValue<int>(configuration, nameof(ShareConsumerOptions.RetryBackoffMaxMs), out int retryBackoffMaxMs))
        {
            builder.WithRetryBackoffMax(TimeSpan.FromMilliseconds(retryBackoffMaxMs));
        }

        if (TryGetValue<int>(configuration, nameof(ShareConsumerOptions.ReconnectBackoffMs), out int reconnectBackoffMs))
        {
            builder.WithReconnectBackoff(TimeSpan.FromMilliseconds(reconnectBackoffMs));
        }

        if (TryGetValue<int>(configuration, nameof(ShareConsumerOptions.ReconnectBackoffMaxMs), out int reconnectBackoffMaxMs))
        {
            builder.WithReconnectBackoffMax(TimeSpan.FromMilliseconds(reconnectBackoffMaxMs));
        }

        if (TryGetValue<int>(configuration, nameof(ShareConsumerOptions.ConnectionsMaxIdleMs), out int connectionsMaxIdleMs))
        {
            builder.WithConnectionsMaxIdle(TimeSpan.FromMilliseconds(connectionsMaxIdleMs));
        }

        ApplySocketConnectionOptions(
            configuration,
            builder.WithConnectionTimeout,
            enabled => builder.WithTcpKeepAlive(enabled),
            (time, interval, retryCount) => builder.WithTcpKeepAlive(time, interval, retryCount));
        if (TryGetValue<TimeSpan>(configuration, nameof(ShareConsumerOptions.ConnectionTimeoutMax), out TimeSpan connectionTimeoutMax))
        {
            builder.WithConnectionTimeoutMax(connectionTimeoutMax);
        }

        ApplyProxy(configuration, builder.WithProxy);
        ApplyTls(configuration, () => builder.WithTls(), tlsConfig => builder.WithTlsConfig(tlsConfig));
        if (TryReadSasl(configuration, out SaslMechanism mechanism, out string? username, out string? password, out GssapiConfig? gssapi, out OAuthBearerConfig? oauth, out AwsMskIamConfig? awsMskIam, out bool saslScramTokenAuth))
        {
            builder.WithSaslOptions(mechanism, username, password, gssapi, oauth, awsMskIam, saslScramTokenAuth: saslScramTokenAuth);
        }

        if (TryGetValue<int>(configuration, nameof(ShareConsumerOptions.SaslScramMaxIterations), out int maxScramIterations))
        {
            builder.WithSaslScramMaxIterations(maxScramIterations);
        }

        if (TryGetValue<int>(configuration, nameof(ShareConsumerOptions.SocketSendBufferBytes), out int sendBuffer))
        {
            builder.WithSocketSendBufferBytes(sendBuffer);
        }

        if (TryGetValue<int>(configuration, nameof(ShareConsumerOptions.SocketReceiveBufferBytes), out int receiveBuffer))
        {
            builder.WithSocketReceiveBufferBytes(receiveBuffer);
        }

        if (TryGetValue<int>(configuration, nameof(ShareConsumerOptions.ConnectionsPerBroker), out int connectionsPerBroker))
        {
            builder.WithConnectionsPerBroker(connectionsPerBroker);
        }

        if (TryGetValue<ClientDnsLookup>(configuration, nameof(ShareConsumerOptions.ClientDnsLookup), out ClientDnsLookup clientDnsLookup))
        {
            builder.WithClientDnsLookup(clientDnsLookup);
        }

        if (TryGetValue<long>(configuration, nameof(ShareConsumerOptions.MetadataMaxAgeMs), out long metadataMaxAgeMs))
        {
            builder.WithMetadataMaxAge(ConnectionOptionValidation.MetadataMaxAgeFromMilliseconds(
                metadataMaxAgeMs,
                nameof(ShareConsumerOptions.MetadataMaxAgeMs)));
        }

        if (TryGetValue<MetadataRecoveryStrategy>(configuration, nameof(ShareConsumerOptions.MetadataRecoveryStrategy), out MetadataRecoveryStrategy metadataRecoveryStrategy))
        {
            builder.WithMetadataRecoveryStrategy(metadataRecoveryStrategy);
        }

        if (TryGetValue<int>(configuration, nameof(ShareConsumerOptions.MetadataRecoveryRebootstrapTriggerMs), out int rebootstrapMs))
        {
            builder.WithMetadataRecoveryRebootstrapTrigger(TimeSpan.FromMilliseconds(rebootstrapMs));
        }

        if (TryGetValue<bool>(configuration, nameof(ShareConsumerOptions.MetadataClusterCheckEnabled), out bool metadataClusterCheckEnabled))
        {
            builder.WithMetadataClusterCheck(metadataClusterCheckEnabled);
        }

        if (TryGetValue<bool>(configuration, nameof(ShareConsumerOptions.EnableMetricsPush), out bool enableMetricsPush))
        {
            builder.WithMetricsPush(enableMetricsPush);
        }

        if (TryGetValue<int>(configuration, nameof(ShareConsumerOptions.BootstrapResolveTimeoutMs), out int bootstrapResolveTimeoutMs))
        {
            builder.WithBootstrapResolveTimeout(TimeSpan.FromMilliseconds(bootstrapResolveTimeoutMs));
        }
    }

    private static void ApplyProxy<TBuilder>(
        IConfiguration configuration,
        Func<ProxyConfig, TBuilder> withProxy)
    {
        IConfigurationSection section = configuration.GetSection(nameof(ProducerOptions.Proxy));

        // Exists() is false for a key that is present with a null value, so also look for the key itself.
        if (!section.Exists()
            && !configuration.GetChildren().Any(
                child => string.Equals(child.Key, section.Key, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        // A null or empty value or a nested object fails rather than silently bypassing the proxy.
        if (string.IsNullOrWhiteSpace(section.Value))
        {
            throw new InvalidOperationException(
                $"{section.Path} must be a proxy URI string such as 'socks5h://proxy.example:1080'. "
                + "Remove the key to connect directly.");
        }

        ProxyConfig proxy;
        try
        {
            proxy = new ProxyConfig(section.Value.Trim());
        }
        catch (ArgumentException ex)
        {
            // ProxyConfig errors never include the URI, which can contain credentials.
            throw new InvalidOperationException($"{section.Path} is not a usable proxy URI: {ex.Message}", ex);
        }

        withProxy(proxy);
    }

    private static void ApplyTls<TBuilder>(
        IConfiguration configuration,
        Func<TBuilder> useTls,
        Func<TlsConfig, TBuilder> useTlsConfig)
    {
        if (TryGetValue<TlsConfig>(configuration, nameof(ProducerOptions.TlsConfig), out TlsConfig tlsConfig))
        {
            useTlsConfig(tlsConfig);
            return;
        }

        if (TryGetValue<bool>(configuration, nameof(ProducerOptions.UseTls), out bool useTlsValue) && useTlsValue)
        {
            useTls();
        }
    }

    private static void ApplySocketConnectionOptions<TBuilder>(
        IConfiguration configuration,
        Func<TimeSpan, TBuilder> withConnectionTimeout,
        Func<bool, TBuilder> withTcpKeepAliveEnabled,
        Func<TimeSpan, TimeSpan, int, TBuilder> withTcpKeepAlive)
    {
        if (TryGetValue<TimeSpan>(configuration, nameof(ProducerOptions.ConnectionTimeout), out TimeSpan connectionTimeout))
        {
            withConnectionTimeout(connectionTimeout);
        }

        bool hasEnableTcpKeepAlive = TryGetValue<bool>(
            configuration,
            nameof(ProducerOptions.EnableTcpKeepAlive),
            out bool enableTcpKeepAlive);
        if (hasEnableTcpKeepAlive && !enableTcpKeepAlive)
        {
            withTcpKeepAliveEnabled(false);
            return;
        }

        bool hasKeepAliveTime = TryGetValue<TimeSpan>(
            configuration,
            nameof(ProducerOptions.TcpKeepAliveTime),
            out TimeSpan keepAliveTime);
        bool hasKeepAliveInterval = TryGetValue<TimeSpan>(
            configuration,
            nameof(ProducerOptions.TcpKeepAliveInterval),
            out TimeSpan keepAliveInterval);
        bool hasKeepAliveRetryCount = TryGetValue<int>(
            configuration,
            nameof(ProducerOptions.TcpKeepAliveRetryCount),
            out int keepAliveRetryCount);

        if (hasKeepAliveTime || hasKeepAliveInterval || hasKeepAliveRetryCount)
        {
            withTcpKeepAlive(
                hasKeepAliveTime ? keepAliveTime : ConnectionOptions.DefaultTcpKeepAliveTime,
                hasKeepAliveInterval ? keepAliveInterval : ConnectionOptions.DefaultTcpKeepAliveInterval,
                hasKeepAliveRetryCount ? keepAliveRetryCount : ConnectionOptions.DefaultTcpKeepAliveRetryCount);
        }
        else if (hasEnableTcpKeepAlive)
        {
            withTcpKeepAliveEnabled(true);
        }
    }

    private static void ApplyAdaptiveConnections<TBuilder>(
        IConfiguration configuration,
        string enabledKey,
        string maxKey,
        Func<int, TBuilder> withAdaptiveConnections,
        Func<TBuilder> withoutAdaptiveConnections)
    {
        bool hasEnabled = TryGetValue<bool>(configuration, enabledKey, out bool enabled);
        bool hasMax = TryGetValue<int>(configuration, maxKey, out int maxConnections);

        if (hasEnabled && !enabled)
        {
            withoutAdaptiveConnections();
            return;
        }

        if (hasMax)
        {
            withAdaptiveConnections(maxConnections);
        }
    }

    private static void ApplyAdaptiveFetchSizing<TKey, TValue>(
        IConfiguration configuration,
        ConsumerBuilder<TKey, TValue> builder)
    {
        bool hasEnabled = TryGetValue<bool>(configuration, nameof(ConsumerOptions.EnableAdaptiveFetchSizing), out bool enabled);
        bool hasOptions = TryGetValue<AdaptiveFetchSizingOptions>(
            configuration,
            nameof(ConsumerOptions.AdaptiveFetchSizingOptions),
            out AdaptiveFetchSizingOptions options);

        if ((hasEnabled && enabled) || (!hasEnabled && hasOptions))
        {
            builder.WithAdaptiveFetchSizing(hasOptions ? options : null);
        }
    }

    private static bool TryReadSasl(
        IConfiguration configuration,
        out SaslMechanism mechanism,
        out string? username,
        out string? password,
        out GssapiConfig? gssapiConfig,
        out OAuthBearerConfig? oauthConfig,
        out AwsMskIamConfig? awsMskIamConfig,
        out bool saslScramTokenAuth)
    {
        bool hasMechanism = TryGetValue<SaslMechanism>(configuration, nameof(ProducerOptions.SaslMechanism), out mechanism);
        bool hasUsername = TryGetValue<string>(configuration, nameof(ProducerOptions.SaslUsername), out username);
        bool hasPassword = TryGetValue<string>(configuration, nameof(ProducerOptions.SaslPassword), out password);
        bool hasSaslScramTokenAuth = TryGetValue<bool>(configuration, nameof(ProducerOptions.SaslScramTokenAuth), out saslScramTokenAuth);
        bool hasGssapi = TryGetValue<GssapiConfig>(configuration, nameof(ProducerOptions.GssapiConfig), out gssapiConfig);
        bool hasOAuth = TryGetValue<OAuthBearerConfig>(configuration, nameof(ProducerOptions.OAuthBearerConfig), out oauthConfig);
        bool hasAwsMskIam = TryGetValue<AwsMskIamConfig>(configuration, nameof(ProducerOptions.AwsMskIamConfig), out awsMskIamConfig);

        if (!hasMechanism)
        {
            if (awsMskIamConfig is not null)
            {
                mechanism = SaslMechanism.AwsMskIam;
            }
            else if (oauthConfig is not null)
            {
                mechanism = SaslMechanism.OAuthBearer;
            }
            else if (gssapiConfig is not null)
            {
                mechanism = SaslMechanism.Gssapi;
            }
            else if (hasUsername || hasPassword)
            {
                mechanism = SaslMechanism.Plain;
            }
            else
            {
                mechanism = SaslMechanism.None;
            }
        }

        if (saslScramTokenAuth && mechanism is not (SaslMechanism.ScramSha256 or SaslMechanism.ScramSha512))
        {
            throw new InvalidOperationException("SaslScramTokenAuth requires SaslMechanism ScramSha256 or ScramSha512.");
        }

        return hasMechanism || hasUsername || hasPassword || hasSaslScramTokenAuth || hasGssapi || hasOAuth || hasAwsMskIam;
    }

    private static bool TryGetBootstrapServers(IConfiguration configuration, out string[] servers)
    {
        return TryGetServerList(configuration, nameof(ProducerOptions.BootstrapServers), out servers);
    }

    private static bool TryGetServerList(IConfiguration configuration, string key, out string[] servers)
    {
        IConfigurationSection section = configuration.GetSection(key);
        if (!section.Exists())
        {
            servers = [];
            return false;
        }

        if (!string.IsNullOrWhiteSpace(section.Value))
        {
            servers = SplitBootstrapServers(section.Value);
            return servers.Length > 0;
        }

        servers = section.Get<string[]>()?
            .Where(server => !string.IsNullOrWhiteSpace(server))
            .Select(server => server.Trim())
            .ToArray() ?? [];

        return servers.Length > 0;
    }

    private static string[] SplitBootstrapServers(string value)
    {
        return value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static bool TryGetValue<T>(IConfiguration configuration, string key, out T value)
    {
        IConfigurationSection section = configuration.GetSection(key);
        if (!section.Exists())
        {
            value = default!;
            return false;
        }

        T? bound = section.Get<T>();
        if (bound is null)
        {
            value = default!;
            return false;
        }

        value = bound;
        return true;
    }

    private static bool TryGetAutoOffsetReset(
        IConfiguration configuration,
        string policyKey,
        string durationKey,
        out AutoOffsetReset autoOffsetReset,
        out TimeSpan? duration)
    {
        duration = null;

        IConfigurationSection section = configuration.GetSection(policyKey);
        if (!section.Exists())
        {
            autoOffsetReset = default;
            return false;
        }

        string? rawValue = section.Value;
        if (rawValue is not null &&
            rawValue.StartsWith("by_duration:", StringComparison.OrdinalIgnoreCase))
        {
            autoOffsetReset = AutoOffsetReset.ByDuration;
            duration = ParseDuration(
                rawValue["by_duration:".Length..],
                policyKey);
            return true;
        }

        if (rawValue is not null &&
            Enum.TryParse<AutoOffsetReset>(rawValue, ignoreCase: true, out AutoOffsetReset parsed))
        {
            autoOffsetReset = parsed;
        }
        else
        {
            autoOffsetReset = section.Get<AutoOffsetReset>();
        }

        if (autoOffsetReset == AutoOffsetReset.ByDuration)
        {
            IConfigurationSection durationSection = configuration.GetSection(durationKey);
            if (!durationSection.Exists())
            {
                throw new InvalidOperationException(
                    $"{durationKey} is required when {policyKey} is {nameof(AutoOffsetReset.ByDuration)}.");
            }

            duration = ParseDuration(durationSection.Value, durationKey);
        }

        return true;
    }

    private static TimeSpan ParseDuration(string? value, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"{key} must specify a duration.");
        }

        value = value.Trim();
        if (TryParseHoursMinutesSeconds(value, out TimeSpan hoursMinutesSeconds))
        {
            AutoOffsetResetStrategy.ValidateDuration(hoursMinutesSeconds);
            return hoursMinutesSeconds;
        }

        if (TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out TimeSpan timeSpan))
        {
            AutoOffsetResetStrategy.ValidateDuration(timeSpan);
            return timeSpan;
        }

        try
        {
            var duration = XmlConvert.ToTimeSpan(value);
            AutoOffsetResetStrategy.ValidateDuration(duration);
            return duration;
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException(
                $"{key} must be a TimeSpan or ISO-8601 duration such as 'PT24H'.",
                ex);
        }
    }

    private static bool TryParseHoursMinutesSeconds(string value, out TimeSpan duration)
    {
        duration = default;

        string[] parts = value.Split(':');
        if (parts.Length != 3 ||
            parts[0].Contains('.', StringComparison.Ordinal) ||
            parts[0].Contains(',', StringComparison.Ordinal))
        {
            return false;
        }

        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int hours) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int minutes) ||
            !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) ||
            (uint)minutes > 59 ||
            (uint)seconds > 59)
        {
            return false;
        }

        duration = new TimeSpan(hours, minutes, seconds);
        return true;
    }
}
