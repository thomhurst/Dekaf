using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Dekaf.Security;
using DotNet.Testcontainers.Builders;
using Testcontainers.Kafka;
using TUnit.Core.Interfaces;

namespace Dekaf.Tests.Integration.Security;

/// <summary>
/// Kafka container configured with SSL/TLS encryption for integration testing.
/// Generates test certificates at startup, mounts them into the container,
/// and configures Kafka to use SSL listeners.
///
/// Uses PEM-based SSL configuration (supported in Kafka 3.x+) to avoid
/// needing Java keytool for JKS keystore generation.
///
/// The container exposes an SSL listener on the external port and uses
/// PLAINTEXT for inter-broker communication (controller).
/// </summary>
public class TlsKafkaContainer : IAsyncInitializer, IAsyncDisposable
{
    private const ushort KafkaContainerPort = 9092;
    private const string ServerKeystoreContainerPath = "/etc/kafka/secrets/server.p12";
    private KafkaContainer? _container;
    private TestCertificateGenerator? _certGenerator;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _createdTopics = new();

    /// <summary>
    /// The SSL bootstrap servers connection string.
    /// </summary>
    public string BootstrapServers
    {
        get; private set;
    } = string.Empty;

    /// <summary>
    /// The test certificate generator providing CA, server, and client certificates.
    /// </summary>
    internal TestCertificateGenerator CertificateGenerator =>
        _certGenerator ?? throw new InvalidOperationException("Container not initialized");

    /// <summary>
    /// The CA certificate for validating the server's certificate.
    /// </summary>
    public X509Certificate2 CaCertificate => CertificateGenerator.CaCertificate;

    /// <summary>
    /// The client certificate for mutual TLS authentication.
    /// </summary>
    public X509Certificate2 ClientCertificate => CertificateGenerator.ClientCertificate;

    /// <summary>
    /// Path to the CA certificate PEM file on the host.
    /// </summary>
    public string CaCertPemPath => CertificateGenerator.CaCertPemPath;

    /// <summary>
    /// Path to the client certificate PEM file on the host.
    /// </summary>
    public string ClientCertPemPath => CertificateGenerator.ClientCertPemPath;

    /// <summary>
    /// Path to the client private key PEM file on the host.
    /// </summary>
    public string ClientKeyPemPath => CertificateGenerator.ClientKeyPemPath;

