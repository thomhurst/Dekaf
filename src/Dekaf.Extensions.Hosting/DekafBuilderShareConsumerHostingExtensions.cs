using System.Diagnostics.CodeAnalysis;
using Dekaf.Consumer.DeadLetter;
using Dekaf.Extensions.DependencyInjection;
using Dekaf.Internal;
using Dekaf.ShareConsumer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Dekaf.Extensions.Hosting;

/// <summary>Registers independent hosted share consumers.</summary>
/// <remarks>
/// Each service type and service key pair gets its own consumer, which the hosted service receives directly.
/// Each call also registers the public alias <see cref="IKafkaShareConsumer{TKey, TValue}"/> (keyed by the service
/// key when one is given) with standard dependency injection semantics: when several services share the message
/// types and service key, a single resolution returns the consumer of the last registered service, and
/// enumerating the alias returns every consumer in registration order. To resolve a specific service's consumer,
/// use <see cref="KafkaShareConsumerServiceKey.For{TService}(object?)"/> or give each service a distinct service key.
/// </remarks>
public static class DekafBuilderShareConsumerHostingExtensions
{
    /// <summary>Starts an independent hosted share consumer with unkeyed configuration.</summary>
    public static DekafBuilder AddShareConsumerService<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TService, TKey, TValue>(
        this DekafBuilder builder,
        Action<ShareConsumerBuilder<TKey, TValue>> configure,
        Action<DeadLetterQueueBuilder>? configureDeadLetterQueue = null)
        where TService : KafkaShareConsumerService<TKey, TValue>
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        return Register<TService, TKey, TValue>(builder, null, configureDeadLetterQueue is not null,
            registrationKey => builder.AddShareConsumer<TKey, TValue>(registrationKey, consumer =>
            {
                consumer.WithAcknowledgementMode(ShareAcknowledgementMode.Explicit);
                configure(consumer);
            }, configureDeadLetterQueue));
    }

    /// <summary>Starts an independent hosted share consumer with unkeyed configuration.</summary>
    public static DekafBuilder AddShareConsumerService<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TService, TKey, TValue>(
        this DekafBuilder builder,
        Action<IServiceProvider, ShareConsumerBuilder<TKey, TValue>> configure,
        Action<DeadLetterQueueBuilder>? configureDeadLetterQueue = null)
        where TService : KafkaShareConsumerService<TKey, TValue>
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        return Register<TService, TKey, TValue>(builder, null, configureDeadLetterQueue is not null,
            registrationKey => builder.AddShareConsumer<TKey, TValue>(registrationKey, (provider, consumer) =>
            {
                consumer.WithAcknowledgementMode(ShareAcknowledgementMode.Explicit);
                configure(provider, consumer);
            }, configureDeadLetterQueue));
    }

    /// <summary>Starts an independent hosted share consumer with unkeyed configuration.</summary>
    public static DekafBuilder AddShareConsumerService<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TService, TKey, TValue>(
        this DekafBuilder builder,
        ShareConsumerOptions options,
        Action<ShareConsumerBuilder<TKey, TValue>>? configure = null,
        Action<DeadLetterQueueBuilder>? configureDeadLetterQueue = null)
        where TService : KafkaShareConsumerService<TKey, TValue>
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        return Register<TService, TKey, TValue>(builder, null, configureDeadLetterQueue is not null,
            registrationKey => builder.AddShareConsumer<TKey, TValue>(registrationKey, options, configure, configureDeadLetterQueue));
    }

    /// <summary>Starts an independent hosted share consumer with unkeyed configuration.</summary>
    [RequiresDynamicCode(DekafConfigurationBinding.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(DekafConfigurationBinding.RequiresUnreferencedCodeMessage)]
    public static DekafBuilder AddShareConsumerService<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TService, TKey, TValue>(
        this DekafBuilder builder,
        IConfiguration configuration,
        Action<ShareConsumerBuilder<TKey, TValue>>? configure = null,
        Action<DeadLetterQueueBuilder>? configureDeadLetterQueue = null)
        where TService : KafkaShareConsumerService<TKey, TValue>
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configuration);
        return Register<TService, TKey, TValue>(builder, null, configureDeadLetterQueue is not null,
            registrationKey => builder.AddShareConsumer<TKey, TValue>(registrationKey, configuration, configure, configureDeadLetterQueue));
    }

    /// <summary>Starts an independent hosted share consumer from configuration and the service provider.</summary>
    /// <remarks>Configuration is applied first, so <paramref name="configure"/> can override bound values.</remarks>
    [RequiresDynamicCode(DekafConfigurationBinding.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(DekafConfigurationBinding.RequiresUnreferencedCodeMessage)]
    public static DekafBuilder AddShareConsumerServiceFromConfiguration<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TService, TKey, TValue>(
        this DekafBuilder builder,
        IConfiguration configuration,
        Action<IServiceProvider, ShareConsumerBuilder<TKey, TValue>> configure,
        Action<DeadLetterQueueBuilder>? configureDeadLetterQueue = null)
        where TService : KafkaShareConsumerService<TKey, TValue>
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(configure);
        return Register<TService, TKey, TValue>(builder, null, configureDeadLetterQueue is not null,
            registrationKey => builder.AddShareConsumer<TKey, TValue>(registrationKey,
                ExplicitAcknowledgementFrom(configuration, configure), configureDeadLetterQueue));
    }

    /// <summary>Starts an independent hosted share consumer with keyed configuration.</summary>
    public static DekafBuilder AddShareConsumerService<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TService, TKey, TValue>(
        this DekafBuilder builder,
        object serviceKey,
        Action<ShareConsumerBuilder<TKey, TValue>> configure,
        Action<DeadLetterQueueBuilder>? configureDeadLetterQueue = null)
        where TService : KafkaShareConsumerService<TKey, TValue>
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(serviceKey);
        ArgumentNullException.ThrowIfNull(configure);
        return Register<TService, TKey, TValue>(builder, serviceKey, configureDeadLetterQueue is not null,
            registrationKey => builder.AddShareConsumer<TKey, TValue>(registrationKey, consumer =>
            {
                consumer.WithAcknowledgementMode(ShareAcknowledgementMode.Explicit);
                configure(consumer);
            }, configureDeadLetterQueue));
    }

    /// <summary>Starts an independent hosted share consumer with keyed configuration.</summary>
    public static DekafBuilder AddShareConsumerService<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TService, TKey, TValue>(
        this DekafBuilder builder,
        object serviceKey,
        Action<IServiceProvider, ShareConsumerBuilder<TKey, TValue>> configure,
        Action<DeadLetterQueueBuilder>? configureDeadLetterQueue = null)
        where TService : KafkaShareConsumerService<TKey, TValue>
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(serviceKey);
        ArgumentNullException.ThrowIfNull(configure);
        return Register<TService, TKey, TValue>(builder, serviceKey, configureDeadLetterQueue is not null,
            registrationKey => builder.AddShareConsumer<TKey, TValue>(registrationKey, (provider, consumer) =>
            {
                consumer.WithAcknowledgementMode(ShareAcknowledgementMode.Explicit);
                configure(provider, consumer);
            }, configureDeadLetterQueue));
    }

    /// <summary>Starts an independent hosted share consumer with keyed configuration.</summary>
    public static DekafBuilder AddShareConsumerService<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TService, TKey, TValue>(
        this DekafBuilder builder,
        object serviceKey,
        ShareConsumerOptions options,
        Action<ShareConsumerBuilder<TKey, TValue>>? configure = null,
        Action<DeadLetterQueueBuilder>? configureDeadLetterQueue = null)
        where TService : KafkaShareConsumerService<TKey, TValue>
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(serviceKey);
        ArgumentNullException.ThrowIfNull(options);
        return Register<TService, TKey, TValue>(builder, serviceKey, configureDeadLetterQueue is not null,
            registrationKey => builder.AddShareConsumer<TKey, TValue>(registrationKey, options, configure, configureDeadLetterQueue));
    }

    /// <summary>Starts an independent hosted share consumer with keyed configuration.</summary>
    [RequiresDynamicCode(DekafConfigurationBinding.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(DekafConfigurationBinding.RequiresUnreferencedCodeMessage)]
    public static DekafBuilder AddShareConsumerService<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TService, TKey, TValue>(
        this DekafBuilder builder,
        object serviceKey,
        IConfiguration configuration,
        Action<ShareConsumerBuilder<TKey, TValue>>? configure = null,
        Action<DeadLetterQueueBuilder>? configureDeadLetterQueue = null)
        where TService : KafkaShareConsumerService<TKey, TValue>
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(serviceKey);
        ArgumentNullException.ThrowIfNull(configuration);
        return Register<TService, TKey, TValue>(builder, serviceKey, configureDeadLetterQueue is not null,
            registrationKey => builder.AddShareConsumer<TKey, TValue>(registrationKey, configuration, configure, configureDeadLetterQueue));
    }

    /// <summary>Starts an independent hosted share consumer with keyed configuration from configuration and the service provider.</summary>
    /// <remarks>Configuration is applied first, so <paramref name="configure"/> can override bound values.</remarks>
    [RequiresDynamicCode(DekafConfigurationBinding.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(DekafConfigurationBinding.RequiresUnreferencedCodeMessage)]
    public static DekafBuilder AddShareConsumerServiceFromConfiguration<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TService, TKey, TValue>(
        this DekafBuilder builder,
        object serviceKey,
        IConfiguration configuration,
        Action<IServiceProvider, ShareConsumerBuilder<TKey, TValue>> configure,
        Action<DeadLetterQueueBuilder>? configureDeadLetterQueue = null)
        where TService : KafkaShareConsumerService<TKey, TValue>
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(serviceKey);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(configure);
        return Register<TService, TKey, TValue>(builder, serviceKey, configureDeadLetterQueue is not null,
            registrationKey => builder.AddShareConsumer<TKey, TValue>(registrationKey,
                ExplicitAcknowledgementFrom(configuration, configure), configureDeadLetterQueue));
    }

    // Explicit acknowledgement is the hosted default; configuration and the callback can still override it.
    [RequiresDynamicCode(DekafConfigurationBinding.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(DekafConfigurationBinding.RequiresUnreferencedCodeMessage)]
    private static Action<IServiceProvider, ShareConsumerBuilder<TKey, TValue>> ExplicitAcknowledgementFrom<TKey, TValue>(
        IConfiguration configuration,
        Action<IServiceProvider, ShareConsumerBuilder<TKey, TValue>> configure)
    {
        Action<IServiceProvider, ShareConsumerBuilder<TKey, TValue>> bound = DekafBuilderShareConsumerExtensions.ConfigureFrom(configuration, configure);
        return (provider, consumer) =>
        {
            consumer.WithAcknowledgementMode(ShareAcknowledgementMode.Explicit);
            bound(provider, consumer);
        };
    }

    private static DekafBuilder Register<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TService, TKey, TValue>(
        DekafBuilder builder, object? serviceKey, bool deadLetterConfigured, Action<object> registerConsumer)
        where TService : KafkaShareConsumerService<TKey, TValue>
    {
        var registrationKey = new KafkaShareConsumerServiceKey(typeof(TService), serviceKey);
        if (builder.Services.Any(descriptor => descriptor.IsKeyedService &&
                descriptor.ServiceType == typeof(RegistrationMarker) && Equals(descriptor.ServiceKey, registrationKey)))
        {
            throw new InvalidOperationException($"{typeof(TService).Name} is already registered for this service key. Use distinct service keys.");
        }

        registerConsumer(registrationKey);
        builder.Services.AddKeyedSingleton(registrationKey, RegistrationMarker.Instance);
        // Public aliases support application resolution and follow standard DI semantics: with several services
        // sharing message types and service key, the last registration wins single resolution and enumeration
        // returns all of them. Hosted factories always use the per-service KafkaShareConsumerServiceKey, so another
        // service with the same message types cannot replace their wiring.
        builder.Services.Add(serviceKey is null
            ? new ShareConsumerAliasDescriptor<TKey, TValue>(registrationKey)
            : new ShareConsumerAliasDescriptor<TKey, TValue>(serviceKey, registrationKey));

        // The service initializes its consumer with restart-on-transient-failure, so keep it out of
        // eager startup initialization, which would fault the host instead.
        builder.Services.AddSingleton(provider => new HostedServiceOwnedClient(
            provider.GetRequiredKeyedService<IKafkaShareConsumer<TKey, TValue>>(registrationKey)));

        builder.Services.AddSingleton<IHostedService>(provider =>
        {
            IKafkaShareConsumer<TKey, TValue> consumer = provider.GetRequiredKeyedService<IKafkaShareConsumer<TKey, TValue>>(registrationKey);
            DeadLetterOptions? options = deadLetterConfigured
                ? provider.GetRequiredKeyedService<DeadLetterOptions>(
                    DekafBuilderShareConsumerExtensions.DeadLetterOptionsKey<TKey, TValue>(registrationKey))
                : null;
            if (options is not null && !typeof(TService).GetConstructors().Any(static constructor =>
                    constructor.GetParameters().Any(static parameter => parameter.ParameterType == typeof(DeadLetterOptions))))
            {
                throw new InvalidOperationException("The hosted service constructor must accept and forward DeadLetterOptions to base(...).");
            }

            object[] arguments = options is null ? [consumer] : [consumer, options];
            TService service = ActivatorUtilities.CreateInstance<TService>(provider, arguments);
            if (!ReferenceEquals(service.ConfiguredDeadLetterOptions, options))
            {
                throw new InvalidOperationException("The hosted service must forward the matching DeadLetterOptions to base(...).");
            }

            return service;
        });
        return builder;
    }

    private sealed class ShareConsumerAliasDescriptor<TKey, TValue> : ServiceDescriptor, IKafkaClientAliasRegistration
    {
        public object TargetServiceKey
        {
            get;
        }

        public ShareConsumerAliasDescriptor(object registrationKey)
            : base(typeof(IKafkaShareConsumer<TKey, TValue>), provider =>
                provider.GetRequiredKeyedService<IKafkaShareConsumer<TKey, TValue>>(registrationKey), ServiceLifetime.Singleton)
        {
            TargetServiceKey = registrationKey;
        }

        public ShareConsumerAliasDescriptor(object serviceKey, object registrationKey)
            : base(typeof(IKafkaShareConsumer<TKey, TValue>), serviceKey, (provider, _) =>
                provider.GetRequiredKeyedService<IKafkaShareConsumer<TKey, TValue>>(registrationKey), ServiceLifetime.Singleton)
        {
            TargetServiceKey = registrationKey;
        }
    }

    private sealed class RegistrationMarker
    {
        internal static readonly RegistrationMarker Instance = new();
    }
}
