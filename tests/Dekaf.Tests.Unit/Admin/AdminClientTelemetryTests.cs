using System.Reflection;
using Dekaf.Admin;
using Dekaf.Metadata;
using Dekaf.Protocol.Messages;
using Dekaf.Telemetry;

namespace Dekaf.Tests.Unit.Admin;

public sealed class AdminClientTelemetryTests
{
    private static readonly MethodInfo s_ensureInitializedMethod = typeof(AdminClient)
        .GetMethod("EnsureInitializedAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly FieldInfo s_metadataManagerField = typeof(AdminClient)
        .GetField("_metadataManager", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly FieldInfo s_telemetryManagerField = typeof(AdminClient)
        .GetField("_telemetryManager", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly FieldInfo s_telemetryStartedField = typeof(ClientTelemetryManager)
        .GetField("_started", BindingFlags.Instance | BindingFlags.NonPublic)!;

    [Test]
    public async Task EnsureInitializedAsync_AttemptsTelemetryStartOnlyOnceAfterFailure()
    {
        await using var client = new AdminClient(new AdminClientOptions
        {
            BootstrapServers = ["localhost:9092"],
            RequestTimeoutMs = 100
        });

        var metadataManager = (MetadataManager)s_metadataManagerField.GetValue(client)!;
        metadataManager.Metadata.Update(new MetadataResponse
        {
            Brokers = [],
            ClusterId = "test-cluster",
            ControllerId = -1,
            Topics = []
        });

        var telemetryManager = (ClientTelemetryManager)s_telemetryManagerField.GetValue(client)!;

        // No broker is known yet, which is transient: telemetry stays enabled and its loop retries.
        await InvokeEnsureInitializedAsync(client);
        await Assert.That(telemetryManager.IsDisabled).IsFalse();
        await Assert.That(telemetryManager.IsStarted).IsTrue();

        s_telemetryStartedField.SetValue(telemetryManager, 0);

        await InvokeEnsureInitializedAsync(client);
        await Assert.That(telemetryManager.IsStarted).IsFalse();
    }

    private static async ValueTask InvokeEnsureInitializedAsync(AdminClient client)
    {
        var result = (ValueTask)s_ensureInitializedMethod.Invoke(
            client,
            [CancellationToken.None, nameof(EnsureInitializedAsync_AttemptsTelemetryStartOnlyOnceAfterFailure)])!;
        await result.ConfigureAwait(false);
    }
}
