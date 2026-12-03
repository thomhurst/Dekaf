using System.Runtime.ExceptionServices;

namespace Dekaf.Streams.Internal;

internal static class CleanupFailures
{
    /// <summary>Preserves a single failure's stack or reports every failure, including the one that triggered cleanup.</summary>
    public static void ThrowIfAny(List<Exception>? failures, Exception? priorFailure)
    {
        if (failures is null)
        {
            return;
        }

        if (priorFailure is not null)
        {
            failures.Insert(0, priorFailure);
        }

        if (failures.Count == 1)
        {
            ExceptionDispatchInfo.Throw(failures[0]);
        }

        throw new AggregateException(failures);
    }
}
