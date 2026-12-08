using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Internal;
using Dekaf.Producer;
using Dekaf.ShareConsumer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Dekaf.Testing;

/// <summary>
/// Dependency injection helpers for in-memory Dekaf test doubles.
/// </summary>
public static class ServiceCollectionExtensions
{
    // Identifies that the test registered no options of its own, so configured consumer settings apply.
    private static readonly InMemoryConsumerOptions s_defaultConsumerOptions = new();

    /// <summary>
    /// Replaces Dekaf client registrations with in-memory test doubles backed by one shared cluster,
    /// preserving their service keys, lifetimes and hosted aliases. Singleton open-generic fallbacks
    /// are added only for client families with no unkeyed registrations, to avoid duplicate clients
    /// when enumerating services. Register all required unkeyed types before calling this method.
    /// </summary>
    /// <remarks>
    /// Consumers registered with <c>AddConsumer</c> or <c>AddConsumerService</c> keep their subscription
    /// and the settings that <see cref="InMemoryConsumerOptions"/> also has. A registered
    /// <see cref="InMemoryConsumerOptions"/> replaces both for every consumer.
    /// <para/>
    /// Native AOT supports fallbacks, open-generic registrations and admin clients. Replacing an
    /// existing closed-generic client registration requires dynamic code and is not supported.
    /// </remarks>
    /// <exception cref="PlatformNotSupportedException">
    /// A closed-generic client registration requires replacement, but dynamic code is unavailable.
    /// </exception>
    public static IServiceCollection AddDekafInMemory(
        this IServiceCollection services,
        Action<InMemoryKafkaClusterOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = new InMemoryKafkaClusterOptions();
        configure?.Invoke(options);

        ReplaceDekafClientRegistrations(services);

        services.AddSingleton(options);
        services.TryAddSingleton(new InMemoryProducerOptions());
        services.TryAddSingleton(s_defaultConsumerOptions);
        services.TryAddSingleton(new InMemoryShareConsumerOptions());
        services.AddSingleton<InMemoryKafkaCluster>();
        AddFallback(services, typeof(IKafkaProducer<,>), typeof(InMemoryProducer<,>));
        AddFallback(services, typeof(IKafkaConsumer<,>), typeof(InMemoryConsumer<,>));
        AddFallback(services, typeof(IKafkaShareConsumer<,>), typeof(InMemoryShareConsumer<,>));
        services.TryAddSingleton<IAdminClient, InMemoryAdminClient>();

        return services;
    }

    private static void AddFallback(IServiceCollection services, Type serviceType,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type implementationType)
    {
        foreach (ServiceDescriptor descriptor in services)
        {
            if (!descriptor.IsKeyedService && descriptor.ServiceType.IsGenericType &&
                descriptor.ServiceType.GetGenericTypeDefinition() == serviceType)
            {
                return;
            }
        }

        services.AddSingleton(serviceType, implementationType);
    }

    private static void ReplaceDekafClientRegistrations(IServiceCollection services)
    {
        for (int i = services.Count - 1; i >= 0; i--)
        {
            ServiceDescriptor descriptor = services[i];
            // In-memory clients need no eager broker initialization.
            if (descriptor.ServiceType == typeof(IInitializableKafkaClient))
            {
                services.RemoveAt(i);
                continue;
            }

            // Hosted aliases must keep forwarding to the replaced private keyed client.
            // A repeated call must keep the configuration that the first call preserved.
            if (descriptor is IKafkaClientAliasRegistration or ConfiguredClientDescriptor)
            {
                continue;
            }

            Type? implementationType = GetInMemoryImplementationType(descriptor.ServiceType);
            if (implementationType is null)
            {
                continue;
            }

            Func<IServiceProvider, object>? factory = descriptor switch
            {
                IConsumerConfigurationRegistration registration =>
                    provider => CreateConsumer(provider, implementationType, registration),
                IShareConsumerConfigurationRegistration registration =>
                    provider => CreateShareConsumer(provider, implementationType, registration),
                _ => null
            };
            if (factory is not null)
            {
                services[i] = descriptor.IsKeyedService
                    ? new ConfiguredClientDescriptor(descriptor.ServiceType, descriptor.ServiceKey, factory, descriptor.Lifetime)
                    : new ConfiguredClientDescriptor(descriptor.ServiceType, factory, descriptor.Lifetime);
                continue;
            }

            services[i] = descriptor.IsKeyedService
                ? ServiceDescriptor.DescribeKeyed(descriptor.ServiceType, descriptor.ServiceKey, implementationType, descriptor.Lifetime)
                : ServiceDescriptor.Describe(descriptor.ServiceType, implementationType, descriptor.Lifetime);
        }
    }

