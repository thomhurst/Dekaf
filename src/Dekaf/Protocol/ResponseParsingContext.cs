using Dekaf.Protocol.Records;

namespace Dekaf.Protocol;

/// <summary>
/// Thread-local context for passing pooled memory through response parsing.
/// This allows zero-copy parsing where ALL RecordBatches can reference the original network buffer
/// instead of copying the data.
/// </summary>
/// <remarks>
/// Usage pattern:
/// 1. Caller sets the pooled memory via SetPooledMemory() before parsing
/// 2. RecordBatch.Read() checks HasPooledMemory and uses zero-copy if available
/// 3. After parsing, caller checks WasMemoryUsed to determine if it should transfer ownership
/// 4. Reset is called automatically when the returned <see cref="ParsingScope"/> is disposed
///
/// Memory ownership is NOT transferred to individual batches. Instead, the caller
/// (KafkaConnection) transfers ownership to PendingFetchData which disposes it
/// when all records have been consumed.
/// </remarks>
internal static class ResponseParsingContext
{
    [ThreadStatic]
    private static ParsingContextState? s_threadState;

    private sealed class ParsingContextState
    {
        public IPooledMemory? PooledMemory;
        public bool MemoryUsed;
        public bool CheckCrcs;
        public int MaxDecompressedBatchBytes = Array.MaxLength;
        public IDecompressedMemoryBudget? DecompressedBudget;
        public long DecompressedBudgetAllowance;
        public bool DecompressedBudgetExhausted;
    }

    /// <summary>
    /// Sets the pooled memory for the current parsing operation and returns a scope
    /// that automatically calls <see cref="Reset"/> on disposal.
    /// Must be called before parsing a FetchResponse. Use with <c>using</c>:
    /// <code>using var scope = ResponseParsingContext.SetPooledMemory(memory);</code>
    /// </summary>
    public static ParsingScope SetPooledMemory(
        IPooledMemory memory,
        bool checkCrcs = false,
        int maxDecompressedBatchBytes = RecordBatch.DefaultMaxDecompressedBatchBytes,
        IDecompressedMemoryBudget? decompressedBudget = null,
        long decompressedBudgetAllowance = 0)
    {
        ParsingContextState state = s_threadState ??= new ParsingContextState();

        // Unconditionally overwrite: handles both fresh state and stale state
        // left behind by a previous call that did not reset (e.g., an exception
        // path that bypassed the scope disposal).
        state.PooledMemory = memory;
        state.MemoryUsed = false;
        state.CheckCrcs = checkCrcs;
        state.MaxDecompressedBatchBytes = maxDecompressedBatchBytes;
        state.DecompressedBudget = decompressedBudget;
        state.DecompressedBudgetAllowance = decompressedBudgetAllowance;
        state.DecompressedBudgetExhausted = false;
        return new ParsingScope();
    }

    /// <summary>
    /// Returns true if pooled memory is available for zero-copy parsing.
    /// </summary>
    public static bool HasPooledMemory => s_threadState?.PooledMemory is not null;

    public static bool CheckCrcs => s_threadState?.CheckCrcs ?? false;

    /// <summary>
    /// The most bytes one record batch may decompress to while this response is parsed.
    /// Outside a parsing scope there is no limit.
    /// </summary>
    public static int MaxDecompressedBatchBytes => s_threadState?.MaxDecompressedBatchBytes ?? Array.MaxLength;

    /// <summary>
    /// The budget each decompressed batch of this response is charged to while a batch holds it, or null
    /// outside a fetch parse.
    /// </summary>
    public static IDecompressedMemoryBudget? DecompressedBudget => s_threadState?.DecompressedBudget;

    /// <summary>
    /// Whether a batch of this response filled <see cref="DecompressedBudget"/>. The fetch parser then
    /// keeps what it has parsed and leaves the response's remaining batches for a later fetch.
    /// </summary>
    public static bool DecompressedBudgetExhausted => s_threadState?.DecompressedBudgetExhausted ?? false;

    /// <summary>The raw response's own reservation, which its decompressed batches are not measured against.</summary>
    public static long DecompressedBudgetAllowance => s_threadState?.DecompressedBudgetAllowance ?? 0;

    public static void MarkDecompressedBudgetExhausted()
    {
        if (s_threadState is { } state)
        {
            state.DecompressedBudgetExhausted = true;
        }
    }

    /// <summary>
    /// Marks the pooled memory as being used by at least one batch.
    /// This signals to the caller that ownership should be transferred.
    /// </summary>
    public static void MarkMemoryUsed()
    {
        ParsingContextState? state = s_threadState;
        if (state?.PooledMemory is not null)
        {
            state.MemoryUsed = true;
        }
    }

    /// <summary>
    /// Takes ownership of the pooled memory. Called once after parsing completes
    /// to transfer ownership to PendingFetchData.
    /// Returns null if no memory was set or it wasn't used.
    /// </summary>
    public static IPooledMemory? TakePooledMemory()
    {
        ParsingContextState? state = s_threadState;
        if (state is null || !state.MemoryUsed || state.PooledMemory is null)
        {
            return null;
        }

        IPooledMemory memory = state.PooledMemory;
        state.PooledMemory = null; // Prevent double-take
        return memory;
    }

    /// <summary>
    /// Returns true if the pooled memory was used during parsing.
    /// If true, the caller should transfer ownership to PendingFetchData.
    /// </summary>
    public static bool WasMemoryUsed => s_threadState?.MemoryUsed ?? false;

    /// <summary>
    /// Resets the context after parsing completes.
    /// Prefer using the <see cref="ParsingScope"/> returned by <see cref="SetPooledMemory"/>
    /// instead of calling this directly.
    /// </summary>
    public static void Reset()
    {
        ParsingContextState? state = s_threadState;
        if (state is not null)
        {
            state.PooledMemory = null;
            state.MemoryUsed = false;
            state.CheckCrcs = false;
            state.MaxDecompressedBatchBytes = Array.MaxLength;
            state.DecompressedBudget = null;
            state.DecompressedBudgetAllowance = 0;
            state.DecompressedBudgetExhausted = false;
        }
    }

    /// <summary>
    /// RAII scope that ensures <see cref="Reset"/> is called when disposed.
    /// Returned by <see cref="SetPooledMemory"/> to guarantee cleanup even if
    /// an exception occurs during parsing.
    /// </summary>
    public readonly struct ParsingScope : IDisposable
    {
        public void Dispose()
        {
            Reset();
        }
    }
}
