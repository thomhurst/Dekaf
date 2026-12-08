using System.Net;
using System.Net.Sockets;

namespace Dekaf.SchemaRegistry;

/// <summary>Why a KMS operation failed, as far as the KMS provider can tell.</summary>
internal enum SchemaRegistryKmsFailure
{
    /// <summary>The provider does not say. The inner exception decides.</summary>
    Unclassified,

    /// <summary>The KMS rejected the wrapped key, so the same record fails again.</summary>
    InvalidKeyMaterial,

    /// <summary>The KMS did not answer or was busy. The same call can succeed later.</summary>
    Temporary,

    /// <summary>The call fails until somebody changes credentials, permissions, the key or the configuration.</summary>
    NeedsOperator
}

/// <summary>Rules for failed KMS calls that all providers share.</summary>
internal static class SchemaRegistryKmsFailures
{
    /// <summary>
    /// Classifies a failure that the wrapped key did not cause.
    /// </summary>
    /// <param name="exception">The error of the KMS client.</param>
    /// <param name="isTemporarySdkFailure">
    /// Judges the exception types of the provider's SDK. Returns null to let the inner exception decide.
    /// </param>
    public static SchemaRegistryKmsFailure Classify(Exception exception, Func<Exception, bool?> isTemporarySdkFailure)
    {
        return IsTemporary(exception, isTemporarySdkFailure)
            ? SchemaRegistryKmsFailure.Temporary
            : SchemaRegistryKmsFailure.NeedsOperator;
    }

    public static bool IsTemporaryStatus(int status)
    {
        return status is 408 or 429 or >= 500;
    }

    private static bool IsTemporary(Exception? exception, Func<Exception, bool?> isTemporarySdkFailure)
    {
        if (exception is null)
        {
            return false;
        }

        if (isTemporarySdkFailure(exception) is { } isTemporary)
        {
            return isTemporary;
        }

        switch (exception)
        {
            case HttpRequestException { StatusCode: { } status }:
                return IsTemporaryStatus((int)status);

            // A rejected certificate needs an operator, but a connection lost during the handshake does not.
            case HttpRequestException
            {
                HttpRequestError: HttpRequestError.SecureConnectionError
                    or HttpRequestError.UserAuthenticationError
                    or HttpRequestError.ConfigurationLimitExceeded
            }:
                return IsTemporary(exception.InnerException, isTemporarySdkFailure);

            case HttpRequestException or HttpIOException or SocketException or WebException
                or TimeoutException or OperationCanceledException:
                return true;

            // As for hosted services, every attempt must have failed temporarily. A credential chain
            // also reports the sources that are not configured.
            case AggregateException aggregate:
                foreach (Exception inner in aggregate.InnerExceptions)
                {
                    if (!IsTemporary(inner, isTemporarySdkFailure))
                    {
                        return false;
                    }
                }

                return aggregate.InnerExceptions.Count > 0;

            // Derived types are about files, for example a missing certificate file.
            case IOException when exception.GetType() == typeof(IOException):
                return true;

            default:
                return IsTemporary(exception.InnerException, isTemporarySdkFailure);
        }
    }
}
