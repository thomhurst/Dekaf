namespace Dekaf.Protocol;

internal static class ProtocolDataErrorClassifier
{
    public static bool IsProtocolDataError(Exception exception)
    {
        return exception is
        InsufficientDataException or
        MalformedProtocolDataException or
        InvalidDataException or
        ArgumentOutOfRangeException or
        NotSupportedException;
    }
}
