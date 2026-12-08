using Dekaf.Consumer;
using Dekaf.Protocol.Messages;
using Dekaf.Retry;

namespace Dekaf.Internal;

/// <summary>Provides consumer configuration without constructing a network client.</summary>
internal interface IConsumerConfigurationRegistration
{
    ConsumerRegistrationConfiguration GetConfiguration(IServiceProvider provider);
}

/// <summary>The consumer settings and subscription that an in-memory replacement can keep.</summary>
internal sealed class ConsumerRegistrationConfiguration
{
    public required string? GroupId
    {
        get; init;
    }

    public required string? GroupInstanceId
    {
        get; init;
    }

    public required AutoOffsetReset AutoOffsetReset
    {
        get; init;
    }

    public required TimeSpan? AutoOffsetResetDuration
    {
        get; init;
    }

    public required OffsetCommitMode OffsetCommitMode
    {
        get; init;
    }

    public required bool EnableAutoOffsetStore
    {
        get; init;
    }

    public required OffsetStoreTiming OffsetStoreTiming
    {
        get; init;
    }

    public required IsolationLevel IsolationLevel
    {
        get; init;
    }

    public required IRetryPolicy? RetryPolicy
    {
        get; init;
    }

    /// <summary>The configured listener, then the additive listeners, in callback order.</summary>
    public required IReadOnlyList<IRebalanceListener> RebalanceListeners
    {
        get; init;
    }

    public required string[] Topics
    {
        get; init;
    }

    public required string? TopicPattern
    {
        get; init;
    }
}
