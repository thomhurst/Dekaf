using System.Net.Sockets;
using Dekaf.Errors;

namespace Dekaf.Extensions.Hosting;

/// <summary>Tells a record that cannot be read from a deserializer that cannot work at the moment.</summary>
internal static class DeserializationFailure
{
    /// <summary>
    /// False when a dependency of the deserializer failed (network, timeout, schema registry), so that
    /// the same record may be readable later. <see cref="IOException"/> does not count as one: parsers
    /// throw it for truncated or invalid payloads.
    /// </summary>
    public static bool IsCausedByRecord(RecordDeserializationException exception)
    {
        for (Exception? cause = exception.InnerException; cause is not null; cause = cause.InnerException)
        {
            if (cause is HttpRequestException
                or SocketException
                or TimeoutException
                or OperationCanceledException
                or KafkaException { IsRetriable: true }
                or IRecordIndependentFailure { IsRecordIndependent: true })
            {
                return false;
            }
        }

        return true;
    }
}
