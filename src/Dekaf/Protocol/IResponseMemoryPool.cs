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
    /// Counts <paramref name="bytes"/> against the budget, even past its limit: delivery has reached the
    /// batch's fetch, which is decompressed before any of its records is delivered. Every charge is
    /// released with <see cref="Release"/>.
    /// </summary>
    /// <param name="bytes">The decompressed batch's buffer size.</param>
    void Charge(long bytes);

    void Release(long bytes);
}

/// <summary>
/// Collects the decompressed-memory charges of several batches that are disposed together, so the
/// budget is released once for all of them instead of once per batch. Flushes when a batch was
/// charged to a different budget, which keeps every charge paired with its own budget.
/// </summary>
internal struct DecompressedBudgetRelease
{
    private IDecompressedMemoryBudget? _budget;
    private long _bytes;

    public void Add(IDecompressedMemoryBudget? budget, long bytes)
    {
        if (budget is null)
        {
            return;
        }

        if (!ReferenceEquals(_budget, budget))
        {
            Flush();
            _budget = budget;
        }

        _bytes += bytes;
    }

    public void Flush()
    {
        IDecompressedMemoryBudget? budget = _budget;
        long bytes = _bytes;
        _budget = null;
        _bytes = 0;
        budget?.Release(bytes);
    }
}
