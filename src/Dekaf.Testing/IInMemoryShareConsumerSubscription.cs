namespace Dekaf.Testing;

/// <summary>Subscribes an in-memory share consumer whose key and value types are not known statically.</summary>
internal interface IInMemoryShareConsumerSubscription
{
    void Subscribe(string[] topics);
}
