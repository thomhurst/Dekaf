using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using Testcontainers.Kafka;
using TUnit.Core.Interfaces;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Two single-broker Kafka clusters, aliased <c>source</c> and <c>target</c>, with a dedicated-mode
/// MirrorMaker 2 that replicates topics named <c>mirror-*</c> and the offsets of groups named
/// <c>mirror-*</c> from source to target. All three run the image of <see cref="KafkaContainerDefault"/>.
/// </summary>
public sealed class MirrorMakerClusters : IAsyncInitializer, IAsyncDisposable
{
    public const string SourceAlias = "source";
    public const string TargetAlias = "target";

    // Short intervals so replication, offset syncs and checkpoints show up within seconds.
    // offset.flush.interval.ms also promotes MirrorMaker 2's delayed offset syncs on every commit.
    private const string MirrorMakerProperties = """
        clusters = source, target
        source.bootstrap.servers = source:9093
        target.bootstrap.servers = target:9093
        source->target.enabled = true
        source->target.topics = mirror-.*
        source->target.groups = mirror-.*
        target->source.enabled = false
        replication.factor = 1
        checkpoints.topic.replication.factor = 1
        heartbeats.topic.replication.factor = 1
        offset-syncs.topic.replication.factor = 1
        offset.storage.replication.factor = 1
        status.storage.replication.factor = 1
        config.storage.replication.factor = 1
        refresh.topics.interval.seconds = 1
        refresh.groups.interval.seconds = 1
        emit.checkpoints.interval.seconds = 1
        emit.heartbeats.interval.seconds = 1
        sync.group.offsets.enabled = false
        sync.topic.configs.enabled = false
        sync.topic.acls.enabled = false
        offset.lag.max = 0
        offset.flush.interval.ms = 1000
        """;

    private INetwork? _network;
    private KafkaContainer? _source;
    private KafkaContainer? _target;
    private IContainer? _mirrorMaker;

    public string SourceBootstrapServers
    {
        get; private set;
    } = string.Empty;

    public string TargetBootstrapServers
    {
        get; private set;
    } = string.Empty;

    public Task InitializeAsync()
    {
        return ContainerStartupRetry.RunAsync(StartAttemptAsync, DisposeContainersAsync, ContainerStartupRetry.IsKnownTransient);
    }

    public async ValueTask DisposeAsync()
    {
        await DisposeContainersAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Gets MirrorMaker 2's log, for failure messages.
    /// </summary>
    public async Task<string> GetMirrorMakerLogTailAsync()
    {
        if (_mirrorMaker is null)
        {
            return "<MirrorMaker 2 not started>";
        }

        (string stdout, string stderr) = await _mirrorMaker.GetLogsAsync().ConfigureAwait(false);
        string log = stdout + stderr;
        return log.Length > 8000 ? log[^8000..] : log;
    }

    private async Task StartAttemptAsync()
    {
        string image = $"apache/kafka:{KafkaContainerDefault.ImageTag}";
        _network = new NetworkBuilder().WithName($"dekaf-mm2-{Guid.NewGuid():N}").Build();
        await _network.CreateAsync().ConfigureAwait(false);

        _source = BuildBroker(image, SourceAlias);
        _target = BuildBroker(image, TargetAlias);
        await Task.WhenAll(_source.StartAsync(), _target.StartAsync()).ConfigureAwait(false);
        SourceBootstrapServers = _source.GetBootstrapAddress();
        TargetBootstrapServers = _target.GetBootstrapAddress();

        _mirrorMaker = new ContainerBuilder(image)
            .WithNetwork(_network)
            .WithEnvironment("KAFKA_HEAP_OPTS", "-Xmx512m -Xms256m")
            .WithResourceMapping(Encoding.UTF8.GetBytes(MirrorMakerProperties), FilePath.Of("/tmp/mm2/mm2.properties"), 0, 0, UnixFileModes.UserRead | UnixFileModes.GroupRead | UnixFileModes.OtherRead)
            .WithEntrypoint("/opt/kafka/bin/connect-mirror-maker.sh")
            .WithCommand("/tmp/mm2/mm2.properties")
            .Build();
        await _mirrorMaker.StartAsync().ConfigureAwait(false);
        Console.WriteLine($"[MirrorMakerClusters] source {SourceBootstrapServers}, target {TargetBootstrapServers}");
    }

    private KafkaContainer BuildBroker(string image, string alias)
    {
        return KafkaContainerDefault.ConfigureBuilderForVersion(
                new KafkaBuilder(image)
                    .WithNetwork(_network)
                    .WithNetworkAliases(alias)
                    .WithEnvironment("KAFKA_HEAP_OPTS", "-Xmx512m -Xms256m"),
                KafkaContainerDefault.ImageTag)
            .Build();
    }

    private async ValueTask DisposeContainersAsync()
    {
        IContainer? mirrorMaker = _mirrorMaker;
        KafkaContainer? source = _source;
        KafkaContainer? target = _target;
        INetwork? network = _network;
        _mirrorMaker = null;
        _source = null;
        _target = null;
        _network = null;

        var errors = new List<Exception>();
        foreach (IAsyncDisposable? resource in new IAsyncDisposable?[] { mirrorMaker, source, target, network })
        {
            try
            {
                if (resource is not null)
                {
                    await resource.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }
        }

        if (errors.Count > 0)
        {
            throw new AggregateException("Failed to dispose the MirrorMaker 2 test clusters.", errors);
        }
    }
}
