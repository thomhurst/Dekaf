using Dekaf.Errors;

namespace Dekaf.Mirroring;

/// <summary>
/// A record read from a MirrorMaker 2 offset-syncs or checkpoints topic is not in the format
/// MirrorMaker 2 writes. This usually means the topic name is wrong or another application writes
/// to the topic.
/// </summary>
public sealed class MirrorRecordFormatException : KafkaException
{
    public MirrorRecordFormatException(string message)
        : base(message)
    {
    }

    public MirrorRecordFormatException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
