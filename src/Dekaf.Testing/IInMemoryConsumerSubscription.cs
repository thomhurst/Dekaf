namespace Dekaf.Testing;

/// <summary>Subscribes an in-memory consumer whose key and value types are not known statically.</summary>
internal interface IInMemoryConsumerSubscription
{
    void Subscribe(params string[] topics);

    void SubscribePattern(string pattern);
}
