using System.Collections.Concurrent;
using System.Net.Sockets;
using Dekaf.Admin;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Testcontainers.Kafka;
using TUnit.Core.Interfaces;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Shared Kafka container for integration tests.
/// Shared across all tests in the session via ClassDataSource(Shared = SharedType.PerTestSession).
/// Subclasses can customize the container via <see cref="ConfigureBuilder"/> and
/// <see cref="OnAfterInitializeAsync"/>, and override admin client creation via
/// <see cref="CreateAdminClient"/>.
/// </summary>
public abstract class KafkaTestContainer : IAsyncInitializer, IAsyncDisposable
{
    // Testcontainers.Kafka starts the container before its startup callback copies this script.
    // Wait until the copy size stabilizes, then read it through sh instead of directly executing
    // a file that Docker may still hold open for writing (which fails with ETXTBSY on Linux).
    internal const string StartupCommand =
        "while [ ! -s /testcontainers.sh ]; do sleep 0.1; done; " +
        "size=$(wc -c < /testcontainers.sh); sleep 0.1; " +
        "while [ \"$(wc -c < /testcontainers.sh)\" != \"$size\" ]; do " +
        "size=$(wc -c < /testcontainers.sh); sleep 0.1; done; " +
        "exec /bin/sh /testcontainers.sh";

    internal static ComposableEnumerable<string> StartupCommandOverride
    {
        get;
    } =
        new OverwriteEnumerable<string>([StartupCommand]);

    private KafkaContainer? _container;
    protected KafkaContainer? ContainerInstance => _container;

    private KafkaContainer CreateContainer()
    {
        // Keep broker defaults, but allow individual KIP-848 groups to opt into
        // shorter test-only liveness intervals through group configuration.
        // The vendor is explicit because Testcontainers' image-based detection throws in optimized code on
        // .NET 11.0.0: it calls Enum.Equals with a null vendor (dotnet/runtime#133817). Remove with #4107.
        KafkaBuilder builder = ConfigureBuilder(new KafkaBuilder(ContainerName)
            .WithVendor(KafkaVendor.ApacheSoftwareFoundation)
            .WithEnvironment("KAFKA_HEAP_OPTS", "-Xmx512m -Xms512m")     // Limit JVM heap for CI runners
            .WithEnvironment("KAFKA_LOG_RETENTION_MS", "30000")           // Delete segments after 30s
            .WithEnvironment("KAFKA_LOG_RETENTION_CHECK_INTERVAL_MS", "10000") // Check every 10s
            .WithEnvironment("KAFKA_LOG_SEGMENT_BYTES", "1048576")        // 1MB segments for faster rotation
            .WithEnvironment("KAFKA_LOG_CLEANUP_POLICY", "delete")
            .WithEnvironment("KAFKA_GROUP_CONSUMER_MIN_SESSION_TIMEOUT_MS", "6000")
            .WithEnvironment("KAFKA_GROUP_CONSUMER_MIN_HEARTBEAT_INTERVAL_MS", "1000"));

        return builder
            .WithCommand(StartupCommandOverride)
            .Build();
    }

    private readonly ConcurrentDictionary<string, byte> _createdTopics = new();

    public abstract string ContainerName
    {
        get;
    }
    public abstract int Version
    {
        get;
    }

    /// <summary>
    /// The Kafka bootstrap servers connection string.
    /// </summary>
    public string BootstrapServers
    {
        get; protected set;
    } = string.Empty;

    /// <summary>
    /// Hook to customize the <see cref="KafkaBuilder"/> before the container is built.
    /// Subclasses can override to add environment variables (e.g., SASL configuration).
    /// </summary>
    protected virtual KafkaBuilder ConfigureBuilder(KafkaBuilder builder)
    {
        return builder;
    }

    /// <summary>
    /// Hook called after the container is started and ready for TCP connections.
    /// Subclasses can override for post-startup setup (e.g., creating SCRAM credentials).
    /// </summary>
    protected virtual ValueTask OnAfterInitializeAsync()
    {
        return default;
    }

