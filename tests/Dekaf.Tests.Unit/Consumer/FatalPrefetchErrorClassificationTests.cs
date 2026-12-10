using System.Net.Sockets;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Protocol;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// Tests for <see cref="KafkaConsumer{TKey,TValue}.IsFatalPrefetchError"/> which classifies
/// exceptions as fatal (propagate to pipeline runner) or transient (suppress and retry).
/// </summary>
public class FatalPrefetchErrorClassificationTests
{
    [Test]
    public async Task PrefetchLoopFailureLevel_FatalErrorPropagatedToConsumer_IsDebug()
    {
        var ex = new AuthorizationException(ErrorCode.TopicAuthorizationFailed, "Topic authorization failed");
        await Assert.That(KafkaConsumer<string, string>.GetPrefetchLoopFailureLevel(ex))
            .IsEqualTo(Microsoft.Extensions.Logging.LogLevel.Debug);
    }

    [Test]
    public async Task PrefetchLoopFailureLevel_RecoverableError_IsWarning()
    {
        var ex = new IOException("Connection reset");
        await Assert.That(KafkaConsumer<string, string>.GetPrefetchLoopFailureLevel(ex))
            .IsEqualTo(Microsoft.Extensions.Logging.LogLevel.Warning);
    }

    [Test]
    [Arguments(true, 1, Microsoft.Extensions.Logging.LogLevel.Debug)]
    [Arguments(false, 3, Microsoft.Extensions.Logging.LogLevel.Error)]
    public async Task PrefetchFromBrokerFailureLevel_ParseFailure_LogsTerminalFailureOnlyThroughFatalError(
        bool isTerminal, int consecutiveFailures, Microsoft.Extensions.Logging.LogLevel expected)
    {
        // The terminal attempt is reported at Error by the fatal ConsumeException that wraps it, so
        // logging the inner failure at Error too would repeat its stack trace.
        var ex = new InvalidDataException("Malformed record batch");
        var decision = new PrefetchFailureDecision(DelayMs: 100, isTerminal, Count: consecutiveFailures, consecutiveFailures);

        await Assert.That(KafkaConsumer<string, string>.GetPrefetchFromBrokerFailureLevel(ex, deterministic: true, decision))
            .IsEqualTo(expected);
    }

    [Test]
    [Arguments(1, Microsoft.Extensions.Logging.LogLevel.Information)]
    [Arguments(2, Microsoft.Extensions.Logging.LogLevel.Warning)]
    public async Task PrefetchFromBrokerFailureLevel_LostConnection_WarnsOnlyOnRepeat(
        int consecutiveFailures, Microsoft.Extensions.Logging.LogLevel expected)
    {
        var ex = new IOException("Connection reset");
        var decision = new PrefetchFailureDecision(DelayMs: 100, IsTerminal: false, Count: consecutiveFailures, consecutiveFailures);

        await Assert.That(KafkaConsumer<string, string>.GetPrefetchFromBrokerFailureLevel(ex, deterministic: false, decision))
            .IsEqualTo(expected);
    }

    [Test]
    public async Task PrefetchFromBrokerFailureLevel_NonConnectionFailure_IsError()
    {
        var ex = new InvalidOperationException("unexpected");
        var decision = new PrefetchFailureDecision(DelayMs: 100, IsTerminal: false, Count: 1, ConsecutiveFailures: 1);

        await Assert.That(KafkaConsumer<string, string>.GetPrefetchFromBrokerFailureLevel(ex, deterministic: false, decision))
            .IsEqualTo(Microsoft.Extensions.Logging.LogLevel.Error);
    }

    #region Fatal errors — should return true

    [Test]
    public async Task AuthenticationException_IsFatal()
    {
        var ex = new AuthenticationException("SASL handshake failed");
        await Assert.That(KafkaConsumer<string, string>.IsFatalPrefetchError(ex)).IsTrue();
    }

    [Test]
    public async Task RetriableAuthorizationException_IsNotFatal()
    {
        // A group join refused for a subscribed topic: the consumer keeps retrying it (#4881).
        var ex = new AuthorizationException(ErrorCode.TopicAuthorizationFailed, "Topic authorization failed", isRetriable: true);
        await Assert.That(KafkaConsumer<string, string>.IsFatalPrefetchError(ex)).IsFalse();
    }

    [Test]
    public async Task AuthorizationException_IsFatal()
    {
        var ex = new AuthorizationException("Topic authorization failed");
        await Assert.That(KafkaConsumer<string, string>.IsFatalPrefetchError(ex)).IsTrue();
    }

