using System.Runtime.CompilerServices;
using Dekaf.Streams.Internal;
using Dekaf.Streams.Internal.Runtime;
using Microsoft.Extensions.Logging;

namespace Dekaf.Streams;

/// <summary>How output, state changes and consumed offsets are committed.</summary>
public enum ProcessingGuarantee
{
    /// <summary>
    /// Output records, changelog records and consumed offsets are committed in one Kafka transaction, so
    /// each input record affects output and state exactly once. Side effects outside Kafka are not covered.
    /// </summary>
    ExactlyOnce,

    /// <summary>
    /// Output is flushed before offsets are committed, without a transaction. After a failure, input since
    /// the last commit is processed again, so output and state updates can be duplicated.
    /// </summary>
    AtLeastOnce
}

/// <summary>The lifecycle state of a <see cref="KafkaStreams"/> instance.</summary>
public enum KafkaStreamsState
{
    /// <summary>Built, not started.</summary>
    Created,

    /// <summary>Running: joined or joining the group and processing the tasks it is assigned.</summary>
    Running,

    /// <summary>Stopped after the run was cancelled.</summary>
    Stopped,

    /// <summary>Stopped because of an error. <see cref="KafkaStreams.RunAsync"/> threw it.</summary>
    Failed
}

/// <summary>
/// Runs a <see cref="Topology"/> against a Kafka cluster as a member of the streams group named after the
/// application id. Requires Kafka 4.4 or later with the streams group protocol enabled.
/// </summary>
public sealed class KafkaStreams
{
    private readonly Topology _topology;
    private readonly StreamsConfig _config;
    private int _state;

    internal KafkaStreams(Topology topology, StreamsConfig config)
    {
        _topology = topology;
        _config = config;
    }

    /// <summary>Starts configuring an instance that runs <paramref name="topology"/>.</summary>
    public static KafkaStreamsBuilder Create(Topology topology)
    {
        ArgumentNullException.ThrowIfNull(topology);
        return new KafkaStreamsBuilder(topology);
    }

    /// <summary>Gets the lifecycle state.</summary>
    public KafkaStreamsState State => (KafkaStreamsState)Volatile.Read(ref _state);

    /// <summary>
    /// Runs until <paramref name="cancellationToken"/> is cancelled, then commits, closes its tasks and
    /// leaves the group. With <see cref="KafkaStreamsBuilder.WithInstanceId"/> it keeps its place in the group until
    /// the session timeout instead. Throws when a thread fails; the other threads are stopped first. An instance runs once.
    /// A thread that is waiting for a serializer or deserializer to be prepared does not commit: it gives up the
    /// wait, and its input since the last commit is processed again after a restart.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _state, (int)KafkaStreamsState.Running, (int)KafkaStreamsState.Created)
            != (int)KafkaStreamsState.Created)
        {
            throw new InvalidOperationException("This KafkaStreams instance was already started.");
        }

        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            KafkaClient client = Kafka.Connect(_config.BootstrapServers, builder =>
            {
                if (_config.LoggerFactory is not null)
                {
                    builder.WithLoggerFactory(_config.LoggerFactory);
                }

                _config.ConfigureClient?.Invoke(builder);
            });
            await using ConfiguredAsyncDisposable clientDisposal = client.ConfigureAwait(false);

            var threads = new Task[_config.ThreadCount];
            int started = 0;
            try
            {
                for (; started < threads.Length; started++)
                {
                    var thread = new StreamThread(_topology, _config, client, started);
                    threads[started] = Task.Run(() => RunThreadAsync(thread, stop), CancellationToken.None);
                }
            }
            catch
            {
                // Keep the client alive until every scheduled thread has stopped, then report the startup failure.
                await stop.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                await Task.WhenAll(threads.AsSpan(0, started)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                throw;
            }

            await Task.WhenAll(threads).ConfigureAwait(false);
        }
        catch
        {
            Volatile.Write(ref _state, (int)KafkaStreamsState.Failed);
            throw;
        }

        Volatile.Write(ref _state, (int)KafkaStreamsState.Stopped);
    }

    // One failed thread stops the others: a partly running instance would hold tasks it cannot process.
    private static async Task RunThreadAsync(StreamThread thread, CancellationTokenSource stop)
    {
        try
        {
            await thread.RunAsync(stop.Token).ConfigureAwait(false);
        }
        catch
        {
            await stop.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }
}

/// <summary>Configures a <see cref="KafkaStreams"/> instance.</summary>
public sealed class KafkaStreamsBuilder
{
    private readonly Topology _topology;
    private string? _bootstrapServers;
    private Action<KafkaClientBuilder>? _configureClient;
    private ProcessingGuarantee _guarantee = ProcessingGuarantee.ExactlyOnce;
    private TimeSpan _commitInterval = TimeSpan.FromMilliseconds(100);
    private TimeSpan _transactionTimeout = TimeSpan.FromSeconds(10);
    private int _threads = 1;
    private string? _instanceId;
    private string? _stateDirectory;
    private IStateStoreEngine? _storeEngine;
    private ILoggerFactory? _loggerFactory;

    internal KafkaStreamsBuilder(Topology topology)
    {
        _topology = topology;
    }

