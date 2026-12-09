namespace Dekaf.Testing;

/// <summary>
/// Options for <see cref="InMemoryProducer{TKey,TValue}"/>.
/// </summary>
public sealed class InMemoryProducerOptions
{
    /// <summary>
    /// Identity shared by replacement producers. A producer that initializes transactions fences the
    /// producer that used the same identity before, and can recover its prepared transaction.
    /// When null, the producer has a private identity: it cannot fence another producer or recover its transaction.
    /// </summary>
    public string? TransactionalId
    {
        get; init;
    }
}
