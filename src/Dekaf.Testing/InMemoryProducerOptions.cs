using Dekaf.Producer;

namespace Dekaf.Testing;

/// <summary>
/// Options for <see cref="InMemoryProducer{TKey,TValue}"/>.
/// </summary>
public sealed class InMemoryProducerOptions
{
    private readonly int _maxRequestSize = ProduceRequestSizeCalculator.DefaultMaxRequestSize;

    /// <summary>
    /// Identity shared by replacement producers. A producer that initializes transactions fences the
    /// producer that used the same identity before, and can recover its prepared transaction.
    /// When null, the producer has a private identity: it cannot fence another producer or recover its transaction.
    /// </summary>
    public string? TransactionalId
    {
        get; init;
    }

    /// <summary>
    /// Largest produce request in bytes, as <see cref="ProducerOptions.MaxRequestSize"/> of the real producer.
    /// A record that needs a larger request fails with <see cref="Protocol.ErrorCode.MessageTooLarge"/>.
    /// Must be positive. The default is 1048576.
    /// </summary>
    /// <remarks>
    /// The topic's <c>max.message.bytes</c> also limits the size of a record, to 1048588 bytes by default.
    /// To produce larger records, raise both.
    /// </remarks>
    public int MaxRequestSize
    {
        get
        {
            return _maxRequestSize;
        }
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _maxRequestSize = value;
        }
    }
}
