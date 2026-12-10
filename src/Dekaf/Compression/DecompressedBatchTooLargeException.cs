using Dekaf.Errors;

namespace Dekaf.Compression;

/// <summary>
/// A fetched record batch decompresses to more bytes than the consumer allows for one batch.
/// Not retriable: fetching the same batch again decompresses it again.
/// </summary>
internal sealed class DecompressedBatchTooLargeException : KafkaException
{
    public DecompressedBatchTooLargeException(
        long baseOffset,
        long nextOffset,
        int maxDecompressedBatchBytes,
        Exception innerException)
        : base(
            $"The record batch at offset {baseOffset} needs more than {maxDecompressedBatchBytes} bytes to decompress.",
            isRetriable: false,
            innerException)
    {
        BaseOffset = baseOffset;
        NextOffset = nextOffset;
        MaxDecompressedBatchBytes = maxDecompressedBatchBytes;
    }

    public long BaseOffset
    {
        get;
    }

    /// <summary>The offset after the batch's last record, from its header: a seek there skips the batch.</summary>
    public long NextOffset
    {
        get;
    }

    public int MaxDecompressedBatchBytes
    {
        get;
    }
}
