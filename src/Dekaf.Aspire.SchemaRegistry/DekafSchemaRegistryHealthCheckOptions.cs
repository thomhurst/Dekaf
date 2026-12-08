namespace Dekaf.Aspire;

/// <summary>Options for the Schema Registry health check.</summary>
public sealed class DekafSchemaRegistryHealthCheckOptions
{
    /// <summary>Gets or sets the timeout for listing subjects. The default is 30 seconds.</summary>
    /// <remarks>
    /// Must be greater than zero and at most 4,294,967,294 milliseconds (about 49.7 days),
    /// or <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> for no timeout.
    /// </remarks>
    public TimeSpan Timeout
    {
        get; set;
    } = TimeSpan.FromSeconds(30);
}