    [Test]
    public async Task AuthenticationException_WithoutErrorCode_IsFatal()
    {
        // Auth* exceptions may lack ErrorCode — the classifier must still catch them
        var ex = new AuthenticationException("no error code");
        await Assert.That(ex.ErrorCode).IsNull();
        await Assert.That(KafkaConsumer<string, string>.IsFatalPrefetchError(ex)).IsTrue();
    }

    [Test]
    public async Task AuthorizationException_WithoutErrorCode_IsFatal()
    {
        var ex = new AuthorizationException("no error code");
        await Assert.That(ex.ErrorCode).IsNull();
        await Assert.That(KafkaConsumer<string, string>.IsFatalPrefetchError(ex)).IsTrue();
    }

    [Test]
    public async Task KafkaException_OffsetOutOfRange_IsFatal()
    {
        // OffsetOutOfRange with AutoOffsetReset.None — non-retriable protocol error
        var ex = new KafkaException(ErrorCode.OffsetOutOfRange, "OffsetOutOfRange for topic-0");
        await Assert.That(KafkaConsumer<string, string>.IsFatalPrefetchError(ex)).IsTrue();
    }

    [Test]
    public async Task KafkaException_NonRetriableWithErrorCode_IsFatal()
    {
        // Any non-retriable protocol error with an ErrorCode should be fatal
        var ex = new KafkaException(ErrorCode.UnknownServerError, "unknown error");
        await Assert.That(ex.IsRetriable).IsFalse();
        await Assert.That(KafkaConsumer<string, string>.IsFatalPrefetchError(ex)).IsTrue();
    }

    [Test]
    public async Task ConsumeException_NonRetriableCorruptMessage_IsFatal()
    {
        var ex = new ConsumeException(ErrorCode.CorruptMessage, "stuck fetch position", isRetriable: false);

        await Assert.That(ex.IsRetriable).IsFalse();
        await Assert.That(KafkaConsumer<string, string>.IsFatalPrefetchError(ex)).IsTrue();
    }

    [Test]
    public async Task ConsumeException_NonRetriableCorruption_IsFatalAndPreservesCause()
    {
        var cause = new InvalidDataException("invalid compressed payload");
        var ex = new ConsumeException(
            ErrorCode.CorruptMessage,
            "repeated deterministic fetch failure",
            isRetriable: false,
            cause);

        await Assert.That(KafkaConsumer<string, string>.IsFatalPrefetchError(ex)).IsTrue();
        await Assert.That(ex.InnerException).IsSameReferenceAs(cause);
    }

    #endregion

    #region Transient errors — should return false

    [Test]
    public async Task KafkaException_WithoutErrorCode_IsTransient()
    {
        // Networking-layer exceptions (connection timeouts, broker unavailable) have no ErrorCode.
        // This is the critical case — these are transient but have IsRetriable == false.
        var ex = new KafkaException("Flush timeout after 5000ms");
        await Assert.That(ex.ErrorCode).IsNull();
        await Assert.That(ex.IsRetriable).IsFalse();
        await Assert.That(KafkaConsumer<string, string>.IsFatalPrefetchError(ex)).IsFalse();
    }

    [Test]
    public async Task KafkaException_RetriableWithErrorCode_IsTransient()
    {
        // Retriable protocol errors (e.g., NotLeaderOrFollower) are transient
        var ex = new KafkaException(ErrorCode.NotLeaderOrFollower, "leader changed");
        await Assert.That(ex.IsRetriable).IsTrue();
        await Assert.That(KafkaConsumer<string, string>.IsFatalPrefetchError(ex)).IsFalse();
    }

    [Test]
    public async Task TemporaryTokenEndpointFailure_IsTransient()
    {
        var ex = AuthenticationException.FromTemporaryTokenEndpointFailure("status ServiceUnavailable");
        await Assert.That(KafkaConsumer<string, string>.IsFatalPrefetchError(ex)).IsFalse();
        await Assert.That(KafkaConsumer<string, string>.IsFatalFilterRefreshError(ex)).IsFalse();
    }

    [Test]
    public async Task IOException_IsTransient()
    {
        var ex = new IOException("connection reset");
        await Assert.That(KafkaConsumer<string, string>.IsFatalPrefetchError(ex)).IsFalse();
    }

    [Test]
    public async Task SocketException_IsTransient()
    {
        var ex = new SocketException((int)SocketError.ConnectionRefused);
        await Assert.That(KafkaConsumer<string, string>.IsFatalPrefetchError(ex)).IsFalse();
    }

    [Test]
    public async Task OperationCanceledException_IsTransient()
    {
        var ex = new OperationCanceledException();
        await Assert.That(KafkaConsumer<string, string>.IsFatalPrefetchError(ex)).IsFalse();
    }

    #endregion
}
