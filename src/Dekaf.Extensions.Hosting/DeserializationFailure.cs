using System.Net;
using System.Net.Sockets;
using Dekaf.Errors;

namespace Dekaf.Extensions.Hosting;

/// <summary>Tells a record that cannot be read from a deserializer that cannot work at the moment.</summary>
internal static class DeserializationFailure
{
    /// <summary>
    /// False when a dependency of the deserializer failed (network, timeout, schema registry, KMS, login), so that
    /// the same record may be readable later. A plain <see cref="IOException"/> does not count as one:
    /// parsers throw it for truncated or invalid payloads, for example Google.Protobuf's
    /// InvalidProtocolBufferException.
    /// </summary>
    public static bool IsCausedByRecord(RecordDeserializationException exception)
    {
        return exception.InnerException is not { } cause || !HasDependencyFailure(cause);
    }

    /// <summary>
    /// Whether a dependency of the deserializer failed in a way that may heal without operator action.
    /// </summary>
    public static bool IsTransient(RecordDeserializationException exception)
    {
        return exception.InnerException is { } cause && HasDependencyFailure(cause) && CanHeal(cause);
    }

    // One failed dependency is enough: the record may be readable once it works again.
    private static bool HasDependencyFailure(Exception exception)
    {
        // Comes first: a KMS that rejects the wrapped key can report it through an HttpRequestException.
        if (exception is IRecordIndependentFailure { IsRecordIndependent: { } isRecordIndependent })
        {
            return isRecordIndependent;
        }

        if (exception is HttpRequestException
            or HttpIOException
            or SocketException
            or TimeoutException
            or OperationCanceledException
            or KafkaTimeoutException
            or AuthenticationException
            or KafkaException { IsRetriable: true })
        {
            return true;
        }

        if (exception is not AggregateException aggregate)
        {
            return exception.InnerException is { } cause && HasDependencyFailure(cause);
        }

        foreach (Exception inner in aggregate.InnerExceptions)
        {
            if (HasDependencyFailure(inner))
            {
                return true;
            }
        }

        return false;
    }

    // As in ServiceRestartPolicy, every member of an aggregate must be able to heal.
    private static bool CanHeal(Exception exception)
    {
        if (exception is IRecordIndependentFailure { IsTransient: { } isTransient })
        {
            return isTransient;
        }

        if (exception is not AggregateException aggregate)
        {
            return ServiceRestartPolicy.CanRestartAfter(exception)
                || (exception is HttpRequestException http && IsTransientHttpFailure(http))
                || (exception.InnerException is { } cause && CanHeal(cause));
        }

        foreach (Exception inner in aggregate.InnerExceptions)
        {
            if (!CanHeal(inner))
            {
                return false;
            }
        }

        return aggregate.InnerExceptions.Count > 0;
    }

    private static bool IsTransientHttpFailure(HttpRequestException exception)
    {
        return exception.StatusCode is { } status
            ? status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                || (int)status >= 500
            : exception.HttpRequestError is HttpRequestError.ConnectionError
                or HttpRequestError.NameResolutionError
                or HttpRequestError.ResponseEnded;
    }
}