    /// <summary>
    /// Creates an admin client configured for this container.
    /// Subclasses can override to add authentication (e.g., SASL credentials).
    /// The caller is responsible for disposing the returned client (use <c>await using</c>).
    /// </summary>
    public virtual IAdminClient CreateAdminClient()
    {
        return Kafka.CreateAdminClient()
            .WithBootstrapServers(BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();
    }

    public virtual async Task InitializeAsync()
    {
        Console.WriteLine("[KafkaTestContainer] Starting Kafka container via Testcontainers...");

        await ContainerStartupRetry.RunAsync(
            async () =>
            {
                _container = CreateContainer();
                await _container.StartAsync().ConfigureAwait(false);
            },
            ResetContainerAsync,
            ContainerStartupRetry.IsKnownTransient).ConfigureAwait(false);

        BootstrapServers = _container!.GetBootstrapAddress();

        Console.WriteLine($"[KafkaTestContainer] Kafka started at {BootstrapServers}");

        await WaitForKafkaAsync().ConfigureAwait(false);
        await OnAfterInitializeAsync().ConfigureAwait(false);
    }

    private async Task WaitForKafkaAsync()
    {
        Console.WriteLine("[KafkaTestContainer] Waiting for Kafka to be ready...");
        const int MaxAttempts = 30;

        BootstrapServerList.Endpoint endpoint = BootstrapServerList.Parse(BootstrapServers);

        for (int attempt = 0; attempt < MaxAttempts; attempt++)
        {
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(endpoint.Host, endpoint.Port).ConfigureAwait(false);
                Console.WriteLine("[KafkaTestContainer] Kafka is accepting connections");
                return;
            }
            catch
            {
                // Ignore and retry
            }

            await Task.Delay(1000).ConfigureAwait(false);
        }

        throw new InvalidOperationException($"Kafka not ready after {MaxAttempts} attempts");
    }

    /// <summary>
    /// Creates a unique topic for a test and returns the topic name.
    /// </summary>
    /// <param name="partitions">The number of partitions.</param>
    /// <param name="keepOldRecords">
    /// Turns off retention by age. Set it when the test reads back records whose timestamps are in the past. The
    /// broker deletes records older than 30 seconds, by their timestamp, every 10 seconds.
    /// </param>
    public async Task<string> CreateTestTopicAsync(int partitions = 1, bool keepOldRecords = false)
    {
        string topicName = $"test-topic-{Guid.NewGuid():N}";
        await CreateTopicAsync(topicName, partitions, keepOldRecords: keepOldRecords).ConfigureAwait(false);
        return topicName;
    }

    /// <summary>
    /// Creates a topic with the specified name.
    /// </summary>
    public async Task CreateTopicAsync(
        string topicName, int partitions = 1, int replicationFactor = 1, bool keepOldRecords = false)
    {
        // Use TryAdd for thread-safe check-and-add operation
        // If already exists, TryAdd returns false and we skip creation
        if (!_createdTopics.TryAdd(topicName, 0))
        {
            Console.WriteLine($"[KafkaTestContainer] Topic '{topicName}' already created");
            return;
        }

        Console.WriteLine($"[KafkaTestContainer] Creating topic '{topicName}' with {partitions} partition(s)...");

        await CreateTopicViaAdminClientAsync(topicName, partitions, replicationFactor, keepOldRecords).ConfigureAwait(false);

        Console.WriteLine($"[KafkaTestContainer] Topic '{topicName}' created");
    }

    private async Task CreateTopicViaAdminClientAsync(
        string topicName, int partitions, int replicationFactor, bool keepOldRecords)
    {
        await using IAdminClient adminClient = CreateAdminClient();

        // CreateTopicsAsync now refreshes metadata after creation,
        // so the topic is immediately visible in ListTopicsAsync.
        await adminClient.CreateTopicsAsync([
            new NewTopic
            {
                Name = topicName,
                NumPartitions = partitions,
                ReplicationFactor = (short)replicationFactor,
                Configs = keepOldRecords ? new Dictionary<string, string> { ["retention.ms"] = "-1" } : null
            }
        ]).ConfigureAwait(false);
    }

    /// <summary>
    /// Polls until the specified topic appears in the broker's topic list.
    /// </summary>
    public async Task WaitForTopicReadyAsync(string topicName, int maxAttempts = 30)
    {
        await using IAdminClient adminClient = CreateAdminClient();

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                IReadOnlyList<TopicListing> topics = await adminClient.ListTopicsAsync().ConfigureAwait(false);
                if (topics.Any(t => t.Name == topicName))
                {
                    return;
                }
            }
            catch
            {
                // Metadata not yet available, retry
            }

