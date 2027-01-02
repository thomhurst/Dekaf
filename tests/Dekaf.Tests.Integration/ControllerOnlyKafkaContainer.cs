using System.Net;
using System.Net.Sockets;
using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using TUnit.Core.Interfaces;

namespace Dekaf.Tests.Integration;

public sealed class ControllerOnlyKafkaContainer : IAsyncInitializer, IAsyncDisposable
{
    // Fixed and below the container's outgoing port range (32768 and up). Inside that range, any
    // socket in the container can take the port before Kafka binds it, and Kafka then exits.
    private const int ControllerPort = 9093;

    private int _hostPort;
    private IContainer? _container;

    public string BootstrapControllers => $"127.0.0.1:{_hostPort}";

    // The controller advertises its host port, so the port is chosen before Docker binds it and
    // another container can take it in between. Each attempt probes a fresh port.
    public Task InitializeAsync()
    {
        return ContainerStartupRetry.RunAsync(
            async () =>
            {
                _hostPort = GetFreeTcpPort();
                _container = CreateContainer();
                await _container.StartAsync().ConfigureAwait(false);
            },
            DisposeAsync,
            ContainerStartupRetry.IsKnownTransient);
    }

    private IContainer CreateContainer()
    {
        // Kafka 4.0's Docker launcher rejects KAFKA_ADVERTISED_LISTENERS on controllers.
        // Configure Kafka directly so discovery returns the endpoint reachable from the host.
        string config = $"""
            process.roles=controller
            node.id=1
            controller.quorum.voters=1@localhost:{ControllerPort}
            controller.listener.names=CONTROLLER
            listeners=CONTROLLER://0.0.0.0:{ControllerPort}
            advertised.listeners=CONTROLLER://{BootstrapControllers}
            listener.security.protocol.map=CONTROLLER:PLAINTEXT
            log.dirs=/tmp/controller-logs
            """;

        return new ContainerBuilder($"apache/kafka:{KafkaContainerDefault.ImageTag}")
            .WithName($"dekaf-controller-only-{Guid.NewGuid():N}")
            .WithPortBinding(_hostPort, ControllerPort)
            .WithEnvironment("KAFKA_HEAP_OPTS", "-Xmx384m -Xms384m")
            .WithResourceMapping(Encoding.UTF8.GetBytes(config), FilePath.Of("/tmp/controller.properties"))
            .WithEntrypoint("/bin/bash")
            .WithCommand("-ec", "/opt/kafka/bin/kafka-storage.sh format -t MkU3OEVBNTcwNTJENDM2Qk -c /tmp/controller.properties; exec /opt/kafka/bin/kafka-server-start.sh /tmp/controller.properties")
            // The controller enables request processing before its FeaturesPublisher has loaded
            // the formatted metadata.version. Until then it reports the minimum version and
            // rejects DescribeCluster with "Direct-to-controller communication is not supported
            // with the current MetadataVersion", so wait for the publisher to load it as well.
            // Kafka 4.0 logs the features as "Features(...)", later versions as
            // "FinalizedFeatures[...]".
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilInternalTcpPortIsAvailable(ControllerPort)
                .UntilMessageIsLogged(@"Loaded new metadata \w*Features[\[(]metadataVersion="))
            .Build();
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }

        _container = null;
    }

    private static int GetFreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }
}
