using System.Diagnostics;
using System.Net.Sockets;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Retry;
using NSubstitute;

namespace Dekaf.Tests.Unit.Retry;

public sealed class RetryHelperTests
{
    [Test]
    [MethodDataSource(nameof(FailureClassifications))]
    public async Task FailureClassification_PreservesBrokerAndRequestPolicies(
        string scenario, Func<Exception> createFailure, bool retryBroker, bool retryRequest)
    {
        Exception failure = createFailure();
        await Assert.That(RetryHelper.IsRetriableBrokerFailure(failure)).IsEqualTo(retryBroker);
        await Assert.That(RetryHelper.IsRetriableRequestFailure(failure)).IsEqualTo(retryRequest);
    }

    public static IEnumerable<(string Scenario, Func<Exception> CreateFailure, bool RetryBroker, bool RetryRequest)> FailureClassifications()
    {
        yield return ("socket", static () => new SocketException((int)SocketError.ConnectionRefused), true, true);
        yield return ("io", static () => new IOException("connection reset"), true, true);
        yield return ("request timeout", static () => new TimeoutException("request timed out"), true, true);
        yield return ("dns", static () => new DnsResolutionException("broker", 9092), true, true);
        yield return ("Kafka timeout", static () => new KafkaTimeoutException("operation timed out"), true, false);
        yield return ("retriable Kafka error", static () => CreateRequestTimeout(), true, true);
        yield return ("fatal Kafka error", static () => new KafkaException(ErrorCode.UnsupportedVersion, "unsupported"), false, false);
        yield return ("unclassified Kafka error", static () => new KafkaException("unknown error"), false, false);
        yield return ("retry override", static () => new KafkaException(ErrorCode.UnknownServerError, "retry", isRetriable: true), true, true);
        yield return ("fatal override", static () => new KafkaException(ErrorCode.RequestTimedOut, "terminal", isRetriable: false), false, false);
        yield return ("authentication", static () => new AuthenticationException("invalid credentials", new IOException("transport")), false, false);
        yield return ("temporary token endpoint failure", static () => AuthenticationException.FromTemporaryTokenEndpointFailure("503"), true, true);
        yield return ("bootstrap deadline", static () => new BootstrapResolutionException(
            ["broker:9092"], TimeSpan.FromSeconds(1), new DnsResolutionException("broker", 9092)), false, false);
        yield return ("cancellation", static () => new OperationCanceledException(), false, false);
        yield return ("task cancellation", static () => new TaskCanceledException(), false, false);
        yield return ("cancellation with transport cause", static () => new OperationCanceledException("cancelled", new IOException("transport")), false, false);
        yield return ("task cancellation with transport cause", static () => new TaskCanceledException("cancelled", new SocketException((int)SocketError.ConnectionReset)), false, false);
        yield return ("wrapped cancellation with transport cause", static () => new InvalidOperationException("wrapper", new OperationCanceledException("cancelled", new TimeoutException("transport"))), false, false);
        yield return ("aggregate cancellation with transport cause", static () => new AggregateException(new OperationCanceledException("cancelled", new IOException("transport"))), false, false);
        yield return ("disposed", static () => new ObjectDisposedException("connection"), false, false);
        yield return ("invalid state", static () => new InvalidOperationException("invalid state"), false, false);
        yield return ("wrapped transport", static () => new InvalidOperationException("wrapper", new IOException("transport")), false, true);
        yield return ("aggregate transport", static () => new AggregateException(new IOException("transport")), false, true);
        yield return ("aggregate fatal", static () => new AggregateException(new AuthenticationException("invalid credentials")), false, false);
    }

    [Test]
    public async Task MetadataRefreshUnavailable_RetriesOriginalOperation()
    {
        await using MetadataManager metadataManager = CreateUnavailableMetadataManager();
        int attempts = 0;

        int result = await RetryHelper.WithRetryAsync(
            () => Interlocked.Increment(ref attempts) == 1
                ? ValueTask.FromException<int>(CreateRequestTimeout())
                : ValueTask.FromResult(42),
            metadataManager,
            CancellationToken.None,
            retryBackoffMs: 0,
            retryBackoffMaxMs: 0,
            maxRetries: 1);

        await Assert.That(result).IsEqualTo(42);
        await Assert.That(attempts).IsEqualTo(2);
    }

