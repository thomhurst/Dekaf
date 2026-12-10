namespace Dekaf.Protocol;

/// <summary>
/// Admits a response buffer before its storage is rented.
/// </summary>
internal interface IResponseMemoryPool
{
    ValueTask<IResponseMemoryReservation> ReserveAsync(
        int bytes,
        CancellationToken cancellationToken);
}

/// <summary>
/// Releases response-buffer capacity when the raw response storage is returned.
/// </summary>
internal interface IResponseMemoryReservation : IDisposable;

/// <summary>
/// The budget that decompressed fetch data is counted against while a batch holds it, so that a
/// response of small, highly compressed batches cannot hold far more memory than it took to receive.
/// </summary>
internal interface IDecompressedMemoryBudget
{
    /// <summary>
    /// Counts <paramref name="bytes"/> against the budget, even past its limit, and returns whether the
    /// budget is within its limit plus <paramref name="allowance"/> afterwards. Every charge is released
    /// with <see cref="Release"/>.
    /// </summary>
    /// <param name="bytes">The decompressed batch's buffer size.</param>
    /// <param name="allowance">
    /// The response's own reservation, still counted while it is parsed. Its decompressed batches are not
    /// measured against it: once parsed, a response whose batches are all compressed returns it.
    /// </param>
    bool Charge(long bytes, long allowance);

    void Release(long bytes);
}
