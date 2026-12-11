using Dekaf.Outbox;
using Dekaf.Outbox.EntityFrameworkCore;
using Dekaf.Serialization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Dekaf.Tests.Unit.Outbox;

public class EfCoreOutboxStoreTests
{
    [Test]
    public async Task PendingProbe_CompiledQueryIsIsolatedForEachModelOfTheSameContextType()
    {
        foreach (string prefix in new[] { "first", "second" })
        {
            using var connection = new SqliteConnection("Data Source=:memory:");
            connection.Open();
            DbContextOptions<MappedContext> options = new DbContextOptionsBuilder<MappedContext>().UseSqlite(connection)
                .ReplaceService<IModelCacheKeyFactory, MappedModelCacheKeyFactory>().Options;
            var factory = new MappedContextFactory(options, prefix);
            await using MappedContext context = factory.CreateDbContext();
            await context.Database.EnsureCreatedAsync();
            context.AddOutboxMessage(NewRow(0, prefix));
            await context.SaveChangesAsync();
            var store = new EfCoreOutboxStore<MappedContext>(factory);
            await store.AcquireBucketLeasesAsync(Request("relay-a"));
            await Assert.That(await store.GetBucketsWithPendingAsync([0, 1])).IsEquivalentTo([0]);
        }
    }