    [Test]
    public async Task MetadataRefreshUnavailable_PreservesFinalKafkaFailure()
    {
        await using MetadataManager metadataManager = CreateUnavailableMetadataManager();
        int attempts = 0;

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await RetryHelper.WithRetryAsync<int>(
                () =>
                {
                    Interlocked.Increment(ref attempts);
                    return ValueTask.FromException<int>(CreateRequestTimeout());
                },
                metadataManager,
                CancellationToken.None,
                retryBackoffMs: 0,
                retryBackoffMaxMs: 0,
                maxRetries: 1));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
        await Assert.That(attempts).IsEqualTo(2);
    }

    [Test]
    public async Task TransportFailure_RetriesOriginalOperation()
    {
        await using MetadataManager metadataManager = CreateUnavailableMetadataManager();
        int attempts = 0;

        int result = await RetryHelper.WithRetryAsync(
            () => Interlocked.Increment(ref attempts) == 1
                ? ValueTask.FromException<int>(new IOException("connection reset"))
                : ValueTask.FromResult(42),
            metadataManager,
            CancellationToken.None,
            retryBackoffMs: 0,
            retryBackoffMaxMs: 0,
            maxRetries: 1);

        await Assert.That(result).IsEqualTo(42);
        await Assert.That(attempts).IsEqualTo(2);
    }

    [Test]
    public async Task DnsResolutionFailure_RetriesOriginalOperation()
    {
        await using MetadataManager metadataManager = CreateUnavailableMetadataManager();
        int attempts = 0;

        int result = await RetryHelper.WithRetryAsync(
            () => Interlocked.Increment(ref attempts) == 1
                ? ValueTask.FromException<int>(new DnsResolutionException(
                    "broker",
                    9092,
                    new SocketException((int)SocketError.HostNotFound)))
                : ValueTask.FromResult(42),
            metadataManager,
            CancellationToken.None,
            retryBackoffMs: 0,
            retryBackoffMaxMs: 0,
            maxRetries: 1);

        await Assert.That(result).IsEqualTo(42);
        await Assert.That(attempts).IsEqualTo(2);
    }

    [Test]
    public async Task BootstrapResolutionDeadline_RemainsNonRetriable()
    {
        var exception = new BootstrapResolutionException(
            ["broker:9092"],
            TimeSpan.FromSeconds(1),
            new DnsResolutionException(
                "broker",
                9092,
                new SocketException((int)SocketError.HostNotFound)));

        await Assert.That(RetryHelper.IsRetriableRequestFailure(exception)).IsFalse();
    }

    [Test]
    public async Task CountMode_OperationCancellationWithTransportCause_IsNotRetried()
    {
        // The operation's own token was cancelled while the retry loop's token stays live; the
        // transport cause it carries must not turn the cancellation into a retry.
        await using MetadataManager metadataManager = CreateUnavailableMetadataManager();
        int attempts = 0;
        int retries = 0;

        OperationCanceledException? exception = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await RetryHelper.WithRetryAsync(
                () =>
                {
                    Interlocked.Increment(ref attempts);
                    return ValueTask.FromException<int>(
                        new OperationCanceledException("cancelled", new IOException("transport")));
                },
                metadataManager,
                CancellationToken.None,
                retryBackoffMs: 0,
                retryBackoffMaxMs: 0,
                onRetry: _ =>
                {
                    Interlocked.Increment(ref retries);
                    return ValueTask.CompletedTask;
                },
                maxRetries: 3));

        await Assert.That(exception!.InnerException).IsTypeOf<IOException>();
        await Assert.That(attempts).IsEqualTo(1);
        await Assert.That(retries).IsEqualTo(0);
    }

    [Test]
    public async Task CancellationDuringBackoff_StopsRetrying()
    {
        await using MetadataManager metadataManager = CreateUnavailableMetadataManager();
        using var cancellation = new CancellationTokenSource();
        int attempts = 0;

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await RetryHelper.WithRetryAsync(
                () =>
                {
                    Interlocked.Increment(ref attempts);
                    return ValueTask.FromException(CreateRequestTimeout());
                },
                metadataManager,
                cancellation.Token,
                retryBackoffMs: 1000,
                retryBackoffMaxMs: 1000,
                onRetry: _ =>
                {
                    cancellation.Cancel();
                    return ValueTask.CompletedTask;
                },
                maxRetries: 3));

        await Assert.That(attempts).IsEqualTo(1);
    }

    [Test]
    public async Task DeadlineMode_TransportFailuresBeyondMaxRetries_KeepRetryingUntilTheBrokerReturns()
    {
        // A killed broker stays in cluster metadata for seconds; the count-bounded mode burns its
        // three retries inside that window and surfaces the raw SocketException.
        await using MetadataManager metadataManager = CreateUnavailableMetadataManager();
        int attempts = 0;

        int result = await RetryHelper.WithRetryAsync(
            () => Interlocked.Increment(ref attempts) <= 10
                ? ValueTask.FromException<int>(new SocketException((int)SocketError.ConnectionRefused))
                : ValueTask.FromResult(42),
            metadataManager,
            CancellationToken.None,
            retryBackoffMs: 0,
            retryBackoffMaxMs: 0,
            deadline: new RetryDeadline("TestOperation", TimeSpan.FromSeconds(30)));

        await Assert.That(result).IsEqualTo(42);
        await Assert.That(attempts).IsEqualTo(11);
    }

    [Test]
    public async Task CountMode_TransportFailuresBeyondMaxRetries_StillSurfaceTheRawFailure()
    {
        // The count-bounded mode is unchanged: AdminClient retries are not idempotent.
        await using MetadataManager metadataManager = CreateUnavailableMetadataManager();
        int attempts = 0;

        await Assert.ThrowsAsync<SocketException>(async () =>
            await RetryHelper.WithRetryAsync<int>(
                () =>
                {
                    Interlocked.Increment(ref attempts);
                    return ValueTask.FromException<int>(new SocketException((int)SocketError.ConnectionRefused));
                },
                metadataManager,
                CancellationToken.None,
                retryBackoffMs: 0,
                retryBackoffMaxMs: 0));

        await Assert.That(attempts).IsEqualTo(RetryHelper.MaxRetries + 1);
    }

    [Test]
    public async Task DeadlineMode_BudgetExhausted_ThrowsTypedTimeoutWithTheTransportCause()
    {
        await using MetadataManager metadataManager = CreateUnavailableMetadataManager();
        var failure = new SocketException((int)SocketError.ConnectionRefused);

        KafkaTimeoutException? exception = await Assert.ThrowsAsync<KafkaTimeoutException>(async () =>
            await RetryHelper.WithRetryAsync<int>(
                () => ValueTask.FromException<int>(failure),
                metadataManager,
                CancellationToken.None,
                retryBackoffMs: 5,
                retryBackoffMaxMs: 5,
                deadline: new RetryDeadline("TestOperation", TimeSpan.FromMilliseconds(100))));

        await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Api);
        await Assert.That(exception.InnerException).IsSameReferenceAs(failure);
        await Assert.That(exception.Message).Contains("TestOperation");
    }

    [Test]
    public async Task DeadlineMode_BudgetExhaustedByNetworkException_ThrowsTypedTimeoutWithTheCause()
    {
        // NETWORK_EXCEPTION is a transport failure reported as a Kafka error. Retried until the
        // budget, it must end as the API timeout like a socket failure, not escape as itself.
        await using MetadataManager metadataManager = CreateUnavailableMetadataManager();
        var failure = new KafkaException(
            ErrorCode.NetworkException, "Connection closed by the broker (EOF).", isRetriable: true);

        KafkaTimeoutException? exception = await Assert.ThrowsAsync<KafkaTimeoutException>(async () =>
            await RetryHelper.WithRetryAsync<int>(
                () => ValueTask.FromException<int>(failure),
                metadataManager,
                CancellationToken.None,
                retryBackoffMs: 5,
                retryBackoffMaxMs: 5,
                deadline: new RetryDeadline("TestOperation", TimeSpan.FromMilliseconds(100))));

        await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Api);
        await Assert.That(exception.InnerException).IsSameReferenceAs(failure);
    }

    [Test]
    public async Task DeadlineMode_TokenIsTheDeadline_CancellationCarriesTheTransportCause()
    {
        await using MetadataManager metadataManager = CreateUnavailableMetadataManager();
        using var operationDeadline = new CancellationTokenSource();
        var failure = new IOException("connection reset");
        int attempts = 0;

        OperationCanceledException? exception = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await RetryHelper.WithRetryAsync<int>(
                () =>
                {
                    if (Interlocked.Increment(ref attempts) == 3)
                    {
                        operationDeadline.Cancel();
                    }

                    return ValueTask.FromException<int>(failure);
                },
                metadataManager,
                operationDeadline.Token,
                retryBackoffMs: 1,
                retryBackoffMaxMs: 1,
                deadline: new RetryDeadline("TestOperation", Timeout.InfiniteTimeSpan)));

        await Assert.That(exception!.InnerException).IsSameReferenceAs(failure);
        await Assert.That(attempts).IsEqualTo(3);
    }

    [Test]
    public async Task DeadlineMode_BrokerAnsweredRetriableError_KeepsTheCountBound()
    {
        // A retriable error a live broker answered with says nothing about an outage; its typed
        // failure must reach the caller after the usual retries, not after the whole deadline.
        await using MetadataManager metadataManager = CreateUnavailableMetadataManager();
        int attempts = 0;

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await RetryHelper.WithRetryAsync<int>(
                () =>
                {
                    Interlocked.Increment(ref attempts);
                    return ValueTask.FromException<int>(CreateRequestTimeout());
                },
                metadataManager,
                CancellationToken.None,
                retryBackoffMs: 0,
                retryBackoffMaxMs: 0,
                maxRetries: 2,
                deadline: new RetryDeadline("TestOperation", TimeSpan.FromSeconds(30))));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
        await Assert.That(attempts).IsEqualTo(3);
    }

    [Test]
    [Arguments(ErrorCode.NotCoordinator)]
    [Arguments(ErrorCode.CoordinatorNotAvailable)]
    [Arguments(ErrorCode.CoordinatorLoadInProgress)]
    public async Task DeadlineMode_CoordinatorRequest_CoordinatorErrorsRetriedUntilTheCoordinatorLoads(ErrorCode errorCode)
    {
        // A fresh broker's group coordinator can answer NOT_COORDINATOR while it loads its
        // offsets partition for longer than the broker-answered retry count allows (#4037).
        await using MetadataManager metadataManager = CreateUnavailableMetadataManager();
        int attempts = 0;
        int recoveries = 0;

        int result = await RetryHelper.WithRetryAsync(
            () => Interlocked.Increment(ref attempts) <= 10
                ? ValueTask.FromException<int>(new GroupException(errorCode, "coordinator loading"))
                : ValueTask.FromResult(42),
            metadataManager,
            CancellationToken.None,
            retryBackoffMs: 0,
            retryBackoffMaxMs: 0,
            onRetry: _ =>
            {
                Interlocked.Increment(ref recoveries);
                return ValueTask.CompletedTask;
            },
            deadline: new RetryDeadline("TestOperation", TimeSpan.FromSeconds(30), RetryCoordinatorErrors: true));

        await Assert.That(result).IsEqualTo(42);
        await Assert.That(attempts).IsEqualTo(11);
        await Assert.That(recoveries).IsEqualTo(10);
    }

    [Test]
    public async Task DeadlineMode_CoordinatorErrorWithoutOptIn_KeepsTheCountBound()
    {
        await using MetadataManager metadataManager = CreateUnavailableMetadataManager();
        int attempts = 0;

        GroupException? exception = await Assert.ThrowsAsync<GroupException>(async () =>
            await RetryHelper.WithRetryAsync<int>(
                () =>
                {
                    Interlocked.Increment(ref attempts);
                    return ValueTask.FromException<int>(new GroupException(ErrorCode.NotCoordinator, "moved"));
                },
                metadataManager,
                CancellationToken.None,
                retryBackoffMs: 0,
                retryBackoffMaxMs: 0,
                deadline: new RetryDeadline("TestOperation", TimeSpan.FromSeconds(30))));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.NotCoordinator);
        await Assert.That(attempts).IsEqualTo(RetryHelper.MaxRetries + 1);
    }

    [Test]
    public async Task DeadlineMode_CoordinatorRequest_BudgetExhausted_ThrowsTheCoordinatorError()
    {
        // The broker answered: its typed error stays the final failure, not a timeout.
        // No attempt-count bound here: a slow worker can spend the wall-clock budget in few
        // attempts. The success test above proves that retries pass MaxRetries.
        await using MetadataManager metadataManager = CreateUnavailableMetadataManager();
        var failure = new GroupException(ErrorCode.NotCoordinator, "still loading");

        GroupException? exception = await Assert.ThrowsAsync<GroupException>(async () =>
            await RetryHelper.WithRetryAsync<int>(
                () => ValueTask.FromException<int>(failure),
                metadataManager,
                CancellationToken.None,
                retryBackoffMs: 5,
                retryBackoffMaxMs: 5,
                deadline: new RetryDeadline("TestOperation", TimeSpan.FromMilliseconds(100), RetryCoordinatorErrors: true)));

        await Assert.That(exception).IsSameReferenceAs(failure);
    }

    [Test]
    public async Task DeadlineMode_PeerClosedConnection_IsTransportLevelNotBrokerAnswered()
    {
        // NETWORK_EXCEPTION is the connection's own report that the peer went away before a
        // response arrived. It carries an error code, but no broker answered: it must ride the
        // deadline like a socket failure, not stop at the count bound.
        await using MetadataManager metadataManager = CreateUnavailableMetadataManager();
        int attempts = 0;

        int result = await RetryHelper.WithRetryAsync(
            () => Interlocked.Increment(ref attempts) <= 10
                ? ValueTask.FromException<int>(new KafkaException(
                    ErrorCode.NetworkException, "Connection closed by remote peer (EOF)", isRetriable: true))
                : ValueTask.FromResult(42),
            metadataManager,
            CancellationToken.None,
            retryBackoffMs: 0,
            retryBackoffMaxMs: 0,
            maxRetries: 2,
            deadline: new RetryDeadline("TestOperation", TimeSpan.FromSeconds(30)));

        await Assert.That(result).IsEqualTo(42);
        await Assert.That(attempts).IsEqualTo(11);
    }

    [Test]
    public async Task DeadlineMode_TemporaryTokenEndpointFailure_IsNotBoundedByTheRetryCount()
    {
        // No broker answered, so the outage has the whole budget, like a refused connection.
        await using MetadataManager metadataManager = CreateUnavailableMetadataManager();
        int attempts = 0;

        int result = await RetryHelper.WithRetryAsync(
            () => Interlocked.Increment(ref attempts) <= 10
                ? ValueTask.FromException<int>(AuthenticationException.FromTemporaryTokenEndpointFailure(
                    "OAuth token request failed with status ServiceUnavailable: "))
                : ValueTask.FromResult(42),
            metadataManager,
            CancellationToken.None,
            retryBackoffMs: 0,
            retryBackoffMaxMs: 0,
            maxRetries: 2,
            deadline: new RetryDeadline("TestOperation", TimeSpan.FromSeconds(30)));

        await Assert.That(result).IsEqualTo(42);
        await Assert.That(attempts).IsEqualTo(11);
    }

    [Test]
    public async Task DeadlineMode_TokenEndpointOutageOutlastsTheBudget_ReportsTheHttpStatus()
    {
        await using MetadataManager metadataManager = CreateUnavailableMetadataManager();

        KafkaTimeoutException? exception = await Assert.ThrowsAsync<KafkaTimeoutException>(async () =>
            await RetryHelper.WithRetryAsync<int>(
                static () => ValueTask.FromException<int>(AuthenticationException.FromTemporaryTokenEndpointFailure(
                    "OAuth token request failed with status ServiceUnavailable: ")),
                metadataManager,
                CancellationToken.None,
                retryBackoffMs: 10,
                retryBackoffMaxMs: 10,
                deadline: new RetryDeadline("TestOperation", TimeSpan.FromMilliseconds(100))));

        await Assert.That(exception!.Message).Contains("ServiceUnavailable");
        await Assert.That(exception.InnerException).IsTypeOf<AuthenticationException>();
    }

    [Test]
    public async Task CountMode_PeerClosedConnection_IsRetried()
    {
        // The count-bounded mode follows IsRetriable, so the typed failure is retried there too.
        await using MetadataManager metadataManager = CreateUnavailableMetadataManager();
        int attempts = 0;

        int result = await RetryHelper.WithRetryAsync(
            () => Interlocked.Increment(ref attempts) == 1
                ? ValueTask.FromException<int>(new KafkaException(
                    ErrorCode.NetworkException, "Connection closed by remote peer (EOF)", isRetriable: true))
                : ValueTask.FromResult(42),
            metadataManager,
            CancellationToken.None,
            retryBackoffMs: 0,
            retryBackoffMaxMs: 0);

        await Assert.That(result).IsEqualTo(42);
        await Assert.That(attempts).IsEqualTo(2);
    }

    [Test]
    public async Task DeadlineMode_RecoveryStepFailsWithTransport_IsRetriedInsteadOfEscaping()
    {
        // Re-discovering a coordinator through stale metadata fails the same way the request
        // did. In count mode that failure escaped the retry loop on the spot.
        await using MetadataManager metadataManager = CreateUnavailableMetadataManager();
        int attempts = 0;
        int recoveries = 0;

        int result = await RetryHelper.WithRetryAsync(
            () => Interlocked.Increment(ref attempts) == 1
                ? ValueTask.FromException<int>(new IOException("connection reset"))
                : ValueTask.FromResult(42),
            metadataManager,
            CancellationToken.None,
            retryBackoffMs: 0,
            retryBackoffMaxMs: 0,
            onRetry: _ => Interlocked.Increment(ref recoveries) <= 2
                ? ValueTask.FromException(new GroupException(
                    ErrorCode.CoordinatorNotAvailable,
                    "FindCoordinator failed after 5 retries",
                    new SocketException((int)SocketError.ConnectionRefused)))
                : ValueTask.CompletedTask,
            deadline: new RetryDeadline("TestOperation", TimeSpan.FromSeconds(30)));

        await Assert.That(result).IsEqualTo(42);
        await Assert.That(recoveries).IsEqualTo(3);
        await Assert.That(attempts).IsEqualTo(2);
    }

    [Test]
    public async Task DeadlineMode_RecoverySpendsTheBudget_TheRequestIsNotRepeatedPastTheDeadline()
    {
        // No token stands behind the budget here, as for an offset lookup: a recovery that
        // outlasts it must end the call, not hand over to a backoff and one more request.
        await using MetadataManager metadataManager = CreateUnavailableMetadataManager();
        var clock = new ManualStopwatch();
        var failure = new SocketException((int)SocketError.ConnectionRefused);
        int attempts = 0;

        KafkaTimeoutException? exception = await Assert.ThrowsAsync<KafkaTimeoutException>(async () =>
            await RetryHelper.WithRetryAsync(
                () => Interlocked.Increment(ref attempts) == 1
                    ? ValueTask.FromException<int>(failure)
                    : ValueTask.FromResult(42),
                metadataManager,
                CancellationToken.None,
                retryBackoffMs: 0,
                retryBackoffMaxMs: 0,
                onRetry: _ =>
                {
                    clock.Advance(TimeSpan.FromMilliseconds(400));
                    return ValueTask.CompletedTask;
                },
                deadline: new RetryDeadline("TestOperation", TimeSpan.FromMilliseconds(200), GetTimestamp: clock.GetTimestamp)));

        await Assert.That(exception!.InnerException).IsSameReferenceAs(failure);
        await Assert.That(exception.Elapsed).IsEqualTo(TimeSpan.FromMilliseconds(400));
        await Assert.That(attempts).IsEqualTo(1);
    }

    [Test]
    public async Task DeadlineMode_RecoveryKeepsFailing_EndsAtTheBudget()
    {
        // After the first failure, each round only retries the owed recovery, so the budget
        // check after a failed owed recovery is all that ends the loop. The token is a backstop:
        // without that check this call would retry until it fires and throw
        // OperationCanceledException instead. The clock spends the budget during the third
        // recovery, the second owed one, so the first recovery's own budget check passes and
        // the owed path must end the call.
        await using MetadataManager metadataManager = CreateUnavailableMetadataManager();
        using var backstop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var clock = new ManualStopwatch();
        var requestFailure = new IOException("connection reset");
        var recoveryFailure = new SocketException((int)SocketError.ConnectionRefused);
        int attempts = 0;
        int recoveries = 0;

        KafkaTimeoutException? exception = await Assert.ThrowsAsync<KafkaTimeoutException>(async () =>
            await RetryHelper.WithRetryAsync<int>(
                () =>
                {
                    Interlocked.Increment(ref attempts);
                    return ValueTask.FromException<int>(requestFailure);
                },
                metadataManager,
                backstop.Token,
                retryBackoffMs: 0,
                retryBackoffMaxMs: 0,
                onRetry: _ =>
                {
                    if (Interlocked.Increment(ref recoveries) == 3)
                    {
                        clock.Advance(TimeSpan.FromSeconds(1));
                    }

                    return ValueTask.FromException(recoveryFailure);
                },
                deadline: new RetryDeadline("TestOperation", TimeSpan.FromSeconds(1), GetTimestamp: clock.GetTimestamp)));

        await Assert.That(exception!.InnerException).IsSameReferenceAs(recoveryFailure);
        await Assert.That(recoveries).IsEqualTo(3);
        await Assert.That(attempts).IsEqualTo(1);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    public async Task DeadlineMode_RecoveryFailureABrokerAnswered_SpendsTheRetryCount(int maxRetries)
    {
        // The request fails at the transport level, which rides the deadline, but the recovery
        // fails with an error a live broker answered. Those failures keep the maxRetries bound
        // whichever step raised them: the first recovery counts, then each owed one.
        await using MetadataManager metadataManager = CreateUnavailableMetadataManager();
        var recoveryFailure = new GroupException(ErrorCode.NotCoordinator, "moved");
        int attempts = 0;
        int recoveries = 0;

        GroupException? exception = await Assert.ThrowsAsync<GroupException>(async () =>
            await RetryHelper.WithRetryAsync<int>(
                () =>
                {
                    Interlocked.Increment(ref attempts);
                    return ValueTask.FromException<int>(new IOException("connection reset"));
                },
                metadataManager,
                CancellationToken.None,
                retryBackoffMs: 0,
                retryBackoffMaxMs: 0,
                onRetry: _ =>
                {
                    Interlocked.Increment(ref recoveries);
                    return ValueTask.FromException(recoveryFailure);
                },
                maxRetries: maxRetries,
                deadline: new RetryDeadline("TestOperation", TimeSpan.FromSeconds(30))));

        await Assert.That(exception).IsSameReferenceAs(recoveryFailure);
        await Assert.That(recoveries).IsEqualTo(maxRetries + 1);
        await Assert.That(attempts).IsEqualTo(1);
    }

    [Test]
    public async Task DeadlineMode_RetiredConnection_RetriedOnlyWhileTheOwnerIsAlive()
    {
        await using MetadataManager metadataManager = CreateUnavailableMetadataManager();
        int attempts = 0;
        bool ownerDisposed = false;

        int result = await RetryHelper.WithRetryAsync(
            () => Interlocked.Increment(ref attempts) == 1
                ? ValueTask.FromException<int>(new ObjectDisposedException("KafkaConnection"))
                : ValueTask.FromResult(42),
            metadataManager,
            CancellationToken.None,
            retryBackoffMs: 0,
            retryBackoffMaxMs: 0,
            deadline: new RetryDeadline("TestOperation", TimeSpan.FromSeconds(30), () => ownerDisposed));

        await Assert.That(result).IsEqualTo(42);

        ownerDisposed = true;
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await RetryHelper.WithRetryAsync<int>(
                () => ValueTask.FromException<int>(new ObjectDisposedException("ConnectionPool")),
                metadataManager,
                CancellationToken.None,
                retryBackoffMs: 0,
                retryBackoffMaxMs: 0,
                deadline: new RetryDeadline("TestOperation", TimeSpan.FromSeconds(30), () => ownerDisposed)));
    }

    [Test]
    public async Task DeadlineMode_FatalFailure_PropagatesWithoutRetry()
    {
        await using MetadataManager metadataManager = CreateUnavailableMetadataManager();
        int attempts = 0;

        await Assert.ThrowsAsync<AuthenticationException>(async () =>
            await RetryHelper.WithRetryAsync<int>(
                () =>
                {
                    Interlocked.Increment(ref attempts);
                    return ValueTask.FromException<int>(
                        new AuthenticationException("invalid credentials", new IOException("transport")));
                },
                metadataManager,
                CancellationToken.None,
                retryBackoffMs: 0,
                retryBackoffMaxMs: 0,
                deadline: new RetryDeadline("TestOperation", TimeSpan.FromSeconds(30))));

        await Assert.That(attempts).IsEqualTo(1);
    }

    [Test]
    public async Task DeadlineMode_SuccessfulCall_AllocatesNothing()
    {
        // Consumer commits and offset fetches run in deadline mode on every call, so the success
        // path must not build the recovery closure (or any other delegate) up front.
        await using MetadataManager metadataManager = CreateUnavailableMetadataManager();

        long allocated = MeasureDeadlineSuccessPath(metadataManager);

        await Assert.That(allocated).IsEqualTo(0);
    }

    private static long MeasureDeadlineSuccessPath(MetadataManager metadataManager)
    {
        Func<ValueTask> voidOperation = static () => ValueTask.CompletedTask;
        Func<ValueTask<int>> resultOperation = static () => ValueTask.FromResult(42);
        Func<CancellationToken, ValueTask> onRetry = static _ => ValueTask.CompletedTask;
        Func<KafkaException, bool> shouldRefreshMetadata = static _ => true;
        var deadline = new RetryDeadline("TestOperation", TimeSpan.FromSeconds(30));

        RunOnce();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            RunOnce();
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;

        void RunOnce()
        {
            ValueTask voidCall = RetryHelper.WithRetryAsync(
                voidOperation,
                metadataManager,
                CancellationToken.None,
                onRetry: onRetry,
                shouldRefreshMetadata: shouldRefreshMetadata,
                deadline: deadline);
            if (!voidCall.IsCompletedSuccessfully)
            {
                throw new InvalidOperationException("The void deadline call did not complete synchronously.");
            }

            voidCall.GetAwaiter().GetResult();

            ValueTask<int> resultCall = RetryHelper.WithRetryAsync(
                resultOperation,
                metadataManager,
                CancellationToken.None,
                onRetry: onRetry,
                shouldRefreshMetadata: shouldRefreshMetadata,
                deadline: deadline);
            if (!resultCall.IsCompletedSuccessfully)
            {
                throw new InvalidOperationException("The result deadline call did not complete synchronously.");
            }

            _ = resultCall.GetAwaiter().GetResult();
        }
    }

    private static MetadataManager CreateUnavailableMetadataManager()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        connectionPool.GetConnectionAsync(
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException<IKafkaConnection>(new TimeoutException("broker unavailable")));

        return new MetadataManager(
            connectionPool,
            ["localhost:9092"],
            new MetadataOptions
            {
                EnableBackgroundRefresh = false,
                MetadataRecoveryStrategy = MetadataRecoveryStrategy.None
            });
    }

    private static KafkaException CreateRequestTimeout()
    {
        return new(ErrorCode.RequestTimedOut, "request timed out");
    }

    // A Stopwatch-tick clock that moves only when a test advances it.
    private sealed class ManualStopwatch
    {
        private long _timestamp;

        public long GetTimestamp()
        {
            return Interlocked.Read(ref _timestamp);
        }

        public void Advance(TimeSpan elapsed)
        {
            Interlocked.Add(ref _timestamp, (long)(elapsed.TotalSeconds * Stopwatch.Frequency));
        }
    }
}
