using Dekaf.Errors;
using Dekaf.Protocol;

namespace Dekaf.Tests.Unit.Errors;

/// <summary>
/// <see cref="KafkaException.IsFatal"/> (Confluent's <c>Error.IsFatal</c>, #4799): only an
/// exception that leaves its client instance unusable is fatal. A non-retriable error that fails
/// one call is not.
/// </summary>
public class KafkaExceptionIsFatalTests
{
    [Test]
    public async Task FatalTransactionException_IsFatal_FromEveryConstructor()
    {
        FatalTransactionException[] exceptions =
        [
            new(),
            new("fenced"),
            new("fenced", new InvalidOperationException("inner")),
            new(ErrorCode.ProducerFenced, "fenced"),
            new(ErrorCode.ProducerFenced, "fenced", new InvalidOperationException("inner")),
        ];

        foreach (FatalTransactionException exception in exceptions)
        {
            await Assert.That(exception.IsFatal).IsTrue();
        }
    }

    [Test]
    public async Task NonRetriableErrorsThatFailOneCall_AreNotFatal()
    {
        KafkaException[] exceptions =
        [
            new ProduceException(ErrorCode.MessageTooLarge, "too large"),
            KafkaException.FromErrorCode(ErrorCode.TopicAuthorizationFailed, "not authorized"),
            KafkaException.FromErrorCode(ErrorCode.SaslAuthenticationFailed, "bad credentials"),
            new AbortableTransactionException(ErrorCode.InvalidTxnState, "abort"),
            new BrokerVersionException("too old"),
            new KafkaException(ErrorCode.UnknownServerError, "unknown"),
        ];

        foreach (KafkaException exception in exceptions)
        {
            await Assert.That(exception.IsRetriable).IsFalse();
            await Assert.That(exception.IsFatal).IsFalse();
        }
    }

    [Test]
    public async Task MarkFatal_SetsIsFatal()
    {
        var exception = new AuthorizationException(ErrorCode.TopicAuthorizationFailed, "not authorized");

        exception.MarkFatal();

        await Assert.That(exception.IsFatal).IsTrue();
    }
}