    public sealed class MappedContext(DbContextOptions<MappedContext> options, string prefix) : DbContext(options)
    {
        public string Prefix => prefix;
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.UseDekafOutbox(new OutboxModelOptions
            {
                MessagesTableName = prefix + "_messages",
                LeasesTableName = prefix + "_leases",
                RelaysTableName = prefix + "_relays"
            });
        }
    }

    public sealed class MappedModelCacheKeyFactory : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime)
        {
            return (context.GetType(), ((MappedContext)context).Prefix, designTime);
        }
    }

    private sealed class MappedContextFactory(DbContextOptions<MappedContext> options, string prefix) : IDbContextFactory<MappedContext>
    {
        public MappedContext CreateDbContext()
        {
            return new(options, prefix);
        }
    }

    [Test]
    public async Task PendingProbe_BacklogUsesOneCommand_AndEmptyOwnershipUsesNone()
    {
        var commands = new ProbeCommands();
        using var db = new SqliteOutboxDatabase(commands);
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();
        await store.AcquireBucketLeasesAsync(Request("relay-a"));
        var rows = new OutboxMessage[1000];
        for (int index = 0; index < rows.Length; index++)
        {
            rows[index] = NewRow(index % 4, "payload");
        }

        await db.InsertRowsAsync(rows);
        commands.Count = 0;
        IReadOnlyList<int> pending = await store.GetBucketsWithPendingAsync([0, 2, 2]);
        await Assert.That(pending).IsEquivalentTo(s_bucketsZeroAndTwo);
        await Assert.That(commands.Count).IsEqualTo(1);
        await Assert.That(commands.LastSql).Contains("EXISTS");
        await store.GetBucketsWithPendingAsync([]);
        await Assert.That(commands.Count).IsEqualTo(1);
    }

    private sealed class ProbeCommands : DbCommandInterceptor
    {
        public int Count
        {
            get; set;
        }
        public string LastSql
        {
            get; private set;
        } = string.Empty;
        public override ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData,
            InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count++;
            LastSql = command.CommandText;
            return new(result);
        }
    }

    [Test]
    public async Task PendingMetrics_NonSqliteProviderReturnsOldestTimestampWithoutChangingRows()
    {
        DbContextOptions<OutboxTestContext> options = new DbContextOptionsBuilder<OutboxTestContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var factory = new PooledDbContextFactory<OutboxTestContext>(options);
        var store = new EfCoreOutboxStore<OutboxTestContext>(factory);
        OutboxPendingMetrics? empty = await store.GetPendingMetricsAsync();
        await Assert.That(empty!.PendingCount).IsEqualTo(0);
        await Assert.That(empty.OldestCreatedAtUtc).IsNull();

        var oldest = new DateTimeOffset(2026, 9, 1, 8, 0, 0, TimeSpan.Zero);
        await using OutboxTestContext context = await factory.CreateDbContextAsync();
        foreach (DateTimeOffset timestamp in new[] { oldest.AddHours(2), oldest, oldest.AddHours(1) })
        {
            context.AddOutboxMessage(new OutboxMessage
            {
                MessageId = Guid.NewGuid(),
                Bucket = 0,
                Topic = "topic",
                Value = [1],
                CreatedAtUtc = timestamp
            });
        }

        await context.SaveChangesAsync();

        OutboxPendingMetrics? pending = await store.GetPendingMetricsAsync();
        await Assert.That(pending!.PendingCount).IsEqualTo(3);
        await Assert.That(pending.OldestCreatedAtUtc).IsEqualTo(oldest);
        await Assert.That(await context.Set<OutboxMessage>().CountAsync()).IsEqualTo(3);
    }

    [Test]
    public async Task PendingMetrics_ReportsEmptyAndNonemptyCountsWithoutChangingRows()
    {
        using var db = new SqliteOutboxDatabase();
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();
        OutboxPendingMetrics? empty = await store.GetPendingMetricsAsync();
        await Assert.That(empty!.PendingCount).IsEqualTo(0);
        await Assert.That(empty.OldestCreatedAtUtc).IsNull();
        await db.InsertRowsAsync(NewRow(0, "first"), NewRow(2, "second"));
        OutboxPendingMetrics? pending = await store.GetPendingMetricsAsync();
        await Assert.That(pending!.PendingCount).IsEqualTo(2);
        // Native SQLite DateTimeOffset mapping cannot compute a server-side minimum.
        await Assert.That(pending.OldestCreatedAtUtc).IsNull();
        await using OutboxTestContext context = db.CreateContext();
        await Assert.That(await context.Set<OutboxMessage>().CountAsync()).IsEqualTo(2);
    }

    private static readonly int[] s_allBuckets = [0, 1, 2, 3];
    private static readonly int[] s_bucketsZeroAndTwo = [0, 2];

    [Test]
    public async Task ActivePublishRenewal_DoesNotReleaseBucketsToNewPeer()
    {
        using var db = new SqliteOutboxDatabase();
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();
        OutboxLeaseRequest request = Request("relay-a");
        IReadOnlyList<int> owned = await store.AcquireBucketLeasesAsync(request);
        await store.AcquireBucketLeasesAsync(Request("relay-b"));
        db.Time.Advance(TimeSpan.FromSeconds(20));
        bool renewed = await ((IOutboxLeaseRenewalStore)store).RenewBucketLeasesAsync(request, owned);
        await Assert.That(renewed).IsTrue();
        db.Time.Advance(TimeSpan.FromSeconds(20));
        await Assert.That(await store.AcquireBucketLeasesAsync(Request("relay-b"))).IsEmpty();
        // Fair-share changes resume only between publish calls.
        await Assert.That((await store.AcquireBucketLeasesAsync(request)).Count).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ActivePublishRenewal_DoesNotResurrectExpiredOrStolenLease(bool takeover)
    {
        using var db = new SqliteOutboxDatabase();
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();
        OutboxLeaseRequest request = Request("relay-a");
        IReadOnlyList<int> owned = await store.AcquireBucketLeasesAsync(request);
        db.Time.Advance(TimeSpan.FromSeconds(61));
        if (takeover)
        {
            await store.AcquireBucketLeasesAsync(Request("relay-b"));
        }

        await Assert.That(await ((IOutboxLeaseRenewalStore)store).RenewBucketLeasesAsync(request, owned)).IsFalse();
    }

    [Test]
    public async Task Release_SurvivorClaimsEveryBucketOnItsNextAcquisition()
    {
        using var db = new SqliteOutboxDatabase();
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();
        await store.AcquireBucketLeasesAsync(Request("relay-a"));
        await store.AcquireBucketLeasesAsync(Request("relay-b"));
        db.Time.Advance(TimeSpan.FromSeconds(10));
        IReadOnlyList<int> kept = await store.AcquireBucketLeasesAsync(Request("relay-a"));
        await Assert.That((await store.AcquireBucketLeasesAsync(Request("relay-b"))).Count).IsEqualTo(2);

        await store.ReleaseBucketLeasesAsync(Request("relay-a"), kept);

        // No clock advance: relay-a's leases and heartbeat would otherwise stay live for
        // a whole LeaseDuration and hold relay-b at half the table.
        await Assert.That(await store.AcquireBucketLeasesAsync(Request("relay-b"))).IsEquivalentTo(s_allBuckets);
    }

    [Test]
    public async Task Release_StaleHint_StillFreesEveryLeaseOfTheOwner()
    {
        using var db = new SqliteOutboxDatabase();
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();
        await store.AcquireBucketLeasesAsync(Request("relay-a"));

        await store.ReleaseBucketLeasesAsync(Request("relay-a"), []);

        await Assert.That(await store.AcquireBucketLeasesAsync(Request("relay-b"))).IsEquivalentTo(s_allBuckets);
    }

    [Test]
    public async Task Release_AfterPeerTakeover_LeavesPeerLeasesAndHeartbeatAlone()
    {
        using var db = new SqliteOutboxDatabase();
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();
        IReadOnlyList<int> stalled = await store.AcquireBucketLeasesAsync(Request("relay-a"));
        db.Time.Advance(TimeSpan.FromSeconds(61));
        IReadOnlyList<int> takenOver = await store.AcquireBucketLeasesAsync(Request("relay-b"));

        await store.ReleaseBucketLeasesAsync(Request("relay-a"), stalled);

        // Checked before any other store call: renewal and acquisition rewrite the heartbeat.
        await using (OutboxTestContext context = db.CreateContext())
        {
            List<string> running = await context.Set<OutboxRelayInstance>().Where(relay => relay.StoppedAtUtc == null)
                .Select(relay => relay.RelayId).ToListAsync();
            await Assert.That(string.Join(',', running)).IsEqualTo("relay-b");
        }

        await Assert.That(await store.RenewBucketLeasesAsync(Request("relay-b"), takenOver)).IsTrue();
        await Assert.That(await store.AcquireBucketLeasesAsync(Request("relay-b"))).IsEquivalentTo(s_allBuckets);
    }

    [Test]
    public async Task Release_RepeatsUntilAPassFreesNothing_SoAStragglingClaimDoesNotOutliveIt()
    {
        var straggler = new StragglingStatement();
        using var db = new SqliteOutboxDatabase(straggler);
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();
        await store.AcquireBucketLeasesAsync(Request("relay-a"));
        await using (OutboxTestContext context = db.CreateContext())
        {
            // The claim of the round the stop cancelled, run by the server after the release
            // freed the lease it names: a provider that breaks the connection on a slow
            // cancellation leaves such a statement behind.
            string leases = context.Model.FindEntityType(typeof(OutboxLease))!.GetTableName()!;
            long expiryTicks = (db.Time.GetUtcNow() + TimeSpan.FromSeconds(30)).UtcTicks;
            straggler.Arm(
                leases,
                $"UPDATE \"{leases}\" SET \"Owner\" = 'relay-a', \"ExpiresAtUtc\" = {expiryTicks} WHERE \"Bucket\" = 0");
        }

        await store.ReleaseBucketLeasesAsync(Request("relay-a"), s_allBuckets);

        await Assert.That(straggler.Landed).IsTrue();
        await using (OutboxTestContext context = db.CreateContext())
        {
            await Assert.That(await context.Set<OutboxLease>().CountAsync(lease => lease.Owner == "relay-a")).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Release_StampsTheRelayStopped_AndPeersStopCountingItAtOnce()
    {
        using var db = new SqliteOutboxDatabase();
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();
        await store.AcquireBucketLeasesAsync(Request("relay-a"));

        await store.ReleaseBucketLeasesAsync(Request("relay-a"), s_allBuckets);

        // Stamped one tick past the heartbeat sent in the same tick, so that heartbeat, run
        // late, is refused.
        OutboxRelayInstance stopped = await RelayAsync(db, "relay-a");
        await Assert.That(stopped.StoppedAtUtc).IsEqualTo(db.Time.GetUtcNow().AddTicks(1));
        await Assert.That(stopped.LastSeenUtc).IsEqualTo(stopped.StoppedAtUtc!.Value);
        await Assert.That(await store.AcquireBucketLeasesAsync(Request("relay-b"))).IsEquivalentTo(s_allBuckets);
    }

    [Test]
    public async Task Release_StragglingClaimOfTheCancelledRound_IsRefusedByTheStoppedMark()
    {
        var gate = new GatedStatement();
        using var db = new SqliteOutboxDatabase(gate);
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();

        // The first round's claim is held back until after the release, as the server runs a
        // statement that a provider which breaks the connection on cancellation left behind.
        gate.Arm(IsClaim);
        Task<IReadOnlyList<int>> cancelledRound = store.AcquireBucketLeasesAsync(Request("relay-a")).AsTask();
        await gate.Held;
        await store.ReleaseBucketLeasesAsync(Request("relay-a"), []);
        gate.Open();

        await Assert.That(await cancelledRound).IsEmpty();
        await Assert.That(gate.Affected).IsEqualTo(0);
        await AssertStoppedAndHandedOverAsync(db, store);
    }

    [Test]
    public async Task Release_StragglingHeartbeatOfTheCancelledRound_DoesNotBringTheRelayBack()
    {
        var gate = new GatedStatement();
        using var db = new SqliteOutboxDatabase(gate);
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();
        await store.AcquireBucketLeasesAsync(Request("relay-a"));

        // Same tick as the release: only the stamp's extra tick refuses the heartbeat.
        gate.Arm(command => command.CommandText.StartsWith("UPDATE", StringComparison.Ordinal)
            && command.CommandText.Contains(RelaysTable, StringComparison.Ordinal));
        Task<IReadOnlyList<int>> cancelledRound = store.AcquireBucketLeasesAsync(Request("relay-a")).AsTask();
        await gate.Held;
        await store.ReleaseBucketLeasesAsync(Request("relay-a"), s_allBuckets);
        gate.Open();

        await Assert.That(await cancelledRound).IsEmpty();
        await Assert.That(gate.Affected).IsEqualTo(0);
        await AssertStoppedAndHandedOverAsync(db, store);
    }

    [Test]
    public async Task Release_StragglingFirstHeartbeatInsert_DoesNotBringTheRelayBack()
    {
        var gate = new GatedStatement();
        using var db = new SqliteOutboxDatabase(gate);
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();

        // The relay's very first round, stopped before its heartbeat row existed: the release
        // inserts the stopped row, and the late insert loses to it.
        gate.Arm(command => command.CommandText.Contains("INSERT", StringComparison.Ordinal)
            && command.CommandText.Contains(RelaysTable, StringComparison.Ordinal));
        Task<IReadOnlyList<int>> cancelledRound = store.AcquireBucketLeasesAsync(Request("relay-a")).AsTask();
        await gate.Held;
        await store.ReleaseBucketLeasesAsync(Request("relay-a"), []);
        gate.Open();

        await Assert.That(await cancelledRound).IsEmpty();
        await AssertStoppedAndHandedOverAsync(db, store);
    }

    [Test]
    public async Task Release_StragglingClaimOfTheCancelledRound_IsRefusedAfterARestartUnderTheSameId()
    {
        var gate = new GatedStatement();
        using var db = new SqliteOutboxDatabase(gate);
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();

        gate.Arm(IsClaim);
        Task<IReadOnlyList<int>> cancelledRound = store.AcquireBucketLeasesAsync(Request("relay-a")).AsTask();
        await gate.Held;
        await store.ReleaseBucketLeasesAsync(Request("relay-a"), []);

        // A process restarted under the same id heartbeats, which clears the stopped mark.
        // Written directly so that the restart itself claims nothing the straggler could lose to.
        db.Time.Advance(TimeSpan.FromSeconds(1));
        DateTimeOffset restartedAt = db.Time.GetUtcNow();
        await using (OutboxTestContext context = db.CreateContext())
        {
            await context.Set<OutboxRelayInstance>().Where(r => r.RelayId == "relay-a")
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(r => r.LastSeenUtc, restartedAt)
                    .SetProperty(r => r.StoppedAtUtc, (DateTimeOffset?)null));
        }

        gate.Open();

        await Assert.That(await cancelledRound).IsEmpty();
        await Assert.That(gate.Affected).IsEqualTo(0);
        await using (OutboxTestContext context = db.CreateContext())
        {
            await Assert.That(await context.Set<OutboxLease>().CountAsync(lease => lease.Owner != null)).IsEqualTo(0);
        }
    }

    [Test]
    public async Task StoppedRelay_RestartedUnderTheSameId_IsCountedAndClaimsAgain()
    {
        using var db = new SqliteOutboxDatabase();
        await db.CreateStore().AcquireBucketLeasesAsync(Request("relay-a"));
        await db.CreateStore().ReleaseBucketLeasesAsync(Request("relay-a"), s_allBuckets);

        // A new process under the same id: the stopped mark refuses stragglers, not a restart.
        db.Time.Advance(TimeSpan.FromSeconds(1));
        EfCoreOutboxStore<OutboxTestContext> restarted = db.CreateStore();

        await Assert.That(await restarted.AcquireBucketLeasesAsync(Request("relay-a"))).IsEquivalentTo(s_allBuckets);
        await Assert.That((await RelayAsync(db, "relay-a")).StoppedAtUtc).IsNull();
    }

    [Test]
    public async Task StoppedRelay_IsPrunedOnceItCouldNoLongerCountAsActive()
    {
        using var db = new SqliteOutboxDatabase();
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();
        await store.AcquireBucketLeasesAsync(Request("relay-a"));
        await store.ReleaseBucketLeasesAsync(Request("relay-a"), s_allBuckets);
        await store.AcquireBucketLeasesAsync(Request("relay-b"));

        // Pruning runs every tenth heartbeat of a store; a dead relay's row would stay for ten
        // lease durations, a stopped one only for one.
        for (int round = 0; round < 10; round++)
        {
            db.Time.Advance(TimeSpan.FromSeconds(4));
            await store.AcquireBucketLeasesAsync(Request("relay-b"));
        }

        await using OutboxTestContext context = db.CreateContext();
        List<string> relays = await context.Set<OutboxRelayInstance>().Select(relay => relay.RelayId).ToListAsync();
        await Assert.That(string.Join(',', relays)).IsEqualTo("relay-b");
    }

    [Test]
    public async Task DeadHeartbeat_IsPrunedByTheLowestRankedRelay_NotByEveryRelay()
    {
        var commands = new RecordingCommands();
        using var db = new SqliteOutboxDatabase(commands);
        EfCoreOutboxStore<OutboxTestContext> lowest = db.CreateStore();
        EfCoreOutboxStore<OutboxTestContext> follower = db.CreateStore();
        await lowest.AcquireBucketLeasesAsync(Request("relay-a"));
        await follower.AcquireBucketLeasesAsync(Request("relay-b"));
        await AddDeadRelayAsync(db);

        // Every relay reaching its tenth round would delete the same rows: a stampede in a
        // fleet that replaced many pods at once.
        for (int round = 0; round < 9; round++)
        {
            await follower.AcquireBucketLeasesAsync(Request("relay-b"));
        }

        await Assert.That(await RelayIdsAsync(db)).IsEqualTo("relay-a,relay-b,relay-dead");
        await Assert.That(commands.Count(IsRelayDelete)).IsEqualTo(0);

        for (int round = 0; round < 9; round++)
        {
            await lowest.AcquireBucketLeasesAsync(Request("relay-a"));
        }

        await Assert.That(await RelayIdsAsync(db)).IsEqualTo("relay-a,relay-b");
        await Assert.That(commands.Count(IsRelayDelete)).IsEqualTo(1);
    }

    [Test]
    public async Task DeadHeartbeat_IsStillPrunedByAFollower_AtTheSlowerCadence()
    {
        using var db = new SqliteOutboxDatabase();
        EfCoreOutboxStore<OutboxTestContext> lowest = db.CreateStore();
        EfCoreOutboxStore<OutboxTestContext> follower = db.CreateStore();
        await lowest.AcquireBucketLeasesAsync(Request("relay-a"));
        await follower.AcquireBucketLeasesAsync(Request("relay-b"));
        await AddDeadRelayAsync(db);

        // The clock stands still, so relay-a stays active without another round of its own:
        // it never prunes, as a lowest-ranked relay whose deletes keep failing would not.
        for (int round = 0; round < 98; round++)
        {
            await follower.AcquireBucketLeasesAsync(Request("relay-b"));
        }

        await Assert.That(await RelayIdsAsync(db)).IsEqualTo("relay-a,relay-b,relay-dead");
        await follower.AcquireBucketLeasesAsync(Request("relay-b"));
        await Assert.That(await RelayIdsAsync(db)).IsEqualTo("relay-a,relay-b");
    }

    [Test]
    public async Task Renewal_NeverPrunesHeartbeats()
    {
        var commands = new RecordingCommands();
        using var db = new SqliteOutboxDatabase(commands);
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();
        IReadOnlyList<int> owned = await store.AcquireBucketLeasesAsync(Request("relay-a"));
        await AddDeadRelayAsync(db);

        // Renewals race a slow publish against the lease duration; housekeeping waits for
        // the next acquisition.
        for (int round = 0; round < 25; round++)
        {
            db.Time.Advance(TimeSpan.FromSeconds(1));
            await Assert.That(await store.RenewBucketLeasesAsync(Request("relay-a"), owned)).IsTrue();
        }

        await Assert.That(await RelayIdsAsync(db)).IsEqualTo("relay-a,relay-dead");
        await Assert.That(commands.Count(IsRelayDelete)).IsEqualTo(0);
    }

    [Test]
    public async Task Acquisition_ReturnsTheLeasesItWrote_WithoutReadingThemBack()
    {
        var commands = new RecordingCommands();
        using var db = new SqliteOutboxDatabase(commands);
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();

        // Every claim landed.
        IReadOnlyList<int> claimed = await store.AcquireBucketLeasesAsync(Request("relay-a"));
        await Assert.That(string.Join(',', claimed)).IsEqualTo("0,1,2,3");
        await Assert.That(commands.Count(IsOwnedRead)).IsEqualTo(0);

        // Every renewal landed.
        db.Time.Advance(TimeSpan.FromSeconds(5));
        IReadOnlyList<int> renewed = await store.AcquireBucketLeasesAsync(Request("relay-a"));
        await Assert.That(string.Join(',', renewed)).IsEqualTo("0,1,2,3");
        await Assert.That(commands.Count(IsOwnedRead)).IsEqualTo(0);
    }

    [Test]
    public async Task Acquisition_ThatLosesAClaimRace_ReadsTheOwnedLeasesBack()
    {
        var commands = new RecordingCommands();
        using var db = new SqliteOutboxDatabase(commands);
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();

        // A peer takes bucket 0 between this round's read and its claim.
        commands.BeforeFirst(IsClaim, static command =>
        {
            using System.Data.Common.DbCommand steal = command.Connection!.CreateCommand();
            steal.Transaction = command.Transaction;
            steal.CommandText = "UPDATE \"dekaf_outbox_leases\" SET \"Owner\" = 'relay-z', \"ExpiresAtUtc\" = "
                + DateTimeOffset.MaxValue.UtcTicks + " WHERE \"Bucket\" = 0";
            steal.ExecuteNonQuery();
        });
        IReadOnlyList<int> owned = await store.AcquireBucketLeasesAsync(Request("relay-a"));

        await Assert.That(string.Join(',', owned)).IsEqualTo("1,2,3");
        await Assert.That(commands.Count(IsOwnedRead)).IsEqualTo(1);
    }

    [Test]
    public async Task RelayWhoseHeartbeatIsExactlyOneLeaseOld_NoLongerCountsAsActive()
    {
        using var db = new SqliteOutboxDatabase();
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();
        await Assert.That(await store.AcquireBucketLeasesAsync(Request("relay-a"))).IsEquivalentTo(s_allBuckets);

        // At the tick relay-a's leases expire its heartbeat lapses too, so relay-b takes the
        // whole table instead of leaving half of it to a relay that is gone.
        db.Time.Advance(TimeSpan.FromSeconds(30));
        await Assert.That(await store.AcquireBucketLeasesAsync(Request("relay-b"))).IsEquivalentTo(s_allBuckets);
    }

    [Test]
    public async Task GetNextBatch_CompiledQueryIsIsolatedForEachModelOfTheSameContextType()
    {
        foreach (string prefix in new[] { "first", "second" })
        {
            using var connection = new SqliteConnection("Data Source=:memory:");
            connection.Open();
            DbContextOptions<MappedContext> options = new DbContextOptionsBuilder<MappedContext>().UseSqlite(connection)
                .ReplaceService<IModelCacheKeyFactory, MappedModelCacheKeyFactory>().Options;
            var factory = new MappedContextFactory(options, prefix);
            await using MappedContext context = factory.CreateDbContext();
            await context.Database.EnsureCreatedAsync();
            context.AddOutboxMessage(NewRow(0, prefix + "-1"));
            context.AddOutboxMessage(NewRow(0, prefix + "-2"));
            await context.SaveChangesAsync();
            var store = new EfCoreOutboxStore<MappedContext>(factory);

            IReadOnlyList<OutboxMessage> batch = await store.GetNextBatchAsync(bucket: 0, maxCount: 1);
            await Assert.That(batch.Count).IsEqualTo(1);
            await Assert.That(System.Text.Encoding.UTF8.GetString(batch[0].Value!)).IsEqualTo(prefix + "-1");
        }
    }

    private static async Task AddDeadRelayAsync(SqliteOutboxDatabase db)
    {
        await using OutboxTestContext context = db.CreateContext();
        context.Set<OutboxRelayInstance>().Add(new OutboxRelayInstance
        {
            RelayId = "relay-dead",
            LastSeenUtc = db.Time.GetUtcNow() - TimeSpan.FromMinutes(10)
        });
        await context.SaveChangesAsync();
    }

    private static async Task<string> RelayIdsAsync(SqliteOutboxDatabase db)
    {
        await using OutboxTestContext context = db.CreateContext();
        List<string> relays = await context.Set<OutboxRelayInstance>().Select(relay => relay.RelayId).ToListAsync();
        relays.Sort(StringComparer.Ordinal);
        return string.Join(',', relays);
    }

    private static bool IsRelayDelete(string sql)
    {
        return sql.StartsWith("DELETE", StringComparison.Ordinal) && sql.Contains(RelaysTable, StringComparison.Ordinal);
    }

    // The read back of an acquisition: the only lease query that filters on the new expiry.
    private static bool IsOwnedRead(string sql)
    {
        return sql.StartsWith("SELECT", StringComparison.Ordinal)
            && sql.Contains("\"dekaf_outbox_leases\"", StringComparison.Ordinal)
            && sql.Contains("\"ExpiresAtUtc\" = ", StringComparison.Ordinal);
    }

    /// <summary>Records every command, and runs an action before the first one that matches.</summary>
    private sealed class RecordingCommands : DbCommandInterceptor
    {
        private readonly List<string> _sql = [];
        private Func<System.Data.Common.DbCommand, bool>? _match;
        private Action<System.Data.Common.DbCommand>? _before;

        public int Count(Func<string, bool> predicate)
        {
            lock (_sql)
            {
                return _sql.Count(predicate);
            }
        }

        public void Clear()
        {
            lock (_sql)
            {
                _sql.Clear();
            }
        }

        public void BeforeFirst(Func<System.Data.Common.DbCommand, bool> match, Action<System.Data.Common.DbCommand> before)
        {
            _before = before;
            _match = match;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Record(command);
            return new(result);
        }

        public override ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData,
            InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return new(result);
        }

        private void Record(System.Data.Common.DbCommand command)
        {
            lock (_sql)
            {
                _sql.Add(command.CommandText);
            }

            if (_match is { } match && match(command))
            {
                _match = null;
                _before!(command);
            }
        }
    }

    private const string RelaysTable = "\"dekaf_outbox_relays\"";

    private static bool IsClaim(System.Data.Common.DbCommand command)
    {
        return command.CommandText.StartsWith("UPDATE", StringComparison.Ordinal)
        && command.CommandText.Contains("\"dekaf_outbox_leases\"", StringComparison.Ordinal)
        && command.CommandText.Contains("\"Owner\" IS NULL", StringComparison.Ordinal);
    }

    private static async Task<OutboxRelayInstance> RelayAsync(SqliteOutboxDatabase db, string relayId)
    {
        await using OutboxTestContext context = db.CreateContext();
        return await context.Set<OutboxRelayInstance>().AsNoTracking().SingleAsync(r => r.RelayId == relayId);
    }

    /// <summary>
    /// The relay is still stopped after its straggler ran, owns nothing, and a peer takes the
    /// whole table on its next acquisition without waiting for anything to expire.
    /// </summary>
    private static async Task AssertStoppedAndHandedOverAsync(
        SqliteOutboxDatabase db, EfCoreOutboxStore<OutboxTestContext> store)
    {
        await Assert.That((await RelayAsync(db, "relay-a")).StoppedAtUtc).IsNotNull();
        await using (OutboxTestContext context = db.CreateContext())
        {
            await Assert.That(await context.Set<OutboxLease>().CountAsync(lease => lease.Owner == "relay-a")).IsEqualTo(0);
        }

        await Assert.That(await store.AcquireBucketLeasesAsync(Request("relay-b"))).IsEquivalentTo(s_allBuckets);
    }

    /// <summary>
    /// Holds back the first command that matches until <see cref="Open"/>, as the server runs
    /// a statement late that a cancelled round left behind.
    /// </summary>
    private sealed class GatedStatement : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Func<System.Data.Common.DbCommand, bool>? _match;
        private System.Data.Common.DbCommand? _gated;

        public Task Held => _held.Task;

        public int? Affected
        {
            get; private set;
        }

        public void Arm(Func<System.Data.Common.DbCommand, bool> match)
        {
            Volatile.Write(ref _match, match);
        }

        public void Open()
        {
            _open.TrySetResult();
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            await HoldAsync(command);
            return result;
        }

        public override async ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData,
            InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await HoldAsync(command);
            return result;
        }

        public override ValueTask<int> NonQueryExecutedAsync(
            System.Data.Common.DbCommand command, CommandExecutedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (ReferenceEquals(command, _gated))
            {
                Affected = result;
            }

            return new(result);
        }

        private async Task HoldAsync(System.Data.Common.DbCommand command)
        {
            if (Volatile.Read(ref _match) is { } match && match(command)
                && Interlocked.CompareExchange(ref _match, null, match) == match)
            {
                _gated = command;
                _held.TrySetResult();
                await _open.Task;
            }
        }
    }

    [Test]
    public async Task ClockSetBack_DoesNotShortenALease_AndDoesNotReportItOwned()
    {
        using var db = new SqliteOutboxDatabase();
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();
        await store.AcquireBucketLeasesAsync(Request("relay-a"));
        List<DateTimeOffset> written = await LeaseExpiriesAsync(db);

        // The host's clock is corrected backwards by more than a renew interval.
        db.Time.Advance(TimeSpan.FromSeconds(-25));
        IReadOnlyList<int> owned = await store.AcquireBucketLeasesAsync(Request("relay-a"));

        // The relay trusts what it is told for a whole lease duration from now. The expiry
        // left in place cannot promise that on a peer's clock, so nothing is reported, and
        // nothing is shortened either: peers may have planned around the later expiry.
        await Assert.That(owned).IsEmpty();
        await Assert.That(await LeaseExpiriesAsync(db)).IsEquivalentTo(written);

        db.Time.Advance(TimeSpan.FromSeconds(25));
        await Assert.That(await store.AcquireBucketLeasesAsync(Request("relay-a"))).IsEquivalentTo(s_allBuckets);
    }

    [Test]
    public async Task ClockSetBack_ClaimsNoFreeBucket()
    {
        using var db = new SqliteOutboxDatabase();
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();
        await store.AcquireBucketLeasesAsync(Request("relay-a"));
        await using (OutboxTestContext context = db.CreateContext())
        {
            await context.Set<OutboxLease>().Where(lease => lease.Bucket >= 2)
                .ExecuteUpdateAsync(setters => setters.SetProperty(lease => lease.Owner, (string?)null));
        }

        // Behind its own heartbeat, the expiry this host computes is too early: a peer could
        // take a bucket claimed now while this relay still counted a whole lease duration.
        db.Time.Advance(TimeSpan.FromSeconds(-25));
        IReadOnlyList<int> owned = await store.AcquireBucketLeasesAsync(Request("relay-a"));

        await Assert.That(owned).IsEmpty();
        await using (OutboxTestContext context = db.CreateContext())
        {
            await Assert.That(await context.Set<OutboxLease>().CountAsync(lease => lease.Owner == null)).IsEqualTo(2);
        }

        db.Time.Advance(TimeSpan.FromSeconds(25));
        await Assert.That(await store.AcquireBucketLeasesAsync(Request("relay-a"))).IsEquivalentTo(s_allBuckets);
    }

    [Test]
    public async Task ClockSetBack_RenewalDoesNotShortenALease_AndReportsTheBucketsLost()
    {
        using var db = new SqliteOutboxDatabase();
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();
        await store.AcquireBucketLeasesAsync(Request("relay-a"));
        List<DateTimeOffset> written = await LeaseExpiriesAsync(db);

        db.Time.Advance(TimeSpan.FromSeconds(-25));
        bool renewed = await store.RenewBucketLeasesAsync(Request("relay-a"), s_allBuckets);

        // The relay reacquires instead of publishing under a lease it believes is longer
        // than the one its peers read.
        await Assert.That(renewed).IsFalse();
        await Assert.That(await LeaseExpiriesAsync(db)).IsEquivalentTo(written);
    }

    [Test]
    public async Task Heartbeat_OnlyMovesForward()
    {
        using var db = new SqliteOutboxDatabase();
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();
        await store.AcquireBucketLeasesAsync(Request("relay-a"));
        DateTimeOffset recorded = db.Time.GetUtcNow();

        // A statement of an earlier round that the server runs late carries an earlier time.
        db.Time.Advance(TimeSpan.FromSeconds(-25));
        await store.AcquireBucketLeasesAsync(Request("relay-a"));

        await using OutboxTestContext context = db.CreateContext();
        OutboxRelayInstance heartbeat = await context.Set<OutboxRelayInstance>().SingleAsync();
        await Assert.That(heartbeat.LastSeenUtc).IsEqualTo(recorded);
    }

    private static async Task<List<DateTimeOffset>> LeaseExpiriesAsync(SqliteOutboxDatabase db)
    {
        await using OutboxTestContext context = db.CreateContext();
        return await context.Set<OutboxLease>().OrderBy(lease => lease.Bucket)
            .Select(lease => lease.ExpiresAtUtc).ToListAsync();
    }

    /// <summary>Runs a claim for a released lease right after the release's first lease statement.</summary>
    /// <summary>Runs one statement right after the first UPDATE of <c>table</c>: the release's first pass.</summary>
    private sealed class StragglingStatement : DbCommandInterceptor
    {
        private string? _statement;
        private string? _table;
        private int _landed;

        public bool Landed => Volatile.Read(ref _landed) != 0;

        public void Arm(string table, string statement)
        {
            _table = table;
            Volatile.Write(ref _statement, statement);
        }

        public override async ValueTask<int> NonQueryExecutedAsync(
            System.Data.Common.DbCommand command, CommandExecutedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _statement) is { } statement
                && command.CommandText.Contains("UPDATE", StringComparison.Ordinal)
                && command.CommandText.Contains(_table!, StringComparison.Ordinal)
                && Interlocked.Exchange(ref _landed, 1) == 0)
            {
                using System.Data.Common.DbCommand straggler = command.Connection!.CreateCommand();
                straggler.CommandText = statement;
                await straggler.ExecuteNonQueryAsync(cancellationToken);
            }

            return result;
        }
    }

    [Test]
    public async Task OwnershipAcquisition_MatchesLegacyAcquisition()
    {
        using var db = new SqliteOutboxDatabase();
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();

        IReadOnlyList<int> owned = await ((IOutboxLeaseOwnershipStore)store).AcquireBucketLeasesAsync(Request("relay-a"), [2]);

        await Assert.That(owned).IsEquivalentTo(s_allBuckets);
    }

    private static OutboxLeaseRequest Request(string relayId, int bucketCount = 4)
    {
        return new()
        {
            RelayId = relayId,
            BucketCount = bucketCount,
            LeaseDuration = TimeSpan.FromSeconds(30)
        };
    }

    [Test]
    public async Task SingleRelay_AcquiresAllBuckets()
    {
        using var db = new SqliteOutboxDatabase();
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();

        IReadOnlyList<int> owned = await store.AcquireBucketLeasesAsync(Request("relay-a"));

        await Assert.That(owned).IsEquivalentTo(s_allBuckets);
    }

    [Test]
    public async Task Renewal_KeepsOwnershipAndExtendsExpiry()
    {
        using var db = new SqliteOutboxDatabase();
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();

        await store.AcquireBucketLeasesAsync(Request("relay-a"));
        db.Time.Advance(TimeSpan.FromSeconds(20));
        IReadOnlyList<int> renewed = await store.AcquireBucketLeasesAsync(Request("relay-a"));

        await Assert.That(renewed).IsEquivalentTo(s_allBuckets);

        // 25 more seconds: past the original expiry but inside the renewed lease, so a
        // second relay can register but must not steal anything yet.
        db.Time.Advance(TimeSpan.FromSeconds(25));
        IReadOnlyList<int> stolen = await store.AcquireBucketLeasesAsync(Request("relay-b"));
        await Assert.That(stolen).IsEmpty();
    }

    [Test]
    public async Task ExpiredLeases_AreClaimedByNewRelay()
    {
        using var db = new SqliteOutboxDatabase();
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();

        await store.AcquireBucketLeasesAsync(Request("relay-a"));
        // Past lease expiry AND past relay-a's heartbeat activity window: relay-a is
        // considered dead, so relay-b's fair share is the whole table.
        db.Time.Advance(TimeSpan.FromSeconds(61));

        IReadOnlyList<int> owned = await store.AcquireBucketLeasesAsync(Request("relay-b"));

        await Assert.That(owned).IsEquivalentTo(s_allBuckets);
    }

    [Test]
    public async Task TwoActiveRelays_ConvergeToFairShare()
    {
        using var db = new SqliteOutboxDatabase();
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();

        IReadOnlyList<int> first = await store.AcquireBucketLeasesAsync(Request("relay-a"));
        await Assert.That(first.Count).IsEqualTo(4);

        // relay-b comes up: it registers a heartbeat but everything is validly leased.
        IReadOnlyList<int> second = await store.AcquireBucketLeasesAsync(Request("relay-b"));
        await Assert.That(second).IsEmpty();

        // relay-a's next renewal sees two active relays and releases down to its fair share.
        db.Time.Advance(TimeSpan.FromSeconds(10));
        IReadOnlyList<int> rebalanced = await store.AcquireBucketLeasesAsync(Request("relay-a"));
        await Assert.That(rebalanced.Count).IsEqualTo(2);

        // relay-b now claims the released buckets.
        IReadOnlyList<int> claimed = await store.AcquireBucketLeasesAsync(Request("relay-b"));
        await Assert.That(claimed.Count).IsEqualTo(2);

        int[] overlap = rebalanced.Intersect(claimed).ToArray();
        await Assert.That(overlap).IsEmpty();
    }

    [Test]
    public async Task JoinerIntoAFleetWithMoreRelaysThanBuckets_TakesNothing_WhateverItsId()
    {
        using var db = new SqliteOutboxDatabase();
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();
        string[] incumbents = ["relay-m", "relay-n"];
        for (int round = 0; round < 3; round++)
        {
            foreach (string relay in incumbents)
            {
                await store.AcquireBucketLeasesAsync(Request(relay, bucketCount: 2));
            }

            db.Time.Advance(TimeSpan.FromSeconds(10));
        }

        // "relay-a" sorts first. Ranked by id alone it would be given a bucket, and
        // "relay-n" would hand over one that it is publishing.
        for (int round = 0; round < 3; round++)
        {
            await Assert.That(await store.AcquireBucketLeasesAsync(Request("relay-a", bucketCount: 2))).IsEmpty();
            foreach (string relay in incumbents)
            {
                await Assert.That((await store.AcquireBucketLeasesAsync(Request(relay, bucketCount: 2))).Count).IsEqualTo(1);
            }

            db.Time.Advance(TimeSpan.FromSeconds(10));
        }
    }

    [Test]
    public async Task DistantStandby_RefreshesItsHeartbeatEveryOtherRound_AndStillTakesOver()
    {
        using var db = new SqliteOutboxDatabase();
        // One store per relay, as in separate pods: the standby rests inside its own store.
        EfCoreOutboxStore<OutboxTestContext> owner = db.CreateStore();
        EfCoreOutboxStore<OutboxTestContext> next = db.CreateStore();
        EfCoreOutboxStore<OutboxTestContext> distant = db.CreateStore();

        async Task RoundAsync()
        {
            await owner.AcquireBucketLeasesAsync(Request("relay-a", bucketCount: 1));
            await next.AcquireBucketLeasesAsync(Request("relay-b", bucketCount: 1));
            await distant.AcquireBucketLeasesAsync(Request("relay-c", bucketCount: 1));
            db.Time.Advance(TimeSpan.FromSeconds(10));
        }

        // "relay-b" is the one standby the bucket needs next in line; "relay-c" is behind it.
        await RoundAsync();
        DateTimeOffset full = await HeartbeatAsync(db, "relay-c");
        await RoundAsync();
        await Assert.That(await HeartbeatAsync(db, "relay-c")).IsEqualTo(full);
        await RoundAsync();
        await Assert.That(await HeartbeatAsync(db, "relay-c")).IsEqualTo(full + TimeSpan.FromSeconds(20));
        await Assert.That(await HeartbeatAsync(db, "relay-b")).IsEqualTo(full + TimeSpan.FromSeconds(20));

        // Everybody ahead of it is gone: it moves up and takes the bucket once the lease lapses.
        IReadOnlyList<int> owned = [];
        for (int round = 0; round < 6 && owned.Count == 0; round++)
        {
            db.Time.Advance(TimeSpan.FromSeconds(10));
            owned = await distant.AcquireBucketLeasesAsync(Request("relay-c", bucketCount: 1));
        }

        await Assert.That(owned.Count).IsEqualTo(1);
    }

    private static async Task<DateTimeOffset> HeartbeatAsync(SqliteOutboxDatabase db, string relayId)
    {
        await using OutboxTestContext context = db.CreateContext();
        return (await context.Set<OutboxRelayInstance>().AsNoTracking().SingleAsync(r => r.RelayId == relayId)).LastSeenUtc;
    }

    [Test]
    public async Task GetNextBatch_ReturnsOldestRowsForBucketOnly()
    {
        using var db = new SqliteOutboxDatabase();
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();
        await db.InsertRowsAsync(
            NewRow(bucket: 0, value: "a"),
            NewRow(bucket: 1, value: "other-bucket"),
            NewRow(bucket: 0, value: "b"),
            NewRow(bucket: 0, value: "c"));

        IReadOnlyList<OutboxMessage> batch = await store.GetNextBatchAsync(bucket: 0, maxCount: 2);

        await Assert.That(batch.Count).IsEqualTo(2);
        await Assert.That(batch[0].Id).IsLessThan(batch[1].Id);
        await Assert.That(batch[0].Value).IsEquivalentTo("a"u8.ToArray());
        await Assert.That(batch[1].Value).IsEquivalentTo("b"u8.ToArray());
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GetBucketsWithPending_ReturnsOnlyRequestedBucketsWithRows(bool acquireFirst)
    {
        using var db = new SqliteOutboxDatabase();
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();
        await db.InsertRowsAsync(
            NewRow(bucket: 0, value: "a"),
            NewRow(bucket: 2, value: "b"),
            NewRow(bucket: 3, value: "not-requested"));

        if (acquireFirst)
        {
            await store.AcquireBucketLeasesAsync(Request("relay-a"));
        }

        IReadOnlyList<int> pending = await store.GetBucketsWithPendingAsync([0, 1, 2]);

        int[] sorted = pending.Order().ToArray();
        await Assert.That(sorted).IsEquivalentTo(s_bucketsZeroAndTwo);
        await Assert.That(await store.GetBucketsWithPendingAsync([])).IsEmpty();
    }

    [Test]
    public async Task AcquireBucketLeases_RowsBeyondBucketCount_Throws()
    {
        using var db = new SqliteOutboxDatabase();
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();
        // A writer configured with a larger bucket count than this relay: its rows would
        // silently never publish, so lease acquisition must fail loudly instead.
        await db.InsertRowsAsync(NewRow(bucket: 7, value: "orphan"));

        await Assert.That(async () => await store.AcquireBucketLeasesAsync(Request("relay-a", bucketCount: 4)))
            .Throws<OutboxMisconfigurationException>();
    }

    [Test]
    public async Task ThreeRelays_NewJoinerIsNotStarved()
    {
        using var db = new SqliteOutboxDatabase();
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();

        // a and b converge to 2 buckets each.
        await store.AcquireBucketLeasesAsync(Request("relay-a"));
        await store.AcquireBucketLeasesAsync(Request("relay-b"));
        db.Time.Advance(TimeSpan.FromSeconds(10));
        await store.AcquireBucketLeasesAsync(Request("relay-a"));
        await store.AcquireBucketLeasesAsync(Request("relay-b"));

        // c joins: with a uniform ceiling share (ceil(4/3) = 2) neither incumbent would ever
        // release and c would starve forever. Rank-based shares sum to exactly 4 (2/1/1),
        // so one incumbent releases and c claims.
        IReadOnlyList<int> firstTry = await store.AcquireBucketLeasesAsync(Request("relay-c"));
        await Assert.That(firstTry).IsEmpty();

        db.Time.Advance(TimeSpan.FromSeconds(10));
        IReadOnlyList<int> a = await store.AcquireBucketLeasesAsync(Request("relay-a"));
        IReadOnlyList<int> b = await store.AcquireBucketLeasesAsync(Request("relay-b"));
        IReadOnlyList<int> c = await store.AcquireBucketLeasesAsync(Request("relay-c"));

        await Assert.That(a.Count).IsEqualTo(2);
        await Assert.That(b.Count).IsEqualTo(1);
        await Assert.That(c.Count).IsEqualTo(1);
        int[] union = a.Concat(b).Concat(c).Order().ToArray();
        await Assert.That(union).IsEquivalentTo(s_allBuckets);
    }

    [Test]
    public async Task StaleLeaseRowsBeyondBucketCount_NeverParticipateInFairShare()
    {
        using var db = new SqliteOutboxDatabase();
        // Leftovers from a previous 12-bucket deployment: stale lease rows 8..11, some
        // still "owned". They must neither count toward this relay's share nor be renewed.
        await using (OutboxTestContext context = db.CreateContext())
        {
            for (int bucket = 8; bucket < 12; bucket++)
            {
                context.Set<OutboxLease>().Add(new OutboxLease
                {
                    Bucket = bucket,
                    Owner = bucket % 2 == 0 ? "ghost-relay" : null,
                    ExpiresAtUtc = DateTimeOffset.MinValue
                });
            }

            await context.SaveChangesAsync();
        }

        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();
        IReadOnlyList<int> owned = await store.AcquireBucketLeasesAsync(Request("relay-a", bucketCount: 4));

        await Assert.That(owned).IsEquivalentTo(s_allBuckets);
    }

    [Test]
    public async Task TransientHeartbeatFailure_IsNotSwallowed_RetrySucceeds()
    {
        // A DbUpdateException that created nothing must not be misread as a benign
        // concurrent-insert race: the store verifies and rethrows, and the next attempt
        // (relay backoff) proceeds normally. Save call 1 = the heartbeat insert.
        using var db = new SqliteOutboxDatabase(new FailingSaveInterceptor(failOnCallNumber: 1));
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();

        await Assert.That(async () => await store.AcquireBucketLeasesAsync(Request("relay-a")))
            .Throws<DbUpdateException>();

        IReadOnlyList<int> owned = await store.AcquireBucketLeasesAsync(Request("relay-a"));
        await Assert.That(owned).IsEquivalentTo(s_allBuckets);
    }

    [Test]
    public async Task TransientSeedingFailure_DoesNotLatchSeededFlag_RetrySucceeds()
    {
        // Save call 2 = the lease seeding on a fresh store (call 1 is the heartbeat insert).
        // A seeding failure must rethrow rather than latch _leasesSeeded, or buckets would
        // stay unclaimable forever.
        using var db = new SqliteOutboxDatabase(new FailingSaveInterceptor(failOnCallNumber: 2));
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();

        await Assert.That(async () => await store.AcquireBucketLeasesAsync(Request("relay-a")))
            .Throws<DbUpdateException>();

        IReadOnlyList<int> owned = await store.AcquireBucketLeasesAsync(Request("relay-a"));
        await Assert.That(owned).IsEquivalentTo(s_allBuckets);
    }

    [Test]
    public async Task MarkPublished_DeletesOnlyGivenIdsInBucket()
    {
        using var db = new SqliteOutboxDatabase();
        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();
        await db.InsertRowsAsync(
            NewRow(bucket: 0, value: "a"),
            NewRow(bucket: 0, value: "b"),
            NewRow(bucket: 1, value: "keep"));

        IReadOnlyList<OutboxMessage> batch = await store.GetNextBatchAsync(bucket: 0, maxCount: 10);
        await store.MarkPublishedAsync(0, [batch[0]]);

        IReadOnlyList<OutboxMessage> remaining0 = await store.GetNextBatchAsync(bucket: 0, maxCount: 10);
        IReadOnlyList<OutboxMessage> remaining1 = await store.GetNextBatchAsync(bucket: 1, maxCount: 10);
        await Assert.That(remaining0.Count).IsEqualTo(1);
        await Assert.That(remaining0[0].Value).IsEquivalentTo("b"u8.ToArray());
        await Assert.That(remaining1.Count).IsEqualTo(1);
    }

    [Test]
    public async Task AddOutboxMessage_EnqueueHelper_PersistsSerializedRow()
    {
        using var db = new SqliteOutboxDatabase();

        await using (OutboxTestContext context = db.CreateContext())
        {
            context.AddOutboxMessage(
                "orders", "order-1", "payload",
                Serializers.String, Serializers.String,
                headers: new Headers().Add("trace", "abc"),
                bucketCount: 4);
            await context.SaveChangesAsync();
        }

        EfCoreOutboxStore<OutboxTestContext> store = db.CreateStore();
        int expectedBucket = OutboxBucket.Compute("order-1"u8.ToArray(), Guid.Empty, 4);
        IReadOnlyList<OutboxMessage> batch = await store.GetNextBatchAsync(expectedBucket, maxCount: 10);

        await Assert.That(batch.Count).IsEqualTo(1);
        await Assert.That(batch[0].Topic).IsEqualTo("orders");
        await Assert.That(batch[0].Key).IsEquivalentTo("order-1"u8.ToArray());
        await Assert.That(batch[0].Value).IsEquivalentTo("payload"u8.ToArray());
        Headers headers = OutboxHeaderCodec.Decode(batch[0].Headers)!;
        await Assert.That(headers[0].Key).IsEqualTo("trace");
    }

    [Test]
    public async Task CustomTableNamesAndSchema_TablesCreatedAndStoreRoundTrips()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        DbContextOptions<CustomNamesContext> contextOptions = new DbContextOptionsBuilder<CustomNamesContext>()
            .UseSqlite(connection)
            .Options;
        await using (var context = new CustomNamesContext(contextOptions))
        {
            await context.Database.EnsureCreatedAsync();
            context.AddOutboxMessage(NewRow(bucket: 0, value: "custom"));
            await context.SaveChangesAsync();
        }

        var tables = new List<string>();
        using (SqliteCommand command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type='table'";
            using SqliteDataReader reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                tables.Add(reader.GetString(0));
            }
        }

        await Assert.That(tables).Contains("custom_outbox");
        await Assert.That(tables).Contains("custom_outbox_leases");
        await Assert.That(tables).Contains("custom_outbox_relays");
        await Assert.That(tables).DoesNotContain(OutboxModelOptions.DefaultMessagesTableName);

        var store = new EfCoreOutboxStore<CustomNamesContext>(new CustomNamesFactory(contextOptions));
        IReadOnlyList<int> owned = await store.AcquireBucketLeasesAsync(Request("relay-a"));
        await Assert.That(owned).IsEquivalentTo(s_allBuckets);

        IReadOnlyList<OutboxMessage> batch = await store.GetNextBatchAsync(bucket: 0, maxCount: 10);
        await Assert.That(batch.Count).IsEqualTo(1);
        await store.MarkPublishedAsync(0, [batch[0]]);
        await Assert.That(await store.GetBucketsWithPendingAsync([0])).IsEmpty();
    }

    public sealed class CustomNamesContext(DbContextOptions<CustomNamesContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.UseDekafOutbox(new OutboxModelOptions
            {
                MessagesTableName = "custom_outbox",
                LeasesTableName = "custom_outbox_leases",
                RelaysTableName = "custom_outbox_relays"
            });
        }
    }

    private sealed class CustomNamesFactory(DbContextOptions<CustomNamesContext> options)
        : IDbContextFactory<CustomNamesContext>
    {
        public CustomNamesContext CreateDbContext()
        {
            return new(options);
        }
    }

    private static OutboxMessage NewRow(int bucket, string value)
    {
        return new()
        {
            MessageId = Guid.NewGuid(),
            Bucket = bucket,
            Topic = "topic",
            Value = System.Text.Encoding.UTF8.GetBytes(value),
            CreatedAtUtc = new DateTimeOffset(2026, 7, 22, 0, 0, 0, TimeSpan.Zero)
        };
    }

    public sealed class OutboxTestContext(DbContextOptions<OutboxTestContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.UseDekafOutbox();
        }
    }

    /// <summary>
    /// Fails exactly the Nth SaveChanges call. On a fresh store, call 1 is the heartbeat
    /// insert and call 2 is the lease seeding, so tests can target either path.
    /// </summary>
    private sealed class FailingSaveInterceptor(int failOnCallNumber) : SaveChangesInterceptor
    {
        private int _calls;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (++_calls == failOnCallNumber)
            {
                throw new DbUpdateException("Simulated transient save failure.");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class SqliteOutboxDatabase : IDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly DbContextOptions<OutboxTestContext> _options;

        public SqliteOutboxDatabase(IInterceptor? interceptor = null)
        {
            _connection = new SqliteConnection("DataSource=:memory:");
            _connection.Open();
            DbContextOptionsBuilder<OutboxTestContext> builder = new DbContextOptionsBuilder<OutboxTestContext>()
                .UseSqlite(_connection);
            if (interceptor is not null)
            {
                builder.AddInterceptors(interceptor);
            }

            _options = builder.Options;
            // A SaveChanges interceptor never fires during EnsureCreated (DDL only), so the
            // shared options are safe here.
            using OutboxTestContext context = CreateContext();
            context.Database.EnsureCreated();
        }

        public FakeOutboxTimeProvider Time
        {
            get;
        } = new();

        public OutboxTestContext CreateContext()
        {
            return new(_options);
        }

        public EfCoreOutboxStore<OutboxTestContext> CreateStore()
        {
            return new(new ContextFactory(_options), Time);
        }

        public async Task InsertRowsAsync(params OutboxMessage[] rows)
        {
            await using OutboxTestContext context = CreateContext();
            foreach (OutboxMessage row in rows)
            {
                context.AddOutboxMessage(row);
            }

            await context.SaveChangesAsync();
        }

        public void Dispose()
        {
            _connection.Dispose();
        }

        private sealed class ContextFactory(DbContextOptions<OutboxTestContext> options)
            : IDbContextFactory<OutboxTestContext>
        {
            public OutboxTestContext CreateDbContext()
            {
                return new(options);
            }
        }
    }
}
