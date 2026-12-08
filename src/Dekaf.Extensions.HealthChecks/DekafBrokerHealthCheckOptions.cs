namespace Dekaf.Extensions.HealthChecks;

/// <summary>
/// Options for the Dekaf broker connectivity health check.
/// </summary>
public sealed class DekafBrokerHealthCheckOptions
{
    /// <summary>
    /// The timeout for the broker connectivity check.
    /// Default is 5 seconds.
    /// </summary>
    /// <remarks>
    /// Must be greater than zero and at most 4,294,967,294 milliseconds (about 49.7 days),
    /// or <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> for no timeout.
    /// </remarks>
    public TimeSpan Timeout
    {
        get; init;
    } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Validates the options.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <see cref="Timeout"/> is outside its valid range.
    /// </exception>
    public void Validate()
    {
        HealthCheckTimeout.Validate(Timeout);
    }
}
