using Docker.DotNet;
using DotNet.Testcontainers.Containers;

namespace Dekaf.Tests.Integration;

internal static class ContainerStartupRetry
{
    private const int MaxAttempts = 3;

    internal static async Task RunAsync(
        Func<Task> startAttemptAsync,
        Func<ValueTask> cleanupAttemptAsync,
        Func<Exception, bool> isTransient,
        Func<TimeSpan, Task>? delayAsync = null)
    {
        delayAsync ??= static delay => Task.Delay(delay);

        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                await startAttemptAsync().ConfigureAwait(false);
                return;
            }
            catch (Exception exception)
            {
                bool cleanedUp = await TryCleanupAsync(cleanupAttemptAsync).ConfigureAwait(false);

                // A fresh attempt could overwrite the only handle to a rejected container.
                if (!cleanedUp || attempt == MaxAttempts || !isTransient(exception))
                {
                    throw;
                }

                Console.WriteLine(
                    $"[ContainerStartupRetry] Transient container startup failure on attempt {attempt}; retrying with fresh resources: {exception.Message}");

                await delayAsync(GetRetryDelay(attempt)).ConfigureAwait(false);
            }
        }
    }

    internal static bool IsKnownTransient(Exception exception)
    {
        return IsPortBindingCollision(exception) ||
        IsKafkaStartupScriptBusy(exception) ||
        IsRegistryUnavailable(exception);
    }

    internal static bool IsPortBindingCollision(Exception exception)
    {
        return Contains(exception, static candidate =>
            candidate is DockerApiException &&
            (candidate.Message.Contains("port is already allocated", StringComparison.OrdinalIgnoreCase) ||
             candidate.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase) ||
             candidate.Message.Contains("ports are not available", StringComparison.OrdinalIgnoreCase) ||
             candidate.Message.Contains(
                 "Only one usage of each socket address",
                 StringComparison.OrdinalIgnoreCase)));
    }

    internal static bool IsKafkaStartupScriptBusy(Exception exception)
    {
        return Contains(exception, static candidate =>
            candidate is ContainerNotRunningException &&
            candidate.Message.Contains(
                "/testcontainers.sh: Text file busy",
                StringComparison.Ordinal));
    }

    internal static bool IsRegistryUnavailable(Exception exception)
    {
        return Contains(exception, static candidate =>
        {
            if (candidate is not DockerApiException dockerException)
            {
                return false;
            }

            int statusCode = (int)dockerException.StatusCode;
            if (statusCode is < 500 or > 599)
            {
                return false;
            }

            string message = candidate.Message;
            return (message.Contains("/manifests/", StringComparison.OrdinalIgnoreCase) &&
                    message.Contains("received unexpected HTTP status", StringComparison.OrdinalIgnoreCase)) ||
                   (message.Contains("/v2/", StringComparison.OrdinalIgnoreCase) &&
                    s_registryTimeouts.Any(timeout => message.Contains(timeout, StringComparison.OrdinalIgnoreCase)));
        });
    }

    // Docker daemon wording when the registry does not answer in time (Go net/http errors).
    private static readonly string[] s_registryTimeouts =
    [
        "context deadline exceeded",
        "Client.Timeout exceeded",
        "TLS handshake timeout",
        "i/o timeout"
    ];

    private static TimeSpan GetRetryDelay(int failedAttempt)
    {
        return failedAttempt switch
        {
            1 => TimeSpan.FromSeconds(5),
            _ => TimeSpan.FromSeconds(15)
        };
    }

    private static bool Contains(Exception exception, Func<Exception, bool> predicate)
    {
        if (predicate(exception))
        {
            return true;
        }

        return exception switch
        {
            AggregateException aggregateException =>
                aggregateException.InnerExceptions.Any(inner => Contains(inner, predicate)),
            { InnerException: not null } => Contains(exception.InnerException, predicate),
            _ => false
        };
    }

    private static async ValueTask<bool> TryCleanupAsync(Func<ValueTask> cleanupAttemptAsync)
    {
        try
        {
            await cleanupAttemptAsync().ConfigureAwait(false);
            return true;
        }
        catch (Exception cleanupException)
        {
            Console.Error.WriteLine(
                $"[ContainerStartupRetry] Failed to clean up a rejected startup attempt: {cleanupException}");
            return false;
        }
    }
}
