using Microsoft.Extensions.Logging;

namespace Dekaf.Consumer;

internal static partial class ConsumerBuilderLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Confluent property 'QueuedMinMessages' value {Value} has no effect as a message count. Dekaf only uses it to turn prefetching off (1) or on (any higher value). Use 'QueuedMaxMessagesKbytes' to limit prefetched messages")]
    internal static partial void ConfluentQueuedMinMessagesIgnored(ILogger logger, int value);
}
