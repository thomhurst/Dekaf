using Dekaf.Errors;
using Dekaf.Protocol;

namespace Dekaf.Consumer;

/// <summary>
/// How a group heartbeat loop logs a failed heartbeat in a run of consecutive failures. The
/// coordinator moving (a broker roll or a leader election) is routine and the loop recovers by
/// finding the new coordinator, so those failures stay at Debug until the run has lasted
/// <see cref="CoordinatorMovementWarningDelay"/>. Any other failure is logged at Warning when it
/// first occurs. Either way the run logs one Warning at most; the remaining failures are logged at
/// Debug. Shared by the KIP-848 and share group coordinators.
/// </summary>
internal static class GroupHeartbeatFailureLog
{
    /// <summary>
    /// How long a run of coordinator-movement failures lasts before it is logged at Warning.
    /// </summary>
    internal static readonly TimeSpan CoordinatorMovementWarningDelay = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Chooses how to log a failed heartbeat. <paramref name="warned"/> holds whether this run
    /// already logged its Warning; reset it when a heartbeat succeeds.
    /// </summary>
    /// <param name="exception">The failure.</param>
    /// <param name="failingFor">How long ago the run's first failure happened.</param>
    /// <param name="warned">Whether the run has logged its Warning. Set when this call returns a Warning.</param>
    public static GroupHeartbeatFailureLogLevel Classify(Exception exception, TimeSpan failingFor, ref bool warned)
    {
        if (warned)
        {
            return GroupHeartbeatFailureLogLevel.StillFailing;
        }

        if (IsCoordinatorMovement(exception))
        {
            if (failingFor < CoordinatorMovementWarningDelay)
            {
                return GroupHeartbeatFailureLogLevel.CoordinatorMoved;
            }

            warned = true;
            return GroupHeartbeatFailureLogLevel.CoordinatorStillMoving;
        }

        warned = true;
        return GroupHeartbeatFailureLogLevel.Failed;
    }

    /// <summary>
    /// Whether <paramref name="exception"/> reports that the coordinator moved or is loading.
    /// </summary>
    internal static bool IsCoordinatorMovement(Exception exception)
    {
        return exception is KafkaException
        {
            ErrorCode: ErrorCode.NotCoordinator
            or ErrorCode.CoordinatorNotAvailable
            or ErrorCode.CoordinatorLoadInProgress
        };
    }
}

/// <summary>
/// The log entry <see cref="GroupHeartbeatFailureLog.Classify"/> chose.
/// </summary>
internal enum GroupHeartbeatFailureLogLevel
{
    /// <summary>Warning with the exception: the first failure of the run that is not coordinator movement.</summary>
    Failed,

    /// <summary>Debug without a stack trace: the coordinator moved, and the loop is finding it again.</summary>
    CoordinatorMoved,

    /// <summary>Warning: coordinator movement has kept the heartbeat failing for the warning delay.</summary>
    CoordinatorStillMoving,

    /// <summary>Debug with the exception: a later failure in a run that already logged its Warning.</summary>
    StillFailing
}
