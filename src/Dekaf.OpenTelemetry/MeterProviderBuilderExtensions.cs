using Dekaf.Diagnostics;
using OpenTelemetry.Metrics;

namespace Dekaf.OpenTelemetry;

/// <summary>
/// Extension methods for registering Dekaf metrics instrumentation with OpenTelemetry.
/// </summary>
public static class MeterProviderBuilderExtensions
{
    // Dekaf.OpenTelemetry does not reference the packages that own these meters.
    // OpenTelemetryExtensionTests fails if a name stops matching its meter.
    private const string StreamsMeterName = "Dekaf.Streams";
    private const string OutboxMeterName = "Dekaf.Outbox";

    /// <summary>
    /// Adds the metrics of every Dekaf package: the producer and consumer clients (<c>Dekaf</c>),
    /// Kafka Streams applications (<c>Dekaf.Streams</c>) and the transactional outbox relay
    /// (<c>Dekaf.Outbox</c>).
    /// </summary>
    /// <remarks>
    /// A meter that the application does not use adds nothing. Collecting the outbox backlog
    /// gauges makes the relay query its store periodically.
    /// </remarks>
    /// <param name="builder">The <see cref="MeterProviderBuilder"/> to configure.</param>
    /// <returns>The builder for chaining.</returns>
    public static MeterProviderBuilder AddDekafInstrumentation(this MeterProviderBuilder builder)
    {
        return builder.AddMeter(DekafDiagnostics.MeterName, StreamsMeterName, OutboxMeterName);
    }
}