            await Task.Delay(500).ConfigureAwait(false);
        }

        throw new InvalidOperationException($"Topic '{topicName}' not visible in metadata after {maxAttempts} attempts");
    }

    /// <summary>
    /// Polls until an admin client can list topics, i.e. the authenticated connection path is
    /// fully ready (the base <see cref="WaitForKafkaAsync"/> only checks raw TCP connectivity).
    /// On timeout the broker log tail and last client error are included to aid CI triage.
    /// </summary>
    /// <param name="label">A short label identifying the auth path, used in logs/errors.</param>
    /// <param name="adminFactory">Factory for the admin client to probe with; defaults to <see cref="CreateAdminClient"/>.</param>
    /// <param name="maxAttempts">Maximum number of poll attempts (1s apart).</param>
    protected async Task WaitForAdminReadyAsync(string label, Func<IAdminClient>? adminFactory = null, int maxAttempts = 30)
    {
        Func<IAdminClient> factory = adminFactory ?? CreateAdminClient;
        Console.WriteLine($"[{GetType().Name}] Waiting for {label} authentication to be ready...");

        Exception? lastError = null;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                IAdminClient adminClient = factory();
                await using (adminClient.ConfigureAwait(false))
                {
                    await adminClient.ListTopicsAsync().ConfigureAwait(false);
                    Console.WriteLine($"[{GetType().Name}] Kafka is ready ({label} authentication successful)");
                    return;
                }
            }
            catch (Exception ex)
            {
                lastError = ex;
            }

            await Task.Delay(1000).ConfigureAwait(false);
        }

        throw new InvalidOperationException(
            $"{label}: Kafka not ready for authentication after {maxAttempts} attempts. " +
            $"Last client error: {lastError?.Message}.{await TryGetBrokerLogTailAsync().ConfigureAwait(false)}");
    }

    /// <summary>
    /// Creates SCRAM-SHA-256 and SCRAM-SHA-512 credentials for the given user via the admin client.
    /// SCRAM credentials live in KRaft metadata and must be created after the broker starts. Each
    /// mechanism is upserted in its own request (Kafka rejects two alterations for the same user
    /// in one request).
    /// </summary>
    protected async Task CreateScramCredentialsAsync(string user, string password, int iterations = 4096)
    {
        await using IAdminClient adminClient = CreateAdminClient();
        foreach (ScramMechanism mechanism in new[] { ScramMechanism.ScramSha256, ScramMechanism.ScramSha512 })
        {
            await adminClient.AlterUserScramCredentialsAsync(
            [
                new UserScramCredentialUpsertion
                {
                    User = user,
                    Mechanism = mechanism,
                    Iterations = iterations,
                    Password = password
                }
            ]).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Hook for subclasses to apply transport security (e.g. TLS) to admin clients the base class
    /// builds. The default applies none.
    /// </summary>
    protected virtual AdminClientBuilder ApplyTransportSecurity(AdminClientBuilder builder)
    {
        return builder;
    }

    /// <summary>
    /// Builds an admin client authenticated with the given SCRAM mechanism, used to verify SCRAM
    /// credentials have propagated after <see cref="CreateScramCredentialsAsync"/>.
    /// </summary>
    protected IAdminClient CreateScramAdminClient(ScramMechanism mechanism, string user, string password)
    {
        AdminClientBuilder builder = ApplyTransportSecurity(Kafka.CreateAdminClient()
            .WithBootstrapServers(BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()));
        builder = mechanism == ScramMechanism.ScramSha256
            ? builder.WithSaslScramSha256(user, password)
            : builder.WithSaslScramSha512(user, password);
        return builder.Build();
    }

    protected virtual async Task<string> TryGetBrokerLogTailAsync()
    {
        return _container is null
            ? string.Empty
            : await TryGetContainerLogTailAsync(_container).ConfigureAwait(false);
    }

    protected static async Task<string> TryGetContainerLogTailAsync(IContainer container)
    {
        try
        {
            (string? stdout, string? stderr) = await container.GetLogsAsync().ConfigureAwait(false);
            return $"\nBroker stdout tail:\n{Tail(stdout, 4000)}\nBroker stderr tail:\n{Tail(stderr, 2000)}";
        }
        catch
        {
            return string.Empty;
        }

        static string Tail(string value, int maxChars)
        {
            return string.IsNullOrEmpty(value) || value.Length <= maxChars ? value : value[^maxChars..];
        }
    }

    public virtual async ValueTask DisposeAsync()
    {
        await ResetContainerAsync().ConfigureAwait(false);

        GC.SuppressFinalize(this);
    }

    private async ValueTask ResetContainerAsync()
    {
        KafkaContainer? container = _container;
        _container = null;

        if (container is not null)
        {
            await container.DisposeAsync().ConfigureAwait(false);
        }
    }
}
