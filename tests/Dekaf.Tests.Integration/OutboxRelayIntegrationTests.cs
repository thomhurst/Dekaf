using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading.Channels;
using Dekaf.Consumer;
using Dekaf.Outbox;
using Dekaf.Outbox.EntityFrameworkCore;
using Dekaf.Producer;
using Dekaf.Serialization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Dekaf.Tests.Integration;

/// <summary>
/// End-to-end outbox flow: rows enqueued in a relational database (SQLite) are published to
/// a real broker by the relay and removed once acknowledged.
/// </summary>
[Category("MessagingPatterns")]
public class OutboxRelayIntegrationTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    private const int BucketCount = 4;

    [Test]
    public async Task RemoteCommit_WakesBucketOwnerAcrossServiceProviders_WithoutPolling()
    {
        string topic = $"outbox-remote-{Guid.NewGuid():N}";
        await KafkaContainer.CreateTopicAsync(topic, partitions: 1);
        string databasePath = Path.Combine(Path.GetTempPath(), $"dekaf-outbox-remote-{Guid.NewGuid():N}.db");
        string connection = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false, DefaultTimeout = 30 }.ToString();
        var ownerTime = new FrozenPollingTimeProvider();
        var writerTime = new FrozenPollingTimeProvider();
        var ownerInbox = Channel.CreateUnbounded<int>();
        var writerInbox = Channel.CreateUnbounded<int>();
        var ownerTransport = new BroadcastTransport(ownerInbox, writerInbox);
        var writerTransport = new BroadcastTransport(writerInbox, ownerInbox);
        try
        {
            await using ServiceProvider owner = BuildPod("a-owner", ownerTime, ownerTransport);
            await using ServiceProvider writer = BuildPod("z-writer", writerTime, writerTransport);
            IDbContextFactory<OutboxContext> factory = writer.GetRequiredService<IDbContextFactory<OutboxContext>>();
            await using (OutboxContext context = await factory.CreateDbContextAsync())
            {
                await context.Database.EnsureCreatedAsync();
            }

            IHostedService[] ownerServices = owner.GetServices<IHostedService>().ToArray();
            IHostedService[] writerServices = writer.GetServices<IHostedService>().ToArray();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                foreach (IHostedService service in ownerServices)
                {
                    await service.StartAsync(deadline.Token);
                }

                await ownerTime.Scheduled.Reader.ReadAsync(deadline.Token);
                foreach (IHostedService service in writerServices)
                {
                    await service.StartAsync(deadline.Token);
                }

                await writerTime.Scheduled.Reader.ReadAsync(deadline.Token);
                await ownerTransport.Listening.Task.WaitAsync(deadline.Token);
                await writerTransport.Listening.Task.WaitAsync(deadline.Token);
                await using (OutboxContext context = await factory.CreateDbContextAsync())
                {
                    OutboxLease lease = await context.Set<OutboxLease>().SingleAsync(deadline.Token);
                    await Assert.That(lease.Owner).IsEqualTo("a-owner");
                    // This process owns no buckets. Only the broadcast can wake the owner;
                    // neither frozen timer can trigger fallback polling.
                    context.AddOutboxMessage(topic, "remote", "committed", Serializers.String, Serializers.String, bucketCount: 1);
                    await context.SaveChangesAsync(deadline.Token);
                }

                await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
                    .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId($"outbox-remote-{Guid.NewGuid():N}")
                    .WithAutoOffsetReset(AutoOffsetReset.Earliest).BuildAsync();
                consumer.Subscribe(topic);
                await using IAsyncEnumerator<ConsumeResult<string, string>> records = consumer.ConsumeAsync(deadline.Token).GetAsyncEnumerator();
                await Assert.That(await records.MoveNextAsync()).IsTrue();
                await Assert.That(records.Current.Value).IsEqualTo("committed");
                await WaitForConditionAsync(() =>
                {
                    using OutboxContext context = factory.CreateDbContext();
                    return !context.Set<OutboxMessage>().Any();
                }, TimeSpan.FromSeconds(30));
                await Assert.That(ownerTransport.Sends).IsEqualTo(0);
                await Assert.That(writerTransport.Sends).IsEqualTo(1);
            }
            finally
            {
                for (int index = writerServices.Length - 1; index >= 0; index--)
                {
                    await writerServices[index].StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
                }

                for (int index = ownerServices.Length - 1; index >= 0; index--)
                {
                    await ownerServices[index].StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
                }
            }
        }
        finally
        {
            DeleteDatabaseFiles(databasePath);
        }

        ServiceProvider BuildPod(string relayId, TimeProvider time, BroadcastTransport transport)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(time);
            services.AddSingleton<IOutboxNotificationTransport>(transport);
            services.AddDekafEntityFrameworkCoreOutboxStore<OutboxContext>((_, options) => options.UseSqlite(connection));
            services.AddDekafOutboxRelay(builder => builder.WithBootstrapServers(KafkaContainer.BootstrapServers),
                new OutboxRelayOptions { BucketCount = 1, RelayId = relayId });
            services.AddDekafOutboxNotificationTransport<BroadcastTransport>();
            return services.BuildServiceProvider();
        }
    }

    // Test transport broadcasts to both independently wired processes, including echoes.
    private sealed class BroadcastTransport(Channel<int> incoming, Channel<int> peer) : IOutboxNotificationTransport
    {
        public TaskCompletionSource Listening
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Sends;
        public ValueTask PublishAsync(ReadOnlyMemory<int> buckets, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Sends);
            foreach (int bucket in buckets.Span)
            {
                incoming.Writer.TryWrite(bucket);
                peer.Writer.TryWrite(bucket);
            }

            return default;
        }
        public async Task ListenAsync(Action<int> notifyCommitted, CancellationToken cancellationToken = default)
        {
            Listening.TrySetResult();
            await foreach (int bucket in incoming.Reader.ReadAllAsync(cancellationToken))
            {
                notifyCommitted(bucket);
            }
        }
    }

    [Test]
    public async Task Commit_WakesIdleRelay_WhileRollbackNeverPublishes()
    {
        string topic = $"outbox-commit-{Guid.NewGuid():N}";
        await KafkaContainer.CreateTopicAsync(topic, partitions: 1);
        string databasePath = Path.Combine(Path.GetTempPath(), $"dekaf-outbox-commit-{Guid.NewGuid():N}.db");
        var time = new FrozenPollingTimeProvider();
        var options = new OutboxRelayOptions { BucketCount = 1, PollInterval = TimeSpan.FromSeconds(1) };
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<TimeProvider>(time);
            services.AddDekafEntityFrameworkCoreOutboxStore<OutboxContext>((_, builder) =>
                builder.UseSqlite(new SqliteConnectionStringBuilder
                {
                    DataSource = databasePath,
                    Pooling = false,
                    DefaultTimeout = 30
                }.ToString()));
            services.AddDekafOutboxRelay(producer => producer.WithBootstrapServers(KafkaContainer.BootstrapServers), options);
            await using ServiceProvider provider = services.BuildServiceProvider();
            IDbContextFactory<OutboxContext> factory = provider.GetRequiredService<IDbContextFactory<OutboxContext>>();
            await using (OutboxContext context = await factory.CreateDbContextAsync())
            {
                await context.Database.EnsureCreatedAsync();
            }

            OutboxRelayService relay = provider.GetServices<IHostedService>().OfType<OutboxRelayService>().Single();
            await relay.StartAsync(CancellationToken.None);
            try
            {
                await time.Scheduled.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
                await using (OutboxContext context = await factory.CreateDbContextAsync())
                {
                    await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await context.Database.BeginTransactionAsync();
                    context.AddOutboxMessage(topic, "key", "rolled-back", Serializers.String, Serializers.String, bucketCount: 1);
                    await context.SaveChangesAsync();
                    await transaction.RollbackAsync();
                }

                await using (OutboxContext context = await factory.CreateDbContextAsync())
                {
                    await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await context.Database.BeginTransactionAsync();
                    context.AddOutboxMessage(topic, "key", "committed", Serializers.String, Serializers.String, bucketCount: 1);
                    await context.SaveChangesAsync();
                    // The fallback clock never fires. Delivery below requires the actual
                    // explicit-commit notification and cannot pass through polling.
                    await transaction.CommitAsync();
                }

                await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
                    .WithBootstrapServers(KafkaContainer.BootstrapServers)
                    .WithGroupId($"outbox-commit-group-{Guid.NewGuid():N}")
                    .WithAutoOffsetReset(AutoOffsetReset.Earliest).BuildAsync();
                consumer.Subscribe(topic);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await using IAsyncEnumerator<ConsumeResult<string, string>> delivered = consumer.ConsumeAsync(deadline.Token).GetAsyncEnumerator();
                await Assert.That(await delivered.MoveNextAsync()).IsTrue();
                await Assert.That(delivered.Current.Value).IsEqualTo("committed");
                await Assert.That(delivered.Current.Offset).IsEqualTo(0);
                await time.Scheduled.Reader.ReadAsync(deadline.Token);
                await using OutboxContext verification = await factory.CreateDbContextAsync();
                await Assert.That(await verification.Set<OutboxMessage>().CountAsync()).IsEqualTo(0);
            }
            finally
            {
                await relay.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
            }
        }
        finally
        {
            DeleteDatabaseFiles(databasePath);
        }
    }

    [Test]
    public async Task GracefulStop_HandsBucketsToPeer_WithoutWaitingForLeaseExpiry()
    {
        string topic = $"outbox-handover-{Guid.NewGuid():N}";
        await KafkaContainer.CreateTopicAsync(topic, partitions: 1);
        string databasePath = Path.Combine(Path.GetTempPath(), $"dekaf-outbox-handover-{Guid.NewGuid():N}.db");
        string connection = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false, DefaultTimeout = 30 }.ToString();
        try
        {
            await using ServiceProvider leaving = BuildPod("a-leaving");
            await using ServiceProvider survivor = BuildPod("b-survivor");
            IDbContextFactory<OutboxContext> factory = survivor.GetRequiredService<IDbContextFactory<OutboxContext>>();
            await using (OutboxContext context = await factory.CreateDbContextAsync())
            {
                await context.Database.EnsureCreatedAsync();
            }

            IHostedService[] leavingServices = leaving.GetServices<IHostedService>().ToArray();
            IHostedService[] survivorServices = survivor.GetServices<IHostedService>().ToArray();
            bool leavingStopped = false;
            try
            {
                foreach (IHostedService service in leavingServices)
                {
                    await service.StartAsync(CancellationToken.None);
                }

                await WaitForConditionAsync(() => OwnedBy("a-leaving") == BucketCount, TimeSpan.FromSeconds(30));
                foreach (IHostedService service in survivorServices)
                {
                    await service.StartAsync(CancellationToken.None);
                }

                await WaitForConditionAsync(() => OwnedBy("b-survivor") == BucketCount / 2, TimeSpan.FromSeconds(30));

                for (int index = leavingServices.Length - 1; index >= 0; index--)
                {
                    await leavingServices[index].StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
                }

                leavingStopped = true;

                // The lease lasts far longer than this wait, so only the release can free
                // the buckets, and only the stopped heartbeat can raise the survivor's share.
                await WaitForConditionAsync(() => OwnedBy("b-survivor") == BucketCount, TimeSpan.FromSeconds(30));
                await using (OutboxContext context = await factory.CreateDbContextAsync())
                {
                    await Assert.That(await context.Set<OutboxRelayInstance>()
                            .AnyAsync(relay => relay.RelayId == "a-leaving" && relay.StoppedAtUtc == null))
                        .IsFalse();
                    for (int bucket = 0; bucket < BucketCount; bucket++)
                    {
                        context.AddOutboxMessage(new OutboxMessage
                        {
                            MessageId = Guid.NewGuid(),
                            Bucket = bucket,
                            Topic = topic,
                            Value = System.Text.Encoding.UTF8.GetBytes($"bucket-{bucket}"),
                            CreatedAtUtc = DateTimeOffset.UtcNow
                        });
                    }

                    await context.SaveChangesAsync();
                }

                await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
                    .WithBootstrapServers(KafkaContainer.BootstrapServers)
                    .WithGroupId($"outbox-handover-{Guid.NewGuid():N}")
                    .WithAutoOffsetReset(AutoOffsetReset.Earliest).BuildAsync();
                consumer.Subscribe(topic);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                var delivered = new HashSet<string>();
                await foreach (ConsumeResult<string, string> record in consumer.ConsumeAsync(deadline.Token))
                {
                    delivered.Add(record.Value);
                    if (delivered.Count == BucketCount)
                    {
                        break;
                    }
                }

                await Assert.That(delivered.Count).IsEqualTo(BucketCount);
            }
            finally
            {
                for (int index = survivorServices.Length - 1; index >= 0; index--)
                {
                    await survivorServices[index].StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
                }

                if (!leavingStopped)
                {
                    for (int index = leavingServices.Length - 1; index >= 0; index--)
                    {
                        await leavingServices[index].StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
                    }
                }
            }

            int OwnedBy(string relayId)
            {
                using OutboxContext context = factory.CreateDbContext();
                return context.Set<OutboxLease>().Count(lease => lease.Owner == relayId);
            }
        }
        finally
        {
            DeleteDatabaseFiles(databasePath);
        }

        ServiceProvider BuildPod(string relayId)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDekafEntityFrameworkCoreOutboxStore<OutboxContext>((_, options) => options.UseSqlite(connection));
            services.AddDekafOutboxRelay(builder => builder.WithBootstrapServers(KafkaContainer.BootstrapServers),
                new OutboxRelayOptions
                {
                    BucketCount = BucketCount,
                    RelayId = relayId,
                    LeaseDuration = TimeSpan.FromMinutes(10),
                    LeaseRenewInterval = TimeSpan.FromSeconds(1)
                });
            return services.BuildServiceProvider();
        }
    }

    [Test]
    public async Task Backlog_DrainsFairlyAcrossBuckets_WithoutDiscoveryPerBatch()
    {
        const int HotRows = 1024;
        string topic = $"outbox-fair-{Guid.NewGuid():N}";
        await KafkaContainer.CreateTopicAsync(topic, partitions: 2);
        string databasePath = Path.Combine(Path.GetTempPath(), $"dekaf-outbox-fair-{Guid.NewGuid():N}.db");
        try
        {
            DbContextOptions<OutboxContext> contextOptions = new DbContextOptionsBuilder<OutboxContext>()
                .UseSqlite(new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString()).Options;
            IDbContextFactory<OutboxContext> factory = new ContextFactory(contextOptions);
            await using (OutboxContext context = await factory.CreateDbContextAsync())
            {
                await context.Database.EnsureCreatedAsync();
                for (int index = 0; index < HotRows; index++)
                {
                    context.AddOutboxMessage(topic, "hot", index.ToString(), Serializers.String, Serializers.String,
                        bucketCount: 2, partition: 0);
                }

                context.AddOutboxMessage(topic, "quiet", "quiet", Serializers.String, Serializers.String,
                    bucketCount: 2, partition: 1);
                await context.SaveChangesAsync();
            }

            var store = new DrainObservedStore(new EfCoreOutboxStore<OutboxContext>(factory), HotRows + 1);
            await using var publisher = new DekafOutboxPublisher(OutboxServiceCollectionExtensions.CreateRelayProducerBuilder(
                builder => builder.WithBootstrapServers(KafkaContainer.BootstrapServers), null).Build());
            // Freeze only fallback time. The test completes through immediate busy sweeps,
            // and the quiet bucket must be acknowledged before the hot backlog drains.
            using var relay = new OutboxRelayService(store, publisher,
                new OutboxRelayOptions { BucketCount = 2, BatchSize = 64 },
                GlobalTestSetup.GetLoggerFactory().CreateLogger<OutboxRelayService>(), new FrozenPollingTimeProvider());
            await relay.StartAsync(CancellationToken.None);
            try
            {
                await store.Completed.Task.WaitAsync(TimeSpan.FromSeconds(60));
                await Assert.That(store.Batches[0]).IsEqualTo(0);
                await Assert.That(store.Batches[1]).IsEqualTo(1);
                await Assert.That(store.ProbesAtCompletion).IsEqualTo(1);
                await using OutboxContext context = await factory.CreateDbContextAsync();
                await Assert.That(await context.Set<OutboxMessage>().CountAsync()).IsEqualTo(0);

                await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
                    .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId($"outbox-fair-{Guid.NewGuid():N}")
                    .WithAutoOffsetReset(AutoOffsetReset.Earliest).BuildAsync();
                consumer.Subscribe(topic);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                int hotReceived = 0;
                int quietReceived = 0;
                await foreach (ConsumeResult<string, string> message in consumer.ConsumeAsync(deadline.Token))
                {
                    if (message.Key == "hot")
                    {
                        await Assert.That(message.Value).IsEqualTo(hotReceived.ToString());
                        hotReceived++;
                    }
                    else
                    {
                        quietReceived++;
                    }

                    if (hotReceived + quietReceived == HotRows + 1)
                    {
                        break;
                    }
                }

                await Assert.That(hotReceived).IsEqualTo(HotRows);
                await Assert.That(quietReceived).IsEqualTo(1);
            }
            finally
            {
                await relay.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
            }
        }
        finally
        {
            DeleteDatabaseFiles(databasePath);
        }
    }

    private sealed class DrainObservedStore(EfCoreOutboxStore<OutboxContext> inner, int total)
        : IOutboxStore, IOutboxLeaseRenewalStore
    {
        private int _marked;
        private int _probes;
        public List<int> Batches
        {
            get;
        } = [];
        public int ProbesAtCompletion
        {
            get; private set;
        }
        public TaskCompletionSource Completed
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<IReadOnlyList<int>> AcquireBucketLeasesAsync(OutboxLeaseRequest request,
            CancellationToken cancellationToken = default)
        {
            return inner.AcquireBucketLeasesAsync(request, cancellationToken);
        }
        public ValueTask<bool> RenewBucketLeasesAsync(OutboxLeaseRequest request, IReadOnlyList<int> buckets,
            CancellationToken cancellationToken = default)
        {
            return inner.RenewBucketLeasesAsync(request, buckets, cancellationToken);
        }
        public ValueTask<IReadOnlyList<int>> GetBucketsWithPendingAsync(IReadOnlyList<int> buckets,
            CancellationToken cancellationToken = default)
        {
            _probes++;
            return inner.GetBucketsWithPendingAsync(buckets, cancellationToken);
        }
        public ValueTask<IReadOnlyList<OutboxMessage>> GetNextBatchAsync(int bucket, int maxCount,
            CancellationToken cancellationToken = default)
        {
            return inner.GetNextBatchAsync(bucket, maxCount, cancellationToken);
        }
        public async ValueTask MarkPublishedAsync(int bucket, IReadOnlyList<OutboxMessage> messages,
            CancellationToken cancellationToken = default)
        {
            await inner.MarkPublishedAsync(bucket, messages, cancellationToken);
            Batches.Add(bucket);
            _marked += messages.Count;
            if (_marked == total)
            {
                ProbesAtCompletion = _probes;
                Completed.TrySetResult();
            }
        }
    }

    private sealed class FrozenPollingTimeProvider : TimeProvider
    {
        public Channel<TimeSpan> Scheduled
        {
            get;
        } = Channel.CreateUnbounded<TimeSpan>();
        public override long GetTimestamp()
        {
            return 1;
        }
        public override DateTimeOffset GetUtcNow()
        {
            return DateTimeOffset.UnixEpoch;
        }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            return new FrozenTimer(this);
        }

        private sealed class FrozenTimer(FrozenPollingTimeProvider owner) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    owner.Scheduled.Writer.TryWrite(dueTime);
                }

                return true;
            }
            public void Dispose()
            {
            }
            public ValueTask DisposeAsync()
            {
                return ValueTask.CompletedTask;
            }
        }
    }

    // Both cases relay under the same MetricsName and assert an exact acknowledged count on the
    // process-wide outbox meter, so they must not overlap each other.
    [Test]
    [NotInParallel("MeterListener")]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Relay_PublishesEnqueuedRowsInOrder_AndEmptiesTable(bool holdForRenewal)
    {
        string topic = $"outbox-relay-{Guid.NewGuid():N}";
        await KafkaContainer.CreateTopicAsync(topic, partitions: 2);

        // A file database, not one shared in-memory SqliteConnection. The relay's background
        // cycle and this test's polling both open contexts through the factory, and a
        // SqliteConnection is not thread-safe: sharing a single instance corrupted its
        // internal command list, surfacing as NullReferenceException from
        // SqliteCommand.Dispose (relay cycle) and SqliteConnection.Close (test teardown).
        // One connection per context leaves the concurrency to SQLite's own file locking,
        // and DefaultTimeout makes a contended lock wait rather than fail.
        string databasePath = Path.Combine(Path.GetTempPath(), $"dekaf-outbox-{Guid.NewGuid():N}.db");
        string connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            DefaultTimeout = 30,
            // Pooled connections outlive the contexts that opened them and keep the file
            // handle open, which blocks the cleanup delete on Windows.
            Pooling = false
        }.ToString();
        DbContextOptions<OutboxContext> contextOptions = new DbContextOptionsBuilder<OutboxContext>()
            .UseSqlite(connectionString)
            .Options;
        try
        {
            await RunRelayScenarioAsync(topic, contextOptions, holdForRenewal);
        }
        finally
        {
            DeleteDatabaseFiles(databasePath);
        }
    }

    private async Task RunRelayScenarioAsync(
        string topic,
        DbContextOptions<OutboxContext> contextOptions,
        bool holdForRenewal)
    {
        long acknowledged = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == OutboxDiagnostics.MeterName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            if (instrument.Name != "dekaf.outbox.publish.acknowledged")
            {
                return;
            }

            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == "outbox.name" && Equals(tag.Value, "outbox-integration"))
                {
                    Interlocked.Add(ref acknowledged, value);
                }
            }
        });
        listener.SetMeasurementEventCallback<double>(static (_, _, _, _) =>
        {
        });
        listener.Start();
        await using (var context = new OutboxContext(contextOptions))
        {
            await context.Database.EnsureCreatedAsync();

            // Same key for all rows: they land in one bucket and must arrive in enqueue order.
            for (int i = 0; i < 5; i++)
            {
                context.AddOutboxMessage(
                    topic, "order-1", $"payload-{i}",
                    Serializers.String, Serializers.String,
                    headers: new Headers().Add("origin", "integration-test"),
                    bucketCount: BucketCount);
            }

            await context.SaveChangesAsync();
        }

        var store = new ObservedRenewalStore(
            new EfCoreOutboxStore<OutboxContext>(new ContextFactory(contextOptions)));
        IKafkaProducer<byte[]?, byte[]?> producer = Kafka.CreateProducer<byte[]?, byte[]?>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("outbox-relay-integration")
            .WithAcks(Acks.All)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();
        await using var producerPublisher = new DekafOutboxPublisher(producer);
        IOutboxPublisher publisher = holdForRenewal
            ? new HoldingPublisher(producerPublisher, store.RenewalObserved.Task)
            : producerPublisher;

        var relayOptions = new OutboxRelayOptions
        {
            MetricsName = "outbox-integration",
            BucketCount = BucketCount,
            PollInterval = TimeSpan.FromMilliseconds(50),
            LeaseRenewInterval = holdForRenewal ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(10),
            RelayId = "integration-relay"
        };

        using var relay = new OutboxRelayService(
            store, publisher, relayOptions,
            GlobalTestSetup.GetLoggerFactory().CreateLogger<OutboxRelayService>());
        await relay.StartAsync(CancellationToken.None);
        try
        {
            await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithClientId("outbox-relay-consumer")
                .WithGroupId($"outbox-relay-group-{Guid.NewGuid():N}")
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();
            consumer.Subscribe(topic);

            // Headers reference pooled fetch buffers, so copy them out during enumeration.
            var messages = new List<(string? Key, string? Value, string? Origin, string? MessageId)>();
            using var consumeCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(consumeCts.Token))
            {
                messages.Add((
                    msg.Key,
                    msg.Value,
                    ReadHeader(msg.Headers, "origin"),
                    ReadHeader(msg.Headers, OutboxRelayOptions.DefaultMessageIdHeaderName)));
                if (messages.Count >= 5)
                {
                    break;
                }
            }

            await Assert.That(messages.Count).IsEqualTo(5);
            if (holdForRenewal)
            {
                await store.RenewalObserved.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await Assert.That(store.PeerBuckets).IsEmpty();
            }

            for (int i = 0; i < 5; i++)
            {
                await Assert.That(messages[i].Key).IsEqualTo("order-1");
                await Assert.That(messages[i].Value).IsEqualTo($"payload-{i}");
                await Assert.That(messages[i].Origin).IsEqualTo("integration-test");
                await Assert.That(Guid.TryParse(messages[i].MessageId, out _)).IsTrue();
            }

            // Acknowledged rows must be gone from every bucket.
            await WaitForConditionAsync(
                () =>
                {
                    using var context = new OutboxContext(contextOptions);
                    return !context.Set<OutboxMessage>().Any();
                },
                TimeSpan.FromSeconds(30));
            await store.MetricsObserved.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await Assert.That(Interlocked.Read(ref acknowledged)).IsEqualTo(5);
            OutboxPendingMetrics? pending = await store.GetPendingMetricsAsync();
            await Assert.That(pending!.PendingCount).IsEqualTo(0);
        }
        finally
        {
            await relay.StopAsync(CancellationToken.None);
        }
    }

    [Test]
    public async Task Relay_PublishesRecordInEnqueuingTrace()
    {
        string topic = $"outbox-trace-{Guid.NewGuid():N}";
        await KafkaContainer.CreateTopicAsync(topic, partitions: 1);
        string databasePath = Path.Combine(Path.GetTempPath(), $"dekaf-outbox-trace-{Guid.NewGuid():N}.db");
        DbContextOptions<OutboxContext> contextOptions = new DbContextOptionsBuilder<OutboxContext>()
            .UseSqlite(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Pooling = false,
                DefaultTimeout = 30
            }.ToString())
            .Options;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == Dekaf.Diagnostics.DekafDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);
        try
        {
            ActivityTraceId requestTraceId;
            await using (var context = new OutboxContext(contextOptions))
            {
                await context.Database.EnsureCreatedAsync();

                // A root request activity: the relay starts under the test's own activity, so
                // sharing that trace would let the record pass without the stored context.
                Activity? testActivity = Activity.Current;
                Activity.Current = null;
                using (Activity request = new Activity("enqueue").SetIdFormat(ActivityIdFormat.W3C).Start())
                {
                    requestTraceId = request.TraceId;
                    context.AddOutboxMessage(topic, "key", "traced", Serializers.String, Serializers.String, bucketCount: 1);
                }

                Activity.Current = testActivity;
                await context.SaveChangesAsync();
            }

            IKafkaProducer<byte[]?, byte[]?> producer = Kafka.CreateProducer<byte[]?, byte[]?>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .Build();
            await using var publisher = new DekafOutboxPublisher(producer);
            using var relay = new OutboxRelayService(
                new EfCoreOutboxStore<OutboxContext>(new ContextFactory(contextOptions)),
                publisher,
                new OutboxRelayOptions { BucketCount = 1, PollInterval = TimeSpan.FromMilliseconds(50) },
                GlobalTestSetup.GetLoggerFactory().CreateLogger<OutboxRelayService>());
            await relay.StartAsync(CancellationToken.None);
            try
            {
                await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
                    .WithBootstrapServers(KafkaContainer.BootstrapServers)
                    .WithGroupId($"outbox-trace-group-{Guid.NewGuid():N}")
                    .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                    .BuildAsync();
                consumer.Subscribe(topic);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await using IAsyncEnumerator<ConsumeResult<string, string>> records = consumer.ConsumeAsync(deadline.Token).GetAsyncEnumerator();
                await Assert.That(await records.MoveNextAsync()).IsTrue();

                // Headers reference pooled fetch buffers, so read them before the next MoveNextAsync.
                int traceparentCount = records.Current.Headers.Count(header => header.Key == "traceparent");
                string? traceparent = ReadHeader(records.Current.Headers, "traceparent");

                // The stored context is replaced by the send span, never published alongside it.
                await Assert.That(traceparentCount).IsEqualTo(1);
                await Assert.That(ActivityContext.TryParse(traceparent, null, out ActivityContext published)).IsTrue();
                await Assert.That(published.TraceId).IsEqualTo(requestTraceId);
            }
            finally
            {
                await relay.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            DeleteDatabaseFiles(databasePath);
        }
    }

    private sealed class HoldingPublisher(IOutboxPublisher inner, Task release) : IOutboxPublisher
    {
        public ValueTask InitializeAsync(CancellationToken cancellationToken = default)
        {
            return inner.InitializeAsync(cancellationToken);
        }
        public async ValueTask<OutboxPublishResult> PublishAsync(IReadOnlyList<OutboxMessage> messages,
            string messageIdHeaderName, CancellationToken cancellationToken = default)
        {
            OutboxPublishResult result = await inner.PublishAsync(messages, messageIdHeaderName, cancellationToken);
            // Hold the complete publish call open until a real database renewal and peer probe finish.
            await release.WaitAsync(cancellationToken);
            return result;
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ObservedRenewalStore(EfCoreOutboxStore<OutboxContext> inner)
        : IOutboxStore, IOutboxLeaseRenewalStore, IOutboxMetricsStore
    {
        internal TaskCompletionSource MetricsObserved
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<OutboxPendingMetrics?> GetPendingMetricsAsync(CancellationToken cancellationToken = default)
        {
            OutboxPendingMetrics? result = await inner.GetPendingMetricsAsync(cancellationToken);
            MetricsObserved.TrySetResult();
            return result;
        }
        internal TaskCompletionSource RenewalObserved
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal IReadOnlyList<int> PeerBuckets
        {
            get; private set;
        } = [];
        public ValueTask<IReadOnlyList<int>> AcquireBucketLeasesAsync(OutboxLeaseRequest request,
            CancellationToken cancellationToken = default)
        {
            return inner.AcquireBucketLeasesAsync(request, cancellationToken);
        }
        public ValueTask<IReadOnlyList<int>> GetBucketsWithPendingAsync(IReadOnlyList<int> buckets,
            CancellationToken cancellationToken = default)
        {
            return inner.GetBucketsWithPendingAsync(buckets, cancellationToken);
        }
        public ValueTask<IReadOnlyList<OutboxMessage>> GetNextBatchAsync(int bucket, int maxCount,
            CancellationToken cancellationToken = default)
        {
            return inner.GetNextBatchAsync(bucket, maxCount, cancellationToken);
        }
        public ValueTask MarkPublishedAsync(int bucket, IReadOnlyList<OutboxMessage> publishedMessages,
            CancellationToken cancellationToken = default)
        {
            return inner.MarkPublishedAsync(bucket, publishedMessages, cancellationToken);
        }

        public async ValueTask<bool> RenewBucketLeasesAsync(OutboxLeaseRequest request, IReadOnlyList<int> buckets,
            CancellationToken cancellationToken = default)
        {
            bool renewed = await inner.RenewBucketLeasesAsync(request, buckets, cancellationToken);
            if (renewed && !RenewalObserved.Task.IsCompleted)
            {
                PeerBuckets = await inner.AcquireBucketLeasesAsync(new OutboxLeaseRequest
                {
                    RelayId = "peer-relay",
                    BucketCount = request.BucketCount,
                    LeaseDuration = request.LeaseDuration
                }, cancellationToken);
                RenewalObserved.SetResult();
            }

            return renewed;
        }
    }

    /// <summary>
    /// Removes the scenario's database and any journal SQLite left beside it. Deletion is
    /// best-effort cleanup of a temp file: a failure here must not mask the test result, and
    /// the file is uniquely named so a leftover cannot affect another run.
    /// </summary>
    private static void DeleteDatabaseFiles(string databasePath)
    {
        foreach (string suffix in new[] { "", "-journal", "-wal", "-shm" })
        {
            try
            {
                File.Delete(databasePath + suffix);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static string? ReadHeader(IReadOnlyList<Header> headers, string key)
    {
        for (int i = 0; i < headers.Count; i++)
        {
            if (headers[i].Key == key)
            {
                return headers[i].GetValueAsString();
            }
        }

        return null;
    }

    public sealed class OutboxContext(DbContextOptions<OutboxContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.UseDekafOutbox();
        }
    }

    private sealed class ContextFactory(DbContextOptions<OutboxContext> options) : IDbContextFactory<OutboxContext>
    {
        public OutboxContext CreateDbContext()
        {
            return new(options);
        }
    }
}