    private static object CreateConsumer(IServiceProvider provider,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type implementationType,
        IConsumerConfigurationRegistration registration)
    {
        InMemoryConsumerOptions registeredOptions = provider.GetRequiredService<InMemoryConsumerOptions>();
        if (!ReferenceEquals(registeredOptions, s_defaultConsumerOptions))
        {
            return ActivatorUtilities.CreateInstance(provider, implementationType, registeredOptions);
        }

        ConsumerRegistrationConfiguration configuration = registration.GetConfiguration(provider);
        var options = new InMemoryConsumerOptions
        {
            GroupId = configuration.GroupId,
            GroupInstanceId = configuration.GroupInstanceId,
            AutoOffsetReset = configuration.AutoOffsetReset,
            AutoOffsetResetDuration = configuration.AutoOffsetResetDuration,
            OffsetCommitMode = configuration.OffsetCommitMode,
            EnableAutoOffsetStore = configuration.EnableAutoOffsetStore,
            OffsetStoreTiming = configuration.OffsetStoreTiming,
            IsolationLevel = configuration.IsolationLevel,
            RetryPolicy = configuration.RetryPolicy,
            RebalanceListener = configuration.RebalanceListeners.Count == 0
                ? null
                : new CompositeRebalanceListener(configuration.RebalanceListeners)
        };
        object consumer = ActivatorUtilities.CreateInstance(provider, implementationType, options);
        var subscriber = (IInMemoryConsumerSubscription)consumer;
        if (configuration.TopicPattern is not null)
        {
            subscriber.SubscribePattern(configuration.TopicPattern);
        }
        else if (configuration.Topics.Length > 0)
        {
            subscriber.Subscribe(configuration.Topics);
        }

        return consumer;
    }

    private static object CreateShareConsumer(IServiceProvider provider,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type implementationType,
        IShareConsumerConfigurationRegistration registration)
    {
        ShareConsumerOptions options = registration.GetOptions(provider);
        var inMemoryOptions = new InMemoryShareConsumerOptions
        {
            GroupId = options.GroupId,
            MemberId = provider.GetRequiredService<InMemoryShareConsumerOptions>().MemberId,
            AutoOffsetReset = options.AutoOffsetReset,
            AutoOffsetResetDuration = options.AutoOffsetResetDuration,
            MaxPollRecords = options.MaxPollRecords,
            AcknowledgementMode = options.AcknowledgementMode,
            DeadLetterQueueTopic = options.DeadLetterQueueTopic,
            DeadLetterQueueCopyRecord = options.DeadLetterQueueCopyRecord ?? false,
            RetryPolicy = options.RetryPolicy
        };
        object consumer = ActivatorUtilities.CreateInstance(provider, implementationType, inMemoryOptions);
        string[] topics = registration.GetTopics(provider);
        if (topics.Length > 0)
        {
            ((IInMemoryShareConsumerSubscription)consumer).Subscribe(topics);
        }

        return consumer;
    }

    [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    private static Type? GetInMemoryImplementationType(Type serviceType)
    {
        if (serviceType == typeof(IAdminClient))
        {
            return typeof(InMemoryAdminClient);
        }

        if (!serviceType.IsGenericType)
        {
            return null;
        }

        Type definition = serviceType.GetGenericTypeDefinition();
        Type implementationType;
        if (definition == typeof(IKafkaProducer<,>))
        {
            implementationType = typeof(InMemoryProducer<,>);
        }
        else if (definition == typeof(IKafkaConsumer<,>))
        {
            implementationType = typeof(InMemoryConsumer<,>);
        }
        else if (definition == typeof(IKafkaShareConsumer<,>))
        {
            implementationType = typeof(InMemoryShareConsumer<,>);
        }
        else
        {
            return null;
        }

        if (serviceType.IsGenericTypeDefinition)
        {
            return implementationType;
        }

        if (RuntimeFeature.IsDynamicCodeSupported)
        {
            return implementationType.MakeGenericType(serviceType.GetGenericArguments());
        }

        throw new PlatformNotSupportedException(
            "Replacing closed generic Dekaf client registrations requires dynamic code. " +
            "For Native AOT, use open-generic in-memory registrations or AddDekafInMemory without existing closed generic clients.");
    }

    /// <summary>A replaced client that keeps the configuration of the client it replaced.</summary>
    private sealed class ConfiguredClientDescriptor : ServiceDescriptor
    {
        public ConfiguredClientDescriptor(Type serviceType, Func<IServiceProvider, object> factory, ServiceLifetime lifetime)
            : base(serviceType, factory, lifetime)
        {
        }

        public ConfiguredClientDescriptor(Type serviceType, object? serviceKey,
            Func<IServiceProvider, object> factory, ServiceLifetime lifetime)
            : base(serviceType, serviceKey, (provider, _) => factory(provider), lifetime)
        {
        }
    }
}