    public async Task InitializeAsync()
    {
        Console.WriteLine("[TlsKafkaContainer] Generating test certificates...");
        _certGenerator = new TestCertificateGenerator();

        Console.WriteLine("[TlsKafkaContainer] Starting TLS-enabled Kafka container...");

        // Container paths for certificate files
        const string ContainerCertDir = "/etc/kafka/secrets";
        const string CaCertContainerPath = $"{ContainerCertDir}/ca-cert.pem";
        const string ServerCertContainerPath = $"{ContainerCertDir}/server-cert.pem";
        const string ServerKeyContainerPath = $"{ContainerCertDir}/server-key.pem";
        const string TruststoreContainerPath = $"{ContainerCertDir}/truststore.p12";
        const string ClientCertContainerPath = $"{ContainerCertDir}/client-cert.pem";
        const string ClientKeyContainerPath = $"{ContainerCertDir}/client-key.pem";

        // Export server cert and key as PEM for mounting
        string serverCertPemPath = Path.Combine(_certGenerator.CertificateDirectory, "server-cert.pem");
        string serverKeyPemPath = Path.Combine(_certGenerator.CertificateDirectory, "server-key.pem");
        TestCertificateGenerator.ExportCertificateToPemFile(_certGenerator.ServerCertificate, serverCertPemPath);
        File.WriteAllText(serverKeyPemPath, _certGenerator.ServerPrivateKeyPem);

        KafkaBuilder builder = new KafkaBuilder("apache/kafka:4.0.2")
            .WithVendor(KafkaVendor.ApacheSoftwareFoundation) // see KafkaTestContainer
            .WithEnvironment("KAFKA_HEAP_OPTS", "-Xmx512m -Xms512m")
            // SSL listener configuration
            // The Testcontainers KafkaBuilder manages KAFKA_LISTENERS and KAFKA_LISTENER_SECURITY_PROTOCOL_MAP
            // internally. We override the security protocol map to make the external listener use SSL.
            .WithEnvironment("KAFKA_LISTENER_SECURITY_PROTOCOL_MAP", "PLAINTEXT:SSL,BROKER:PLAINTEXT,CONTROLLER:PLAINTEXT")
            // SSL configuration using PKCS12 keystore (Kafka supports PKCS12 natively)
            .WithEnvironment("KAFKA_SSL_KEYSTORE_TYPE", "PKCS12")
            .WithEnvironment("KAFKA_SSL_KEYSTORE_LOCATION", ServerKeystoreContainerPath)
            .WithEnvironment("KAFKA_SSL_KEYSTORE_PASSWORD", TestCertificateGenerator.StorePassword)
            .WithEnvironment("KAFKA_SSL_KEY_PASSWORD", TestCertificateGenerator.StorePassword)
            // Use a PEM truststore (the CA cert) rather than PKCS12: a .NET-exported cert-only
            // PKCS12 has no key entry, so Java loads it with zero trust anchors and then rejects
            // every client certificate during mTLS ("trustAnchors parameter must be non-empty").
            .WithEnvironment("KAFKA_SSL_TRUSTSTORE_TYPE", "PEM")
            .WithEnvironment("KAFKA_SSL_TRUSTSTORE_LOCATION", CaCertContainerPath)
            // Enable client authentication for mTLS tests (requested but not required)
            .WithEnvironment("KAFKA_SSL_CLIENT_AUTH", "requested")
            // Endpoint identification disabled for test certificates
            .WithEnvironment("KAFKA_SSL_ENDPOINT_IDENTIFICATION_ALGORITHM", "")
            // Mount certificate files into the container. The byte[] overload copies content to an
            // exact file path; the string-path overload bind-mounts and can create a directory at
            // the target on some Docker hosts (e.g. Windows).
            .WithResourceMapping(File.ReadAllBytes(_certGenerator.CaCertPemPath), FilePath.Of(CaCertContainerPath))
            .WithResourceMapping(File.ReadAllBytes(serverCertPemPath), FilePath.Of(ServerCertContainerPath))
            .WithResourceMapping(File.ReadAllBytes(serverKeyPemPath), FilePath.Of(ServerKeyContainerPath))
            .WithResourceMapping(File.ReadAllBytes(_certGenerator.ServerKeystorePath), FilePath.Of(ServerKeystoreContainerPath))
            .WithResourceMapping(File.ReadAllBytes(_certGenerator.ServerTruststorePath), FilePath.Of(TruststoreContainerPath))
            .WithResourceMapping(File.ReadAllBytes(_certGenerator.ClientCertPemPath), FilePath.Of(ClientCertContainerPath))
            .WithResourceMapping(File.ReadAllBytes(_certGenerator.ClientKeyPemPath), FilePath.Of(ClientKeyContainerPath))
            .WithCommand(KafkaTestContainer.StartupCommandOverride);

        // Rotation restarts the broker on the same endpoint. Choose a fresh fixed
        // binding if Docker loses the port race during initial startup.
        await ContainerStartupRetry.RunAsync(
            async () =>
            {
                _container = builder.WithPortBinding(GetFreeTcpPort(), KafkaContainerPort).Build();
                await _container.StartAsync();
                BootstrapServers = _container.GetBootstrapAddress();
            },
            DisposeContainerAsync,
            ContainerStartupRetry.IsPortBindingCollision);

        Console.WriteLine($"[TlsKafkaContainer] TLS Kafka started at {BootstrapServers}");

        await WaitForKafkaSslAsync();
    }

    /// <summary>
    /// Restarts the same broker after replacing its TLS server keystore.
    /// Broker data and the mapped endpoint are retained across the restart.
    /// The keystore also holds <paramref name="intermediateCertificates"/>, so the broker sends
    /// them in the handshake after its own certificate.
    /// </summary>
    public async Task RestartWithServerCertificateAsync(
        X509Certificate2 serverCertificate,
        params X509Certificate2[] intermediateCertificates)
    {
        KafkaContainer container = _container ?? throw new InvalidOperationException("Container not initialized");
        if (!serverCertificate.HasPrivateKey)
        {
            throw new ArgumentException("The server certificate must contain its private key.", nameof(serverCertificate));
        }

        // Public-only intermediates: a second key entry in the keystore would be ambiguous to Kafka.
        var keystore = new X509Certificate2Collection(serverCertificate);
        foreach (X509Certificate2 intermediate in intermediateCertificates)
        {
            keystore.Add(TestCertificateGenerator.LoadCertificate(intermediate.RawData));
        }

        byte[] keystoreBytes;
        try
        {
            keystoreBytes = keystore.Export(X509ContentType.Pfx, TestCertificateGenerator.StorePassword)!;
        }
        finally
        {
            for (int i = 1; i < keystore.Count; i++)
            {
                keystore[i].Dispose();
            }
        }

        await container.StopAsync();
        // Testcontainers copies its startup script after Docker starts the broker. Clear the old
        // script so the startup command waits for this start's copy before trying to execute it.
        await container.CopyAsync([], KafkaBuilder.StartupScriptFilePath);
        await container.CopyAsync(keystoreBytes, ServerKeystoreContainerPath);
        await container.StartAsync();
        try
        {
            // The restarted broker cannot re-register until its previous session expires
            // (DUPLICATE_BROKER_REGISTRATION for about broker.session.timeout.ms, 9s by default),
            // so a 10-attempt budget races that delay. Use the full startup budget.
            await WaitForKafkaSslAsync();
        }
        catch
        {
            (string? stdout, string? stderr) = await container.GetLogsAsync();
            Console.WriteLine($"[TlsKafkaContainer] Kafka stdout after failed restart:{Environment.NewLine}{stdout}");
            Console.WriteLine($"[TlsKafkaContainer] Kafka stderr after failed restart:{Environment.NewLine}{stderr}");
            throw;
        }
    }

