using System.Text;
using Dekaf.Admin;
using Dekaf.StressTests.Metrics;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Images;
using DotNet.Testcontainers.Networks;
using Testcontainers.Kafka;

namespace Dekaf.StressTests.Infrastructure;

/// <summary>
/// Manages Kafka environment for stress tests.
/// Supports external Kafka (via KAFKA_BOOTSTRAP_SERVERS env var), single-broker Testcontainers,
/// and multi-broker KRaft clusters.
/// </summary>
internal sealed class KafkaEnvironment : IAsyncDisposable
{
    internal const string KafkaImage = "apache/kafka:4.3.1";
    internal static ConsensusProtocol SingleBrokerConsensusProtocol
    {
        get;
    } = ConsensusProtocol.KRaft;

    // Raw ContainerBuilder has no Kafka-aware readiness check, so "started" would
    // otherwise mean only "container running" — brokers still forming the KRaft quorum
    // reset incoming connections, and ready-check clients log metadata-initialization
    // failures. RECOVERY→RUNNING is the broker-unfenced transition: the broker is
    // registered and serving. Shared by every raw-builder broker container here.
    internal static IWaitForContainerOS BrokerServingWaitStrategy()
    {
        return Wait.ForUnixContainer().UntilMessageIsLogged(".*Transitioning from RECOVERY to RUNNING.*");
    }

    // Testcontainers.Kafka emits a trailing comma in KAFKA_ADVERTISED_LISTENERS
    // when no extra listener is configured. Kafka 4.2+ rejects that empty value.
    private static readonly byte[] s_runWrapperScript = Encoding.UTF8.GetBytes(
        "#!/bin/bash\n" +
        ". /etc/kafka/docker/bash-config\n" +
        "export KAFKA_ADVERTISED_LISTENERS=$(echo \"$KAFKA_ADVERTISED_LISTENERS\" | sed 's/,$//')\n" +
        ". /etc/kafka/docker/configureDefaults\n" +
        ". /etc/kafka/docker/configure\n" +
        ". /etc/kafka/docker/launch\n");

    // Retention tuned to balance two constraints:
    // 1. Original 5s retention was too aggressive — caused constant "offset out of range" resets
    // 2. Long time-based retention (e.g. 30 min) would retain ~360 GB at high throughput,
    //    exhausting disk/memory on CI runners
    // Solution: byte-based retention (64 MB/partition × 6 partitions ≈ 384 MB max disk) is
    // the primary bound. Time-based retention (5 min) is a secondary backstop. Small 16 MB
    // segments let Kafka reclaim space incrementally as the consumer keeps up.
    //
    // The 500ms check interval is load-bearing: producers push ~1 GB/s, so disk usage can
    // overshoot the retention caps by roughly (produce rate × check interval) between
    // sweeps. A 10s interval meant ~10 GB overshoot windows — more than the broker tmpfs —
    // which filled the log dir and halted ingestion seconds into producer runs.
    //
    // The 1s initial task delay is equally load-bearing: LogManager runs its first
    // retention sweep only after log.initial.task.delay.ms (internal config, default
    // 30s; Kafka 3.8+). At ~1 GB/s a 6 GB tmpfs fills in ~5s, so with the default
    // delay the broker died of "No space left on device" before retention ever ran —
    // none of the settings above mattered.
    //
    // The 0ms segment delete delay matters at replication factor 3: every broker ingests
    // the full client byte rate (leader writes + replica fetches), and a nonzero delay
    // leaves already-deleted segments on disk for (produce rate × delay) — ~1.2 GB of
    // dead data per broker at 1s. Retention must win the NET fill race (ingest minus
    // reclaim); a client-side throughput gain of ~15% was enough to fill two of three
    // 6 GB tmpfs mounts in ~40s under the previous 128 MB / 1s / 1s settings, so the
    // margins here are deliberately generous.
    //
    // The 5s replica lag window bounds a stall none of the above can fix: retention
    // only deletes segments below the high watermark, and the high watermark cannot
    // advance past a lagging in-sync follower. On CPU-starved CI brokers (three
    // brokers sharing six cores, each moving the full client byte rate) a follower
    // can lag for the whole replica.lag.time.max.ms window (default 30s) before the
    // ISR sheds it, freezing the deletable set while the leader ingests at full
    // rate — observed as a broker going from 60% to a full 6 GB tmpfs within one
    // 15s disk sample despite 500ms retention sweeps. 5s caps the frozen window at
    // ~1 GB of overshoot. The ISR churn this invites is acceptable: producer
    // scenarios measure client throughput at acks=Leader, not replication durability.
    //
    // Not only log.* retention keys: any broker knob whose job is keeping the log-dir
    // tmpfs bounded belongs here, so both container paths pick it up uniformly.
    //
    // The values live in broker-retention.env, which the workflow-managed single broker
    // also loads (docker run --env-file), so every broker the stress lanes measure runs
    // the same retention settings.
    internal const string RetentionConfigFileName = "broker-retention.env";

