namespace Dekaf.Producer;

internal static class ProducerCallbackContext
{
    [ThreadStatic]
    private static bool s_threadIsInDeliveryCallback;

    internal static bool IsInDeliveryCallback => s_threadIsInDeliveryCallback;

    internal static void Invoke(
        Action<RecordMetadata, Exception?> callback,
        RecordMetadata metadata,
        Exception? exception)
    {
        bool previous = s_threadIsInDeliveryCallback;
        s_threadIsInDeliveryCallback = true;
        try
        {
            callback(metadata, exception);
        }
        finally
        {
            s_threadIsInDeliveryCallback = previous;
        }
    }
}