    private static int GetFreeTcpPort()
    {
        var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>
    /// A TlsConfig suitable for connecting to this container with CA-based server validation.
    /// </summary>
    private TlsConfig? _defaultTlsConfig;
    public TlsConfig DefaultTlsConfig =>
        _defaultTlsConfig ??= new TlsConfig
        {
            CaCertificateObject = CaCertificate,
            ValidateServerCertificate = true,
            TargetHost = "localhost"
        };

    private async Task WaitForKafkaSslAsync(int maxAttempts = 30)
    {
        Console.WriteLine("[TlsKafkaContainer] Waiting for Kafka SSL listener to be ready...");

        BootstrapServerList.Endpoint endpoint = BootstrapServerList.Parse(BootstrapServers);

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(endpoint.Host, endpoint.Port);
                if (client.Connected)
                {
                    // Perform an actual TLS handshake to verify the SSL listener is fully ready.
                    // We accept any certificate during this probe since we only care that the
                    // SSL listener is up and performing TLS handshakes.
                    await using NetworkStream networkStream = client.GetStream();
#pragma warning disable CA5359 // Intentionally accepting any cert for SSL readiness probe
                    using var sslStream = new SslStream(
                        networkStream,
                        leaveInnerStreamOpen: true,
                        (_, _, _, _) => true);
#pragma warning restore CA5359

                    await sslStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = endpoint.Host
                    });

                    Console.WriteLine("[TlsKafkaContainer] Kafka SSL listener is accepting TLS connections");
                    return;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[TlsKafkaContainer] SSL probe attempt {attempt}/{maxAttempts} failed: {ex.Message}");
            }

            await Task.Delay(1000);
        }

        throw new InvalidOperationException($"Kafka SSL listener not ready after {maxAttempts} attempts");
    }

    /// <summary>
    /// Creates a unique topic for a test and returns the topic name.
    /// Uses the admin client with TLS to create the topic.
    /// </summary>
    public async Task<string> CreateTestTopicAsync(int partitions = 1)
    {
        string topicName = $"test-tls-topic-{Guid.NewGuid():N}";
        await CreateTopicAsync(topicName, partitions);
        return topicName;
    }

    /// <summary>
    /// Creates a topic with the specified name via the admin client.
    /// </summary>
    public async Task CreateTopicAsync(string topicName, int partitions = 1, int replicationFactor = 1)
    {
        if (!_createdTopics.TryAdd(topicName, 0))
        {
            Console.WriteLine($"[TlsKafkaContainer] Topic '{topicName}' already created");
            return;
        }

        Console.WriteLine($"[TlsKafkaContainer] Creating topic '{topicName}' with {partitions} partition(s)...");

        await using Admin.IAdminClient adminClient = Kafka.CreateAdminClient()
            .WithBootstrapServers(BootstrapServers)
            .UseTls(DefaultTlsConfig)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();

        await adminClient.CreateTopicsAsync([
            new Dekaf.Admin.NewTopic
            {
                Name = topicName,
                NumPartitions = partitions,
                ReplicationFactor = (short)replicationFactor
            }
        ]);

        // Poll for topic metadata propagation instead of using a fixed delay
        await WaitForTopicAsync(adminClient, topicName);
        Console.WriteLine($"[TlsKafkaContainer] Topic '{topicName}' created");
    }

    /// <summary>
    /// Polls ListTopicsAsync until the specified topic appears, with timeout.
    /// </summary>
    internal static async Task WaitForTopicAsync(Dekaf.Admin.IAdminClient adminClient, string topicName, int timeoutSeconds = 30)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);

        while (DateTime.UtcNow < deadline)
        {
            IReadOnlyList<Admin.TopicListing> topics = await adminClient.ListTopicsAsync();
            if (topics.Any(t => t.Name == topicName))
            {
                return;
            }

            await Task.Delay(500);
        }

        throw new InvalidOperationException($"Topic '{topicName}' did not appear in metadata within {timeoutSeconds}s");
    }

    private async ValueTask DisposeContainerAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
            _container = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DisposeContainerAsync();
        _certGenerator?.Dispose();
        GC.SuppressFinalize(this);
    }
}