    /// <summary>Sets the bootstrap servers as a comma-separated list.</summary>
    public KafkaStreamsBuilder WithBootstrapServers(string servers)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(servers);
        _bootstrapServers = servers;
        return this;
    }

    /// <summary>Configures the underlying Kafka client: TLS, authentication, timeouts.</summary>
    public KafkaStreamsBuilder ConfigureClient(Action<KafkaClientBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _configureClient = configure;
        return this;
    }

    /// <summary>Sets the processing guarantee. The default is <see cref="ProcessingGuarantee.ExactlyOnce"/>.</summary>
    public KafkaStreamsBuilder WithProcessingGuarantee(ProcessingGuarantee guarantee)
    {
        _guarantee = guarantee;
        return this;
    }

    /// <summary>
    /// Sets how often output, state changes and offsets are committed. The default is 100 ms. Under
    /// exactly-once, downstream read-committed consumers see output only after a commit, and the interval
    /// must not be longer than the transaction timeout (<see cref="WithTransactionTimeout"/>).
    /// </summary>
    public KafkaStreamsBuilder WithCommitInterval(TimeSpan interval)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        _commitInterval = interval;
        return this;
    }

    /// <summary>
    /// Sets the transaction timeout for exactly-once processing. The default is 10 seconds. It must not be
    /// shorter than the commit interval (<see cref="WithCommitInterval"/>). After a crash,
    /// the broker aborts the instance's open transaction once this time has passed.
    /// </summary>
    /// <param name="timeout">
    /// The transaction timeout. Must be from 1 to 2,147,483,647 milliseconds (about 24.8 days). The broker can
    /// have a lower maximum: <c>transaction.max.timeout.ms</c>, 15 minutes by default.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">The timeout is outside the valid range.</exception>
    public KafkaStreamsBuilder WithTransactionTimeout(TimeSpan timeout)
    {
        // The protocol sends the timeout as a 32-bit number of milliseconds.
        if (timeout < TimeSpan.FromMilliseconds(1) || timeout > TimeSpan.FromMilliseconds(int.MaxValue))
        {
            throw new ArgumentOutOfRangeException(
                nameof(timeout), timeout, "The transaction timeout must be from 1 to 2147483647 milliseconds.");
        }

        _transactionTimeout = timeout;
        return this;
    }

    /// <summary>
    /// Sets the number of processing threads. Each one is a member of the group with its own tasks. The default is 1.
    /// </summary>
    public KafkaStreamsBuilder WithThreads(int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        _threads = count;
        return this;
    }

    /// <summary>
    /// Makes the instance a static group member, so a restart within the session timeout keeps its tasks.
    /// The id must be unique among the running instances of the application, and the same after a restart.
    /// Nobody processes the tasks while the instance is stopped. They move to other instances when the broker's
    /// <c>group.streams.session.timeout.ms</c> (45 seconds by default) has passed.
    /// </summary>
    /// <remarks>
    /// Each processing thread is a member of its own, with the id <c>{instanceId}-{thread number}</c>. After a crash
    /// the id stays in use until the session timeout, and the restarted instance waits for that.
    /// </remarks>
    public KafkaStreamsBuilder WithInstanceId(string instanceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        _instanceId = instanceId;
        return this;
    }

    /// <summary>
    /// Keeps state stores on disk under <paramref name="directory"/>, using <paramref name="engine"/>,
    /// instead of in memory. After a clean shutdown a restart reads only the changelog records written
    /// since; after a crash the state is rebuilt from the changelog in full. Instances that run on one
    /// machine need separate directories.
    /// </summary>
    public KafkaStreamsBuilder WithPersistentState(string directory, IStateStoreEngine engine)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(engine);
        _stateDirectory = directory;
        _storeEngine = engine;
        return this;
    }

    /// <summary>Sets the logger factory for the instance and its Kafka client.</summary>
    public KafkaStreamsBuilder WithLoggerFactory(ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        _loggerFactory = loggerFactory;
        return this;
    }

    /// <summary>Builds the instance. Nothing connects until <see cref="KafkaStreams.RunAsync"/>.</summary>
    /// <exception cref="InvalidOperationException">
    /// The bootstrap servers are missing, or the commit interval is longer than the transaction timeout under
    /// <see cref="ProcessingGuarantee.ExactlyOnce"/>.
    /// </exception>
    public KafkaStreams Build()
    {
        if (_bootstrapServers is null)
        {
            throw new InvalidOperationException("Bootstrap servers are required. Call WithBootstrapServers.");
        }

        // The broker would abort each transaction before its commit. Only Build sees the final pair of values.
        if (_guarantee == ProcessingGuarantee.ExactlyOnce && _commitInterval > _transactionTimeout)
        {
            throw new InvalidOperationException(
                $"The commit interval ({_commitInterval}) must not be longer than the transaction timeout " +
                $"({_transactionTimeout}) with exactly-once processing. Shorten WithCommitInterval or " +
                "lengthen WithTransactionTimeout.");
        }

        return new KafkaStreams(_topology, new StreamsConfig
        {
            BootstrapServers = _bootstrapServers,
            ConfigureClient = _configureClient,
            Guarantee = _guarantee,
            CommitInterval = _commitInterval,
            TransactionTimeout = _transactionTimeout,
            ThreadCount = _threads,
            InstanceId = _instanceId,
            StateDirectory = _stateDirectory,
            StoreEngine = _storeEngine,
            LoggerFactory = _loggerFactory
        });
    }
}
