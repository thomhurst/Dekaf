namespace Dekaf.Consumer;

/// <summary>
/// A consume stream that can accept proof of processing without being asked for another record.
/// </summary>
internal interface IProcessedRecordStream
{
    /// <summary>
    /// Marks the last returned record as processed, as a request for the next record does, but
    /// without fetching or waiting for one. Call it only after the application asked for more, and
    /// before the stream's enumerator is disposed.
    /// </summary>
    ValueTask MarkLastRecordProcessedAsync();
}