    private static readonly Lazy<IReadOnlyList<KeyValuePair<string, string>>> s_retentionConfig = new(() =>
        ParseEnvironmentFile(File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, RetentionConfigFileName))));

    /// <summary>Parses docker --env-file lines: KEY=VALUE, with blank and # lines ignored.</summary>
    internal static IReadOnlyList<KeyValuePair<string, string>> ParseEnvironmentFile(IEnumerable<string> lines)
    {
        var entries = new List<KeyValuePair<string, string>>();
        foreach (string raw in lines)
        {
            string line = raw.Trim();

            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            int separator = line.IndexOf('=');

            if (separator <= 0)
            {
                throw new FormatException($"Expected KEY=VALUE in {RetentionConfigFileName}: '{line}'");
            }

            entries.Add(new KeyValuePair<string, string>(line[..separator], line[(separator + 1)..]));
        }

        return entries;
    }

    // Broker settings for the share-group lanes, on both the bridge and host-network paths.
    private static readonly KeyValuePair<string, string>[] s_shareGroupConfig =
    [
        new("KAFKA_GROUP_SHARE_ENABLE", "true"),
        new("KAFKA_GROUP_COORDINATOR_REBALANCE_PROTOCOLS", "classic,consumer,share"),
        new("KAFKA_SHARE_COORDINATOR_STATE_TOPIC_REPLICATION_FACTOR", "1"),
        new("KAFKA_SHARE_COORDINATOR_STATE_TOPIC_MIN_ISR", "1"),
        new("KAFKA_SHARE_COORDINATOR_STATE_TOPIC_NUM_PARTITIONS", "3"),
    ];

    private const int TelemetryReceiverPort = 8080;

    private static KeyValuePair<string, string>[] TelemetryReceiverConfig()
    {
        return
        [
            new("KAFKA_METRIC_REPORTERS", "dekaf.testing.RecordingTelemetryReporter"),
            new("DEKAF_TELEMETRY_MAX_PAYLOADS", ShareTelemetryObserver.MaximumPayloads.ToString()),
            new("DEKAF_TELEMETRY_MAX_BYTES", ShareTelemetryObserver.MaximumPayloadBytes.ToString()),
        ];
    }

    // The image default (1 GB) is undersized for sustained ~1 GB/s ingestion; give the
    // broker JVM headroom so heap pressure doesn't masquerade as a client bottleneck.
    // Overridable via STRESS_BROKER_HEAP — the same channel as STRESS_BROKER_CPUSET /
    // STRESS_BROKER_TMPFS — so CI keeps this and its workflow-managed single broker in
    // sync from one place.
    private static readonly string s_brokerHeapOpts =
        Environment.GetEnvironmentVariable("STRESS_BROKER_HEAP") ?? "-Xmx2g -Xms2g";

    // Optional broker resource constraints, primarily for CI. STRESS_BROKER_CPUSET pins
    // broker containers to specific cores so the client under test keeps dedicated cores
    // (making the client, not the broker, the measured bottleneck); STRESS_BROKER_TMPFS
    // mounts the Kafka log dir on a tmpfs of the given size (e.g. "4g") so disk I/O
    // never caps broker ingestion.
    private static readonly string? s_brokerCpuset = Environment.GetEnvironmentVariable("STRESS_BROKER_CPUSET");
    private static readonly string? s_brokerTmpfsSize = Environment.GetEnvironmentVariable("STRESS_BROKER_TMPFS");
    private const string KafkaLogDir = "/var/lib/kafka/data";
    private const string KafkaTopicsScript = "/opt/kafka/bin/kafka-topics.sh";

    // STRESS_BROKER_HOST_NETWORK=true runs multi-broker clusters on the host network: at
    // several GB/s of loopback traffic, the bridge network and its published-port proxy add
    // per-byte cost outside either client (the workflow's single broker already runs this
    // way). Opt-in because Docker Desktop does not share the host network by default.
    private static readonly bool s_brokerHostNetwork =
        string.Equals(Environment.GetEnvironmentVariable("STRESS_BROKER_HOST_NETWORK"), "true", StringComparison.OrdinalIgnoreCase);

    private const int ClientPortBase = 29091;
    private const int HostInterBrokerPortBase = 29191;
    private const int HostControllerPortBase = 29291;

    // On the bridge network every node listens on the same container ports and publishes its
    // client port; on the host network the nodes share one network namespace, so every
    // listener gets a distinct port per node.
    internal static string MultiBrokerHostname(int nodeId)
    {
        return $"kafka-{nodeId}";
    }

    internal static int MultiBrokerClientPort(int nodeId)
    {
        return ClientPortBase + nodeId; // 29092, 29093, 29094
    }

    internal static (string Listeners, string AdvertisedListeners) MultiBrokerListeners(int nodeId, bool hostNetwork)
    {
        int clientPort = MultiBrokerClientPort(nodeId);

        if (!hostNetwork)
        {
            return ("PLAINTEXT://0.0.0.0:9092,CONTROLLER://0.0.0.0:9093,EXTERNAL://0.0.0.0:29092",
                $"PLAINTEXT://{MultiBrokerHostname(nodeId)}:9092,EXTERNAL://localhost:{clientPort}");
        }

        int interBrokerPort = HostInterBrokerPortBase + nodeId;
        int controllerPort = HostControllerPortBase + nodeId;
        // Bind wildcard (empty host -> dual-stack [::]:port on Linux, matching the workflow's
        // single broker). Binding "localhost" resolves to IPv4 127.0.0.1 only, so librdkafka
        // clients connecting to "localhost" hit Connection refused on ipv6#[::1] and abort
        // watermark queries when all three broker handles fail their first connect together.
        return ($"PLAINTEXT://:{interBrokerPort},CONTROLLER://:{controllerPort},EXTERNAL://:{clientPort}",
            $"PLAINTEXT://localhost:{interBrokerPort},EXTERNAL://localhost:{clientPort}");
    }

    internal static string MultiBrokerQuorumVoters(int brokerCount, bool hostNetwork)
    {
        return string.Join(",", Enumerable.Range(1, brokerCount).Select(id => hostNetwork
            ? $"{id}@localhost:{HostControllerPortBase + id}"
            : $"{id}@{MultiBrokerHostname(id)}:9093"));
    }

    // The inter-broker listener of node 1, reached from inside a broker container.
    internal static string MultiBrokerInternalBootstrap(bool hostNetwork)
    {
        return hostNetwork ? $"localhost:{HostInterBrokerPortBase + 1}" : $"{MultiBrokerHostname(1)}:9092";
    }

    /// <summary>
    /// The broker log-dir tmpfs size declared via STRESS_BROKER_TMPFS, in bytes, or null
    /// when unset or unparseable (local runs on Docker's default storage). The steady
    /// round-trip log budget derives from this so the workflow's tmpfs sizing stays the
    /// single source of truth for how much unretained data a scenario may leave behind.
    /// </summary>
    internal static long? BrokerTmpfsSizeBytes
    {
        get;
    } = ParseByteSize(s_brokerTmpfsSize);

    // Accepts the docker tmpfs size grammar the workflow uses: bare bytes or a k/m/g
    // (or b) suffix, case-insensitive, e.g. "6g" or "512m".
    internal static long? ParseByteSize(string? value)
    {
        string? trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        long multiplier = char.ToLowerInvariant(trimmed[^1]) switch
        {
            'k' => 1024L,
            'm' => 1024L * 1024,
            'g' => 1024L * 1024 * 1024,
            'b' => 1L,
            _ => 0L
        };
        string digits = multiplier == 0 ? trimmed : trimmed[..^1];
        if (multiplier == 0)
        {
            multiplier = 1;
        }

        return long.TryParse(digits, out long number) && number > 0 ? number * multiplier : null;
    }

    public string BootstrapServers
    {
        get;
    }
    private readonly KafkaContainer? _container;
    private IFutureDockerImage? _telemetryImage;
    public Uri? TelemetryReceiverEndpoint
    {
        get; private init;
    }
    private readonly List<IContainer>? _clusterContainers;
    private readonly INetwork? _network;

    private static readonly Action<CreateContainerParameters>? s_brokerResourceModifier =
        string.IsNullOrEmpty(s_brokerCpuset) && string.IsNullOrEmpty(s_brokerTmpfsSize)
            ? null
            : parameters =>
            {
                parameters.HostConfig ??= new HostConfig();
                if (!string.IsNullOrEmpty(s_brokerCpuset))
                {
                    parameters.HostConfig.CpusetCpus = s_brokerCpuset;
                }

                if (!string.IsNullOrEmpty(s_brokerTmpfsSize))
                {
                    // mode=1777: Kafka images run as a non-root user, which cannot
                    // write to a default root-owned tmpfs mount.
                    parameters.HostConfig.Tmpfs = new Dictionary<string, string>
                    {
                        [KafkaLogDir] = $"rw,size={s_brokerTmpfsSize},mode=1777"
                    };
                }
            };

    private KafkaEnvironment(string bootstrapServers, KafkaContainer? container)
    {
        BootstrapServers = bootstrapServers;
        _container = container;
    }

    private KafkaEnvironment(string bootstrapServers, List<IContainer> clusterContainers, INetwork? network)
    {
        BootstrapServers = bootstrapServers;
        _clusterContainers = clusterContainers;
        _network = network;
    }

    public static async Task<KafkaEnvironment> CreateAsync(int brokerCount = 1, bool enableShareGroups = false, bool enableFollowerRecovery = false, bool enableTelemetryReceiver = false)
    {
        if (enableFollowerRecovery && brokerCount != 3)
        {
            throw new ArgumentException("Follower recovery requires three brokers.", nameof(brokerCount));
        }

        if (enableTelemetryReceiver && (!enableShareGroups || brokerCount != 1))
        {
            throw new ArgumentException("Telemetry stress requires one managed share broker.");
        }

        if (enableShareGroups && brokerCount != 1)
        {
            throw new ArgumentException("The hosted-share lane requires one broker.", nameof(brokerCount));
        }

        string? externalBootstrap = Environment.GetEnvironmentVariable("KAFKA_BOOTSTRAP_SERVERS");
        if (!string.IsNullOrEmpty(externalBootstrap))
        {
            if (enableFollowerRecovery)
            {
                throw new InvalidOperationException("Follower recovery requires a harness-owned rack-aware cluster.");
            }

            if (enableTelemetryReceiver)
            {
                throw new ArgumentException("Telemetry stress requires its managed receiver broker; unset KAFKA_BOOTSTRAP_SERVERS.");
            }

            Console.WriteLine($"Using external Kafka at {externalBootstrap}");
            return new KafkaEnvironment(externalBootstrap, null);
        }

        // On the host network a single broker uses the cluster path too: the Testcontainers
        // Kafka module advertises a mapped port, which host networking does not have.
        if (brokerCount > 1 || (s_brokerHostNetwork && SingleBrokerConsensusProtocol == ConsensusProtocol.KRaft))
        {
            return await CreateClusterAsync(brokerCount, enableFollowerRecovery, enableShareGroups, enableTelemetryReceiver)
                .ConfigureAwait(false);
        }

        return await CreateSingleBrokerAsync(enableShareGroups, enableTelemetryReceiver).ConfigureAwait(false);
    }

    private static async Task<KafkaEnvironment> CreateSingleBrokerAsync(bool enableShareGroups, bool enableTelemetryReceiver)
    {
        Console.WriteLine("Starting Kafka container via Testcontainers...");
        IFutureDockerImage? image = null;
        KafkaContainer? ownedContainer = null;
        try
        {
            if (enableTelemetryReceiver)
            {
                image = await BuildTelemetryImageAsync().ConfigureAwait(false);
            }

            var builder = new KafkaBuilder(image?.FullName ?? KafkaImage);

            if (enableTelemetryReceiver)
            {
                builder = builder.WithPortBinding(TelemetryReceiverPort, true);
                foreach ((string key, string value) in TelemetryReceiverConfig())
                {
                    builder = builder.WithEnvironment(key, value);
                }
            }

            builder = SingleBrokerConsensusProtocol switch
            {
                ConsensusProtocol.KRaft => builder.WithKRaft(),
                ConsensusProtocol.ZooKeeper => builder,
                _ => throw new InvalidOperationException("Unsupported single-broker consensus protocol."),
            };

            builder = builder
                .WithPortBinding(9092, true)
                .WithResourceMapping(s_runWrapperScript, FilePath.Of("/etc/kafka/docker/run"), 0, 0,
                    UnixFileModes.UserRead | UnixFileModes.UserWrite | UnixFileModes.UserExecute |
                    UnixFileModes.GroupRead | UnixFileModes.GroupExecute |
                    UnixFileModes.OtherRead | UnixFileModes.OtherExecute)
                // Explicit log dir so the optional tmpfs mount target always matches
                .WithEnvironment("KAFKA_LOG_DIRS", KafkaLogDir)
                .WithEnvironment("KAFKA_HEAP_OPTS", s_brokerHeapOpts);

            foreach ((string key, string value) in enableShareGroups ? [.. s_shareGroupConfig, .. s_retentionConfig.Value] : s_retentionConfig.Value)
            {
                builder = builder.WithEnvironment(key, value);
            }

            if (s_brokerResourceModifier is { } modifier)
            {
                builder = builder.WithCreateParameterModifier(modifier);
            }

            KafkaContainer container = ownedContainer = builder.Build();

            await container.StartAsync().ConfigureAwait(false);

            string bootstrapServers = container.GetBootstrapAddress();

            Console.WriteLine($"Kafka started at {bootstrapServers}");
            await WaitForKafkaAsync(bootstrapServers).ConfigureAwait(false);

            return new KafkaEnvironment(bootstrapServers, container)
            {
                _telemetryImage = image,
                TelemetryReceiverEndpoint = enableTelemetryReceiver
                    ? new UriBuilder("http", container.Hostname, container.GetMappedPublicPort(TelemetryReceiverPort)).Uri : null
            };
        }
        catch
        {
            try
            {
                if (ownedContainer is not null)
                {
                    await ownedContainer.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                if (image is not null)
                {
                    await image.DisposeAsync().ConfigureAwait(false);
                }
            }

            throw;
        }
    }

    private static async Task<IFutureDockerImage> BuildTelemetryImageAsync()
    {
        IFutureDockerImage image = new ImageFromDockerfileBuilder()
            .WithName($"apache/kafka:dekaf-stress-telemetry-{Guid.NewGuid():N}")
            .WithDockerfileDirectory(Path.Combine(AppContext.BaseDirectory, "TelemetryReceiver"))
            .WithBuildArgument("KAFKA_IMAGE", KafkaImage).Build();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await image.CreateAsync(deadline.Token).ConfigureAwait(false);
        return image;
    }

    private static async Task<KafkaEnvironment> CreateClusterAsync(int brokerCount, bool enableFollowerRecovery,
        bool enableShareGroups, bool enableTelemetryReceiver)
    {
        Console.WriteLine($"Starting {brokerCount}-broker KRaft cluster via Testcontainers ({(s_brokerHostNetwork ? "host" : "bridge")} network)...");

        // The receiver listens on the broker's host port; only the host network exposes it unmapped.
        if (enableTelemetryReceiver && !s_brokerHostNetwork)
        {
            throw new InvalidOperationException("The telemetry receiver on the cluster path requires host networking.");
        }

        IFutureDockerImage? image = enableTelemetryReceiver ? await BuildTelemetryImageAsync().ConfigureAwait(false) : null;
        INetwork? network = null;

        if (!s_brokerHostNetwork)
        {
            network = new NetworkBuilder()
                .WithName($"kafka-stress-{Guid.NewGuid():N}")
                .Build();

            await network.CreateAsync().ConfigureAwait(false);
        }

        var brokerConfig = new List<KeyValuePair<string, string>>(s_retentionConfig.Value);

        if (brokerCount == 1)
        {
            // The defaults (3 replicas, min ISR 2) cannot be met by one broker.
            brokerConfig.Add(new("KAFKA_TRANSACTION_STATE_LOG_REPLICATION_FACTOR", "1"));
            brokerConfig.Add(new("KAFKA_TRANSACTION_STATE_LOG_MIN_ISR", "1"));
        }

        if (enableShareGroups)
        {
            brokerConfig.AddRange(s_shareGroupConfig);
        }

        if (enableTelemetryReceiver)
        {
            brokerConfig.AddRange(TelemetryReceiverConfig());
        }

        string quorumVoters = MultiBrokerQuorumVoters(brokerCount, s_brokerHostNetwork);
        var containers = new List<IContainer>(brokerCount);
        var startTasks = new List<Task>(brokerCount);

        for (int i = 1; i <= brokerCount; i++)
        {
            int nodeId = i;
            string hostname = MultiBrokerHostname(nodeId);
            (string listeners, string advertisedListeners) = MultiBrokerListeners(nodeId, s_brokerHostNetwork);

            ContainerBuilder containerBuilder = new ContainerBuilder(image?.FullName ?? KafkaImage)
                .WithName($"{hostname}-{Guid.NewGuid():N}");

            containerBuilder = network is null
                // Docker rejects a custom hostname in host network mode; listeners use localhost.
                ? containerBuilder.WithCreateParameterModifier(static parameters =>
                {
                    parameters.HostConfig ??= new HostConfig();
                    parameters.HostConfig.NetworkMode = "host";
                })
                : containerBuilder
                    .WithHostname(hostname)
                    .WithNetwork(network)
                    .WithNetworkAliases(hostname)
                    .WithPortBinding(MultiBrokerClientPort(nodeId), 29092);

            containerBuilder = containerBuilder
                .WithEnvironment("KAFKA_NODE_ID", nodeId.ToString())
                .WithEnvironment("KAFKA_PROCESS_ROLES", "broker,controller")
                .WithEnvironment("KAFKA_CONTROLLER_QUORUM_VOTERS", quorumVoters)
                // All KRaft nodes must share the same cluster ID to form a quorum
                .WithEnvironment("CLUSTER_ID", "MkU3OEVBNTcwNTJENDM2Qg")
                .WithEnvironment("KAFKA_LISTENERS", listeners)
                .WithEnvironment("KAFKA_ADVERTISED_LISTENERS", advertisedListeners)
                .WithEnvironment("KAFKA_LISTENER_SECURITY_PROTOCOL_MAP", "PLAINTEXT:PLAINTEXT,CONTROLLER:PLAINTEXT,EXTERNAL:PLAINTEXT")
                .WithEnvironment("KAFKA_INTER_BROKER_LISTENER_NAME", "PLAINTEXT")
                .WithEnvironment("KAFKA_CONTROLLER_LISTENER_NAMES", "CONTROLLER")
                .WithEnvironment("KAFKA_OFFSETS_TOPIC_REPLICATION_FACTOR", Math.Min(brokerCount, 3).ToString())
                // Explicit log dir so the optional tmpfs mount target always matches
                .WithEnvironment("KAFKA_LOG_DIRS", KafkaLogDir)
                .WithEnvironment("KAFKA_HEAP_OPTS", s_brokerHeapOpts)
                .WithWaitStrategy(BrokerServingWaitStrategy());

            if (enableFollowerRecovery)
            {
                containerBuilder = containerBuilder
                    .WithEnvironment("KAFKA_BROKER_RACK", nodeId == 2 ? "rack-a" : "rack-b")
                    .WithEnvironment("KAFKA_REPLICA_SELECTOR_CLASS", "org.apache.kafka.common.replica.RackAwareReplicaSelector");
            }

            foreach ((string key, string value) in brokerConfig)
            {
                containerBuilder = containerBuilder.WithEnvironment(key, value);
            }

            if (s_brokerResourceModifier is { } modifier)
            {
                containerBuilder = containerBuilder.WithCreateParameterModifier(modifier);
            }

            IContainer container = containerBuilder.Build();

            containers.Add(container);
            startTasks.Add(container.StartAsync());
        }

        // Bootstrap servers = all external ports
        string bootstrapServers = string.Join(",",
            Enumerable.Range(1, brokerCount).Select(id => $"localhost:{MultiBrokerClientPort(id)}"));

        try
        {
            await Task.WhenAll(startTasks).ConfigureAwait(false);

            Console.WriteLine($"KRaft cluster started at {bootstrapServers}");
            await WaitForKafkaAsync(bootstrapServers, maxAttempts: 60).ConfigureAwait(false);
        }
        catch
        {
            // Clean up already-started containers and network on a startup or readiness failure:
            // the caller gets no environment to dispose.
            foreach (IContainer c in containers)
            {
                try
                {
                    await c.DisposeAsync().ConfigureAwait(false);
                }
                catch { }
            }

            if (network is not null)
            {
                await network.DisposeAsync().ConfigureAwait(false);
            }

            if (image is not null)
            {
                await image.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }

        return new KafkaEnvironment(bootstrapServers, containers, network)
        {
            _telemetryImage = image,
            TelemetryReceiverEndpoint = image is null ? null : new UriBuilder("http", "localhost", TelemetryReceiverPort).Uri
        };
    }

    private static async Task WaitForKafkaAsync(string bootstrapServers, int maxAttempts = 30)
    {
        Console.WriteLine("Waiting for Kafka to be ready...");

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                await using Producer.IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                    .WithLoggerFactory(StressClientLogging.LoggerFactory)
                    .WithBootstrapServers(bootstrapServers)
                    .WithClientId("kafka-ready-check")
                    // Keep the probe granular: initialization blocks up to MaxBlock
                    // (default 60s) retrying internally, but this loop supplies its own
                    // retry cadence and per-attempt logging.
                    .WithMaxBlock(TimeSpan.FromSeconds(5))
                    .BuildAsync();

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await producer.ProduceAsync(new Producer.ProducerMessage<string, string>
                {
                    Topic = "__kafka_ready_check",
                    Key = "check",
                    Value = "check"
                }, cts.Token).ConfigureAwait(false);

                Console.WriteLine("Kafka is ready");
                return;
            }
            catch
            {
                await Task.Delay(1000).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException($"Kafka not ready after {maxAttempts} attempts");
    }

    public async Task CreateTopicAsync(string topic, int partitions, int replicationFactor = 1,
        IReadOnlyDictionary<string, string>? configs = null)
    {
        if (_container is not null)
        {
            // Use the Dekaf admin client API instead of exec-ing kafka-topics inside the
            // container. The cp-kafka broker advertises its external host port in metadata,
            // which the CLI inside the container can't reach — causing a 60-second timeout.
            // The admin client runs on the host and connects via the external bootstrap address.
            await AdminCreateTopicAsync(BootstrapServers, topic, partitions, replicationFactor, configs)
                .ConfigureAwait(false);
            return;
        }

        if (_clusterContainers is { Count: > 0 })
        {
            await ExecCreateTopicAsync(_clusterContainers[0], KafkaTopicsScript, MultiBrokerInternalBootstrap(s_brokerHostNetwork),
                topic, partitions, replicationFactor, configs).ConfigureAwait(false);
            return;
        }

        await AdminCreateTopicAsync(BootstrapServers, topic, partitions, replicationFactor, configs).ConfigureAwait(false);
    }

    public async Task CreateFollowerRecoveryTopicAsync(string topic, int partitions, IReadOnlyDictionary<string, string> configs)
    {
        await using IAdminClient admin = CreateAdminClient(BootstrapServers);
        var assignments = new Dictionary<int, IReadOnlyList<int>>(partitions);
        for (int p = 0; p < partitions; p++)
        {
            assignments.Add(p, [1, 2]);
        }

        await admin.CreateTopicsAsync([new NewTopic
        {
            Name = topic,
            NumPartitions = -1,
            ReplicationFactor = -1,
            ReplicaAssignments = assignments,
            Configs = configs
        }]).ConfigureAwait(false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (true)
        {
            IReadOnlyDictionary<string, TopicDescription> descriptions = await admin.DescribeTopicsAsync([topic], timeout.Token).ConfigureAwait(false);
            if (descriptions[topic].Partitions.Count == partitions
                && descriptions[topic].Partitions.All(static p => p.LeaderId == 1
                    && p.ReplicaNodes.SequenceEqual([1, 2]) && p.IsrNodes.Contains(1) && p.IsrNodes.Contains(2)))
            {
                return;
            }

            await Task.Delay(250, timeout.Token).ConfigureAwait(false);
        }
    }

    public async Task DeleteTopicAsync(string topic)
    {
        if (_container is null && _clusterContainers is { Count: > 0 })
        {
            await ExecDeleteTopicAsync(_clusterContainers[0], KafkaTopicsScript, MultiBrokerInternalBootstrap(s_brokerHostNetwork), topic)
                .ConfigureAwait(false);
            return;
        }

        await AdminDeleteTopicAsync(BootstrapServers, topic).ConfigureAwait(false);
    }

    private static async Task AdminDeleteTopicAsync(string bootstrapServers, string topic)
    {
        await using IAdminClient adminClient = CreateAdminClient(bootstrapServers);

        try
        {
            await adminClient.DeleteTopicsAsync([topic]).ConfigureAwait(false);
            Console.WriteLine($"Deleted topic via Dekaf admin API: {topic}");
        }
        catch (Dekaf.Errors.KafkaException ex) when (ex.ErrorCode == Dekaf.Protocol.ErrorCode.UnknownTopicOrPartition)
        {
            Console.WriteLine($"Topic {topic} already deleted");
        }
    }

    private static async Task ExecDeleteTopicAsync(
        IContainer container, string executablePath, string bootstrapServer, string topic)
    {
        ExecResult result = await container.ExecAsync([
            executablePath,
            "--bootstrap-server", bootstrapServer,
            "--delete",
            "--topic", topic,
            "--if-exists"
        ]).ConfigureAwait(false);

        // --if-exists already makes the benign case exit 0, so any other exit is a real
        // failure, which the admin-client path would also throw.
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"kafka-topics --delete for {topic} exited with code {result.ExitCode}: {result.Stderr}");
        }

        Console.WriteLine($"Deleted topic: {topic}");
    }

    private static IAdminClient CreateAdminClient(string bootstrapServers)
    {
        return Kafka.CreateAdminClient()
            .WithLoggerFactory(StressClientLogging.LoggerFactory)
            .WithBootstrapServers(bootstrapServers)
            .WithClientId("stress-test-admin")
            .Build();
    }

    private static async Task AdminCreateTopicAsync(
        string bootstrapServers, string topic, int partitions, int replicationFactor,
        IReadOnlyDictionary<string, string>? configs)
    {
        await using IAdminClient adminClient = CreateAdminClient(bootstrapServers);

        try
        {
            await adminClient.CreateTopicsAsync([
                new NewTopic
                {
                    Name = topic,
                    NumPartitions = partitions,
                    ReplicationFactor = (short)replicationFactor,
                    Configs = configs
                }
            ]).ConfigureAwait(false);

            Console.WriteLine($"Created topic via Dekaf admin API: {topic} (partitions={partitions}, replication={replicationFactor})");
        }
        catch (Dekaf.Errors.KafkaException ex) when (ex.ErrorCode == Dekaf.Protocol.ErrorCode.TopicAlreadyExists)
        {
            Console.WriteLine($"Topic {topic} already exists");
        }
    }

    private static async Task ExecCreateTopicAsync(
        IContainer container, string executablePath, string bootstrapServer,
        string topic, int partitions, int replicationFactor,
        IReadOnlyDictionary<string, string>? configs)
    {
        var command = new List<string>
        {
            executablePath,
            "--bootstrap-server", bootstrapServer,
            "--create",
            "--topic", topic,
            "--partitions", partitions.ToString(),
            "--replication-factor", replicationFactor.ToString(),
            "--if-not-exists"
        };

        if (configs is not null)
        {
            foreach ((string key, string value) in configs)
            {
                command.Add("--config");
                command.Add($"{key}={value}");
            }
        }

        ExecResult result = await container.ExecAsync(command).ConfigureAwait(false);

        // --if-not-exists already makes the benign case exit 0, so any other exit is a real
        // failure, which the admin-client path would also throw.
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"kafka-topics --create for {topic} exited with code {result.ExitCode}: {result.Stderr}");
        }

        Console.WriteLine($"Created topic: {topic} (partitions={partitions}, replication={replicationFactor})");
    }

    /// <summary>
    /// Dumps broker log-dir usage and error/storage log lines before a container is
    /// stopped. Broker-side failures (e.g. a full tmpfs halting ingestion mid-run) are
    /// otherwise invisible: Testcontainers removes the container and its logs with it.
    /// </summary>
    private static async Task DumpBrokerDiagnosticsAsync(IContainer container, string name)
    {
        // df exec requires a running container and throws for one that died mid-run —
        // exactly the case these diagnostics exist for. Non-fatal so the log fetch
        // below (which works on stopped containers) still captures the broker's
        // dying words, e.g. "No space left on device".
        try
        {
            ExecResult df = await container.ExecAsync(["df", "-h", KafkaLogDir]).ConfigureAwait(false);
            Console.WriteLine($"[{name}] log-dir usage:");
            Console.WriteLine(df.Stdout.TrimEnd());
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[{name}] log-dir usage unavailable (container dead?): {ex.Message}");
        }

        try
        {
            (string? stdout, string? stderr) = await container.GetLogsAsync(timestampsEnabled: false).ConfigureAwait(false);

            // Bounded scan instead of concat+Split: broker logs can be tens of MB after
            // a 15-minute run and several containers dispose concurrently.
            const int MaxLines = 30;
            var interesting = new Queue<string>(MaxLines);
            foreach (string line in EnumerateLines(stdout).Concat(EnumerateLines(stderr)))
            {
                if (!IsInterestingLogLine(line))
                {
                    continue;
                }

                if (interesting.Count == MaxLines)
                {
                    interesting.Dequeue();
                }

                interesting.Enqueue(line);
            }

            if (interesting.Count > 0)
            {
                Console.WriteLine($"[{name}] broker errors/storage events (last {interesting.Count}):");
                foreach (string line in interesting)
                {
                    Console.WriteLine($"  {line}");
                }
            }
            else
            {
                Console.WriteLine($"[{name}] no broker errors/storage events logged");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[{name}] broker diagnostics failed: {ex.Message}");
        }

        // Keep in sync with the triage grep in .github/workflows/stress-tests.yml
        // (Broker Diagnostics step), which covers the workflow-managed single broker.
        static bool IsInterestingLogLine(string line)
        {
            return line.Contains("ERROR", StringComparison.OrdinalIgnoreCase)
                || line.Contains("FATAL", StringComparison.OrdinalIgnoreCase)
                || line.Contains("No space", StringComparison.OrdinalIgnoreCase)
                || line.Contains("IOException", StringComparison.OrdinalIgnoreCase)
                || line.Contains("offline", StringComparison.OrdinalIgnoreCase)
                || line.Contains("shutdown", StringComparison.OrdinalIgnoreCase);
        }

        static IEnumerable<string> EnumerateLines(string text)
        {
            using var reader = new StringReader(text);
            while (reader.ReadLine() is { } line)
            {
                yield return line;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            try
            {
                await DumpBrokerDiagnosticsAsync(_container, "kafka").ConfigureAwait(false);
            }
            finally
            {
                Console.WriteLine("Stopping Kafka container...");
                try
                {
                    await _container.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    if (_telemetryImage is not null)
                    {
                        await _telemetryImage.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }
        }

        if (_clusterContainers is not null)
        {
            Console.WriteLine($"Stopping {_clusterContainers.Count}-broker cluster...");
            IEnumerable<Task<Exception?>> disposeTasks = _clusterContainers.Select(async c =>
            {
                try
                {
                    await DumpBrokerDiagnosticsAsync(c, c.Name).ConfigureAwait(false);
                    await c.DisposeAsync().ConfigureAwait(false);
                    return (Exception?)null;
                }
                catch (Exception ex)
                {
                    return ex;
                }
            });

            var exceptions = (await Task.WhenAll(disposeTasks).ConfigureAwait(false))
                .Where(ex => ex is not null)
                .ToList();

            if (_network is not null)
            {
                try
                {
                    await _network.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    exceptions.Add(ex);
                }
            }

            if (_telemetryImage is not null)
            {
                try
                {
                    await _telemetryImage.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    exceptions.Add(ex);
                }
            }

            if (exceptions.Count > 0)
            {
                throw new AggregateException("One or more cluster resources failed to stop", exceptions!);
            }
        }
    }
}
