using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net.Sockets;
using Dekaf.Errors;
using Dekaf.Networking;
using Dekaf.Protocol;

namespace Dekaf.Diagnostics;

/// <summary>Why an established broker connection ended.</summary>
internal enum DisconnectReason
{
    None,
    PeerClosed,
    IoError,
    Timeout,
    Authentication,
    Idle,
    ClientClose
}

/// <summary>
/// Per-broker connection and request health instruments, shared by every client type because
/// they all connect through <see cref="ConnectionPool"/>.
/// </summary>
/// <remarks>
/// Recording happens when a connection is opened or closed, and at most a few times per request,
/// never per message. Without a listener a successful, unthrottled request costs only flag checks.
/// Listener callbacks run inline on receive loops and teardown paths, so their exceptions never
/// escape.
/// </remarks>
internal static class BrokerMetrics
{
    /// <summary>The broker ID tag of a bootstrap connection whose broker is not known yet.</summary>
    internal const int UnknownBrokerId = -1;

    internal const string DisconnectReasonTag = "dekaf.broker.disconnect.reason";

    internal const string ApiKeyTag = "dekaf.api.key";

    internal const string ErrorTimeout = "timeout";
    internal const string ErrorTransport = "transport";
    internal const string ErrorAuthentication = "authentication";
    internal const string ErrorDns = "dns";
    internal const string ErrorUnsupportedVersion = "unsupported_version";
    internal const string ErrorProtocol = "protocol";

    /// <summary>The fallback value the OpenTelemetry conventions define for error.type.</summary>
    internal const string ErrorOther = "_OTHER";

    internal static readonly Counter<long> ConnectionAttempts =
        DekafDiagnostics.Meter.CreateCounter<long>(
            "dekaf.broker.connection.attempts",
            unit: "{attempt}",
            description: "Completed broker connection attempts; error.type is set only on those that failed.");

    internal static readonly Counter<long> Disconnects =
        DekafDiagnostics.Meter.CreateCounter<long>(
            "dekaf.broker.disconnects",
            unit: "{connection}",
            description: "Established broker connections that ended, by reason.");

    internal static readonly Counter<long> RequestFailures =
        DekafDiagnostics.Meter.CreateCounter<long>(
            "dekaf.broker.request.failures",
            unit: "{request}",
            description: "Requests that failed without a usable broker response, including timeouts.");

    internal static readonly Counter<long> Requests =
        DekafDiagnostics.Meter.CreateCounter<long>(
            "dekaf.broker.requests",
            unit: "{request}",
            description: "Requests written to the broker, by API.");

    internal static readonly Histogram<double> RequestDuration =
        DekafDiagnostics.Meter.CreateHistogram<double>(
            "dekaf.broker.request.duration",
            unit: "s",
            description: "Time from writing a request to receiving its response, by API.",
            tags: null,
            // A nearby broker answers in well under the 5 ms where the conventions' buckets start.
            advice: new InstrumentAdvice<double>
            {
                HistogramBucketBoundaries =
                    [0.0005, 0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60]
            });

    internal static readonly Histogram<double> ThrottleDuration =
        DekafDiagnostics.Meter.CreateHistogram<double>(
            "dekaf.broker.throttle.duration",
            unit: "s",
            description: "Nonzero throttle time reported in broker responses.",
            tags: null,
            // The SDK's default buckets suit milliseconds, not seconds.
            advice: new InstrumentAdvice<double>
            {
                HistogramBucketBoundaries =
                    [0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60]
            });

    // Broker ids are few and long-lived: one boxed id per broker for every broker-scoped tag.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, object> s_brokerIds = new();

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ApiKey, string> s_apiKeyNames = new();

    internal static void RecordConnectionSuccess(int brokerId, string? clientId)
    {
        Add(ConnectionAttempts, brokerId, clientId);
    }

    internal static void RecordConnectionFailure(int brokerId, string? clientId, Exception exception)
    {
        Add(ConnectionAttempts, brokerId, clientId, DekafDiagnostics.ErrorType,
            ClassifyConnectionFailure(exception));
    }

    internal static void RecordDisconnect(int brokerId, string? clientId, DisconnectReason reason)
    {
        Add(Disconnects, brokerId, clientId, DisconnectReasonTag, GetReasonTagValue(reason));
    }

    internal static void RecordRequestFailure(int brokerId, string? clientId, string errorType)
    {
        Add(RequestFailures, brokerId, clientId, DekafDiagnostics.ErrorType, errorType);
    }

    internal static void RecordRequest(int brokerId, string? clientId, ApiKey apiKey)
    {
        Add(Requests, brokerId, clientId, ApiKeyTag, ApiKeyTagValue(apiKey));
    }

    internal static void RecordRequestDuration(int brokerId, string? clientId, ApiKey apiKey, double seconds)
    {
        try
        {
            TagList tags = CreateTags(brokerId, clientId);
            tags.Add(ApiKeyTag, ApiKeyTagValue(apiKey));
            RequestDuration.Record(seconds, tags);
        }
        catch
        {
            // Listener exceptions must not fail the response that was measured.
        }
    }

    internal static void RecordThrottle(int brokerId, string? clientId, int throttleTimeMs)
    {
        if (!ThrottleDuration.Enabled)
        {
            return;
        }

        try
        {
            ThrottleDuration.Record(throttleTimeMs / 1000d, CreateTags(brokerId, clientId));
        }
        catch
        {
            // Listener exceptions must not fail the response that carried the throttle time.
        }
    }

    /// <summary>
    /// Classifies a failed setup. Attempts ended by the caller or by pool disposal are not
    /// failures and must be filtered out first, so a remaining cancellation is the setup
    /// timeout and a disposed connection is one that died during its handshake.
    /// </summary>
    internal static string ClassifyConnectionFailure(Exception exception)
    {
        return exception switch
        {
            OperationCanceledException => ErrorTimeout,
            ObjectDisposedException => ErrorTransport,
            _ => Classify(exception) ?? ErrorOther
        };
    }

    /// <summary>
    /// Classifies a failed request, or returns null when the failure says nothing about the
    /// broker: a local serialization error, or a connection this client closed.
    /// </summary>
    internal static string? ClassifyRequestFailure(Exception exception, DisconnectReason disconnectReason)
    {
        // A dying connection completes its in-flight requests with cancellation or disposal,
        // whatever killed it. Only the disconnect reason tells a lost connection from a close.
        if (exception is OperationCanceledException or ObjectDisposedException)
        {
            return disconnectReason switch
            {
                DisconnectReason.PeerClosed or DisconnectReason.IoError or DisconnectReason.Timeout
                    or DisconnectReason.Authentication => ErrorTransport,
                _ => null
            };
        }

        return Classify(exception);
    }

    private static string? Classify(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            string? errorType = current switch
            {
                AuthenticationException => ErrorAuthentication,
                BrokerVersionException => ErrorUnsupportedVersion,
                DnsResolutionException => ErrorDns,
                TimeoutException or KafkaException { ErrorCode: ErrorCode.RequestTimedOut } => ErrorTimeout,
                IOException or SocketException or KafkaException { ErrorCode: ErrorCode.NetworkException } =>
                    ErrorTransport,
                InsufficientDataException or MalformedProtocolDataException or InvalidDataException => ErrorProtocol,
                _ => null
            };
            if (errorType is not null)
            {
                return errorType;
            }
        }

        return null;
    }

    private static string GetReasonTagValue(DisconnectReason reason)
    {
        return reason switch
        {
            DisconnectReason.PeerClosed => "peer_closed",
            DisconnectReason.IoError => "io_error",
            DisconnectReason.Timeout => "timeout",
            DisconnectReason.Authentication => "authentication",
            DisconnectReason.Idle => "idle",
            _ => "client_close"
        };
    }

    private static void Add(
        Counter<long> counter,
        int brokerId,
        string? clientId,
        string? tagName = null,
        string? tagValue = null)
    {
        if (!counter.Enabled)
        {
            return;
        }

        try
        {
            TagList tags = CreateTags(brokerId, clientId);
            if (tagName is not null)
            {
                tags.Add(tagName, tagValue);
            }

            counter.Add(1, tags);
        }
        catch
        {
            // Listener exceptions must not escape into connection setup, teardown or request completion.
        }
    }

    /// <summary>
    /// Returns the broker id boxed once per broker, so recording a broker metric never boxes it.
    /// </summary>
    internal static object BrokerIdTagValue(int brokerId)
    {
        return s_brokerIds.GetOrAdd(brokerId, static id => id);
    }

    private static string ApiKeyTagValue(ApiKey apiKey)
    {
        return s_apiKeyNames.GetOrAdd(apiKey, static key => key.ToString());
    }

    private static TagList CreateTags(int brokerId, string? clientId)
    {
        var tags = new TagList { { DekafDiagnostics.DekafBrokerId, BrokerIdTagValue(brokerId) } };
        if (clientId is not null)
        {
            tags.Add(DekafDiagnostics.MessagingClientId, clientId);
        }

        return tags;
    }
}
