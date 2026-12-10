using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Extensions.DependencyInjection;
using Dekaf.Protocol;
using Dekaf.ShareConsumer;
using Dekaf.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Dekaf.Tests.Unit.Testing;

public sealed class InMemoryShareRecordStateTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Members_SkipAcquiredRecordsAndPreserveEarlierGap(bool withFault)
    {
        var cluster = new InMemoryKafkaCluster();
        await ProduceRecords(cluster, 3);
        if (withFault)
        {
            for (int index = 0; index < 3; index++)
            {
                cluster.FaultPlan.PauseNext(new KafkaFaultScope(KafkaFaultOperation.ShareConsume)).Release();
            }
        }

        await using InMemoryShareConsumer<string, string> first = CreateConsumer(cluster);
        await using InMemoryShareConsumer<string, string> second = CreateConsumer(cluster);
        ShareConsumeResult<string, string> firstRecord = await first.PollAsync().FirstAsync();
        List<ShareConsumeResult<string, string>> secondRecords = await second.PollAsync().ToListAsync();

        await Assert.That(firstRecord.Offset).IsEqualTo(0);
        await Assert.That(secondRecords.Select(record => record.Offset).ToArray()).IsEquivalentTo([1L, 2L]);
        await second.CommitAsync();
        await Assert.That(cluster.GetCommittedShareOffset("workers", new TopicPartition("shared", 0))).IsEqualTo(0);
        first.Acknowledge(firstRecord, AcknowledgeType.Release);
        await first.CommitAsync();
        List<ShareConsumeResult<string, string>> redelivered = await second.PollAsync().ToListAsync();
        await Assert.That(redelivered.Select(record => record.Offset).ToArray()).IsEquivalentTo([0L]);
        await Assert.That(redelivered[0].DeliveryCount).IsEqualTo(2);
        await second.CommitAsync();
        await Assert.That(cluster.GetCommittedShareOffset("workers", new TopicPartition("shared", 0))).IsEqualTo(3);
    }

    [Test]
    [Arguments(AcknowledgeType.Accept)]
    [Arguments(AcknowledgeType.Reject)]
    public async Task Commit_ArchivesAcknowledgedRecordAfterReleaseGap(AcknowledgeType acknowledgement)
    {
        var cluster = new InMemoryKafkaCluster();
        await ProduceRecords(cluster, 3);
        await using InMemoryShareConsumer<string, string> consumer = CreateConsumer(cluster);
        List<ShareConsumeResult<string, string>> records = await consumer.PollAsync().ToListAsync();
        consumer.Acknowledge(records[0], AcknowledgeType.Accept);
        consumer.Acknowledge(records[1], AcknowledgeType.Release);
        consumer.Acknowledge(records[2], acknowledgement);
        await consumer.CommitAsync();

        await Assert.That(cluster.GetCommittedShareOffset("workers", new TopicPartition("shared", 0))).IsEqualTo(1);
        List<ShareConsumeResult<string, string>> redelivered = await consumer.PollAsync().ToListAsync();
        await Assert.That(redelivered.Select(record => record.Offset).ToArray()).IsEquivalentTo([1L]);
        await consumer.CommitAsync();
        await Assert.That(cluster.GetCommittedShareOffset("workers", new TopicPartition("shared", 0))).IsEqualTo(3);
        await Assert.That(await consumer.PollAsync().ToListAsync()).IsEmpty();
    }

    [Test]
    public async Task Release_ArchivesAfterFiveDeliveriesByDefault()
    {
        var cluster = new InMemoryKafkaCluster();
        await ProduceRecords(cluster, 1);
        await using InMemoryShareConsumer<string, string> consumer = CreateConsumer(cluster);
        for (int delivery = 1; delivery <= 5; delivery++)
        {
            ShareConsumeResult<string, string> record = await consumer.PollAsync().FirstAsync();
            await Assert.That(record.DeliveryCount).IsEqualTo(delivery);
            consumer.Acknowledge(record, AcknowledgeType.Release);
            await consumer.CommitAsync();
        }

        await Assert.That(await consumer.PollAsync().ToListAsync()).IsEmpty();
        await Assert.That(cluster.GetCommittedShareOffset("workers", new TopicPartition("shared", 0))).IsEqualTo(1);
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    public async Task Constructor_RejectsInvalidDeliveryCountLimit(int limit)
    {
        await Assert.That(() => new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions { DeliveryCountLimit = limit }))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task DeliveryCountLimit_IsSharedAcrossMembersAndCloseReleases()
    {
        var cluster = new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions { DeliveryCountLimit = 2 });
        await ProduceRecords(cluster, 1);
        await using (InMemoryShareConsumer<string, string> first = CreateConsumer(cluster))
        {
            ShareConsumeResult<string, string> record = await first.PollAsync().FirstAsync();
            await Assert.That(record.DeliveryCount).IsEqualTo(1);
        }

        await using (InMemoryShareConsumer<string, string> second = CreateConsumer(cluster))
        {
            ShareConsumeResult<string, string> record = await second.PollAsync().FirstAsync();
            await Assert.That(record.DeliveryCount).IsEqualTo(2);
            // Close implicitly releases this unacknowledged delivery at the limit.
        }

        await using InMemoryShareConsumer<string, string> third = CreateConsumer(cluster);
        await Assert.That(await third.PollAsync().ToListAsync()).IsEmpty();
        await Assert.That(cluster.GetCommittedShareOffset("workers", new TopicPartition("shared", 0))).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AddDekafInMemory_ClusterOptionsLimitDeliveries(bool viaCallback)
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder => builder.AddShareConsumer<string, string>(consumer => consumer
            .WithBootstrapServers("unused:9092")
            .WithGroupId("workers")
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .SubscribeTo("shared")));
        if (viaCallback)
        {
            services.AddDekafInMemory(options => options.DeliveryCountLimit = 2);
        }
        else
        {
            services.AddDekafInMemory();
            services.AddSingleton(new InMemoryKafkaClusterOptions { DeliveryCountLimit = 2 });
        }

        await using ServiceProvider provider = services.BuildServiceProvider();
        InMemoryKafkaCluster cluster = provider.GetRequiredService<InMemoryKafkaCluster>();
        IKafkaShareConsumer<string, string> consumer = provider.GetRequiredService<IKafkaShareConsumer<string, string>>();
        await ProduceRecords(cluster, 1);

        for (int delivery = 1; delivery <= 2; delivery++)
        {
            ShareConsumeResult<string, string> record = await consumer.PollAsync().FirstAsync();
            await Assert.That(record.DeliveryCount).IsEqualTo(delivery);
            consumer.Acknowledge(record, AcknowledgeType.Release);
            await consumer.CommitAsync();
        }

        await Assert.That(await consumer.PollAsync().ToListAsync()).IsEmpty();
    }

    [Test]
    public async Task AddDekafInMemory_RegisteredClusterOptionsRejectInvalidDeliveryCountLimit()
    {
        var services = new ServiceCollection();
        services.AddDekafInMemory();
        services.AddSingleton(new InMemoryKafkaClusterOptions { DeliveryCountLimit = 0 });
        await using ServiceProvider provider = services.BuildServiceProvider();

        await Assert.That(() => provider.GetRequiredService<InMemoryKafkaCluster>())
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task FailedFaultAcquisition_DoesNotSpendFinalDelivery()
    {
        var cluster = new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions { DeliveryCountLimit = 1 });
        await ProduceRecords(cluster, 1);
        await using InMemoryShareConsumer<string, string> consumer = CreateConsumer(cluster);
        cluster.FaultPlan.Fail(new KafkaFaultScope(KafkaFaultOperation.ShareConsume), new InvalidOperationException("delivery failed"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await consumer.PollAsync().FirstAsync());
        ShareConsumeResult<string, string> record = await consumer.PollAsync().FirstAsync();
        await Assert.That(record.DeliveryCount).IsEqualTo(1);
        consumer.Acknowledge(record, AcknowledgeType.Release);
        await consumer.CommitAsync();
        await Assert.That(await consumer.PollAsync().ToListAsync()).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InactiveLease_CanBeAcquiredByDifferentMemberUnlessAtLimit(bool atLimit)
    {
        var cluster = new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions { DeliveryCountLimit = atLimit ? 1 : 2 });
        await ProduceRecords(cluster, 1);
        var partition = new TopicPartition("shared", 0);
        ShareGroupMemberRegistration first = cluster.RegisterShareGroupMember("workers", "first");
        await Assert.That(cluster.TryAcquireShareRecord("workers", "first", first, partition, 0, out _, out _)).IsTrue();
        cluster.UnregisterShareGroupMember("workers", "first", first);
        ShareGroupMemberRegistration second = cluster.RegisterShareGroupMember("workers", "second");
        bool acquired = cluster.TryAcquireShareRecord("workers", "second", second, partition, 0, out _, out int count);
        await Assert.That(acquired).IsEqualTo(!atLimit);
        if (atLimit)
        {
            await Assert.That(cluster.GetCommittedShareOffset("workers", partition)).IsEqualTo(1);
        }
        else
        {
            await Assert.That(count).IsEqualTo(2);
        }
    }

    [Test]
    public async Task StaleCompletion_DoesNotArchiveReplacementLease()
    {
        var cluster = new InMemoryKafkaCluster();
        await ProduceRecords(cluster, 1);
        var partition = new TopicPartition("shared", 0);
        ShareGroupMemberRegistration first = cluster.RegisterShareGroupMember("workers", "first");
        cluster.TryAcquireShareRecord("workers", "first", first, partition, 0, out InMemoryRecord stale, out _);
        cluster.UnregisterShareGroupMember("workers", "first", first);
        ShareGroupMemberRegistration second = cluster.RegisterShareGroupMember("workers", "second");
        cluster.TryAcquireShareRecord("workers", "second", second, partition, 0, out InMemoryRecord current, out _);
        cluster.CompleteShareRecords("workers", "first", first,
            [new InMemoryShareRecordCompletion(stale, AcknowledgeType.Accept)], 1);
        await Assert.That(cluster.GetCommittedShareOffset("workers", partition)).IsEqualTo(0);
        cluster.ReleaseShareRecords("workers", "second", second, [current]);
        await Assert.That(cluster.TryAcquireShareRecord("workers", "second", second, partition, 0, out _, out int count)).IsTrue();
        await Assert.That(count).IsEqualTo(3);
    }

    [Test]
    public async Task RejectedRecordAfterGap_IsDeadLetteredOnce()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("dead-letters", configs: new Dictionary<string, string>
        {
            ["errors.deadletterqueue.group.enable"] = "true"
        });
        await ProduceRecords(cluster, 2);
        await using var consumer = new InMemoryShareConsumer<string, string>(cluster,
            new InMemoryShareConsumerOptions { AutoOffsetReset = AutoOffsetReset.Earliest, GroupId = "workers", DeadLetterQueueTopic = "dead-letters" });
        consumer.Subscribe("shared");
        List<ShareConsumeResult<string, string>> records = await consumer.PollAsync().ToListAsync();
        consumer.Acknowledge(records[0], AcknowledgeType.Release);
        consumer.Acknowledge(records[1], AcknowledgeType.Reject);
        await consumer.CommitAsync();
        List<ShareConsumeResult<string, string>> redelivered = await consumer.PollAsync().ToListAsync();
        await Assert.That(redelivered.Select(record => record.Offset).ToArray()).IsEquivalentTo([0L]);
        await consumer.CommitAsync();
        await Assert.That(cluster.ReadRecords("dead-letters").Count).IsEqualTo(1);
    }

    [Test]
    public async Task InactiveLeaseAtLimit_SkipsArchivedPrefixAfterStartAdvances()
    {
        var cluster = new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions { DeliveryCountLimit = 1 });
        await ProduceRecords(cluster, 3);
        var partition = new TopicPartition("shared", 0);
        ShareGroupMemberRegistration first = cluster.RegisterShareGroupMember("workers", "first");
        cluster.TryAcquireShareRecord("workers", "first", first, partition, 0, out _, out _);
        ShareGroupMemberRegistration second = cluster.RegisterShareGroupMember("workers", "second");
        cluster.TryAcquireShareRecord("workers", "second", second, partition, 0, out InMemoryRecord acknowledged, out _);
        await Assert.That(acknowledged.Offset).IsEqualTo(1);
        cluster.CompleteShareRecords("workers", "second", second,
            [new InMemoryShareRecordCompletion(acknowledged, AcknowledgeType.Accept)], 1);
        cluster.UnregisterShareGroupMember("workers", "first", first);

        bool acquired = cluster.TryAcquireShareRecord("workers", "second", second, partition, 0, out InMemoryRecord next, out int count);
        await Assert.That(acquired).IsTrue();
        await Assert.That(next.Offset).IsEqualTo(2);
        await Assert.That(count).IsEqualTo(1);
        await Assert.That(cluster.GetCommittedShareOffset("workers", partition)).IsEqualTo(2);
    }

    [Test]
    public async Task Commit_AfterTopicDeletionReleasesRecordState()
    {
        var cluster = new InMemoryKafkaCluster();
        await ProduceRecords(cluster, 1);
        await using InMemoryShareConsumer<string, string> consumer = CreateConsumer(cluster);
        ShareConsumeResult<string, string> record = await consumer.PollAsync().FirstAsync();
        consumer.Acknowledge(record);
        cluster.DeleteTopic("shared");
        await consumer.CommitAsync();
        await consumer.CloseAsync();
        var admin = new InMemoryAdminClient(cluster);
        IReadOnlyDictionary<string, DeleteShareGroupResult> deleted = await admin.DeleteShareGroupsAsync(["workers"]);
        await Assert.That(deleted["workers"].ErrorCode).IsEqualTo(Dekaf.Protocol.ErrorCode.None);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task AdminOffsetMutation_ClearsArchivedRecordsAndDeliveryCounts(bool delete, bool detailed)
    {
        var cluster = new InMemoryKafkaCluster();
        await ProduceRecords(cluster, 2);
        await LeaveAcknowledgementGap(cluster);
        await using var admin = new InMemoryAdminClient(cluster);
        Dekaf.Admin.ShareGroupOffsetAlteration[] offsets =
            [new() { TopicPartition = new("shared", 0), StartOffset = 0 }];
        if (delete)
        {
            if (detailed)
            {
                await admin.DeleteShareGroupOffsetsDetailedAsync("workers", ["shared"]);
            }
            else
            {
                await admin.DeleteShareGroupOffsetsAsync("workers", ["shared"]);
            }
        }
        else if (detailed)
        {
            await admin.AlterShareGroupOffsetsDetailedAsync("workers", offsets);
        }
        else
        {
            await admin.AlterShareGroupOffsetsAsync("workers", offsets);
        }

        await using InMemoryShareConsumer<string, string> replacement = CreateConsumer(cluster);
        List<ShareConsumeResult<string, string>> replayed = await replacement.PollAsync().ToListAsync();
        await Assert.That(replayed.Select(record => record.Offset).ToArray()).IsEquivalentTo([0L, 1L]);
        await Assert.That(replayed.Select(record => record.DeliveryCount).ToArray()).IsEquivalentTo([1, 1]);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task RecreatedTopic_DoesNotInheritShareState(bool deleteById, bool archiveAll)
    {
        var cluster = new InMemoryKafkaCluster();
        await ProduceRecords(cluster, 2);
        if (archiveAll)
        {
            await using InMemoryShareConsumer<string, string> original = CreateConsumer(cluster);
            await original.PollAsync().ToListAsync();
            await original.CommitAsync();
        }
        else
        {
            await LeaveAcknowledgementGap(cluster);
        }

        if (deleteById)
        {
            cluster.DeleteTopic(cluster.DescribeTopics(["shared"])["shared"].TopicId);
        }
        else
        {
            cluster.DeleteTopic("shared");
        }

        await ProduceRecords(cluster, 2);
        await using InMemoryShareConsumer<string, string> replacement = CreateConsumer(cluster);
        List<ShareConsumeResult<string, string>> replayed = await replacement.PollAsync().ToListAsync();
        await Assert.That(replayed.Select(record => record.Offset).ToArray()).IsEquivalentTo([0L, 1L]);
        await Assert.That(replayed.Select(record => record.DeliveryCount).ToArray()).IsEquivalentTo([1, 1]);
    }

    [Test]
    [Arguments(AcknowledgeType.Accept, false)]
    [Arguments(AcknowledgeType.Accept, true)]
    [Arguments(AcknowledgeType.Reject, false)]
    [Arguments(AcknowledgeType.Reject, true)]
    [Arguments(AcknowledgeType.Release, false)]
    [Arguments(AcknowledgeType.Release, true)]
    public async Task RecreatedTopic_StaleAcknowledgementDoesNotCompleteNewLease(AcknowledgeType type, bool withFault)
    {
        var cluster = new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions { DeliveryCountLimit = 2 });
        cluster.CreateTopic("dead-letters", configs: new Dictionary<string, string>
        {
            ["errors.deadletterqueue.group.enable"] = "true"
        });
        await ProduceRecords(cluster, 1);
        await using var consumer = new InMemoryShareConsumer<string, string>(cluster,
            new InMemoryShareConsumerOptions { AutoOffsetReset = AutoOffsetReset.Earliest, GroupId = "workers", DeadLetterQueueTopic = "dead-letters" });
        consumer.Subscribe("shared");
        await using IAsyncEnumerator<ShareConsumeResult<string, string>> poll = consumer.PollAsync().GetAsyncEnumerator();
        await Assert.That(await poll.MoveNextAsync()).IsTrue();
        ShareConsumeResult<string, string> stale = poll.Current;

        cluster.DeleteTopic("shared");
        await ProduceRecords(cluster, 1);
        if (withFault)
        {
            cluster.FaultPlan.PauseNext(new(KafkaFaultOperation.ShareConsume)).Release();
        }

        await Assert.That(await poll.MoveNextAsync()).IsTrue();
        ShareConsumeResult<string, string> current = poll.Current;
        await Assert.That(current.Offset).IsEqualTo(stale.Offset);
        await Assert.That(current.DeliveryCount).IsEqualTo(1);
        consumer.Acknowledge(stale, type);
        consumer.Acknowledge(current, AcknowledgeType.Release);
        if (withFault)
        {
            cluster.FaultPlan.PauseNext(new(KafkaFaultOperation.ShareAcknowledge)).Release();
        }

        await consumer.CommitAsync();

        await Assert.That(cluster.ReadRecords("dead-letters")).IsEmpty();
        await Assert.That(cluster.GetCommittedShareOffset("workers", new("shared", 0))).IsEqualTo(0);
        List<ShareConsumeResult<string, string>> replayed = await consumer.PollAsync().ToListAsync();
        await Assert.That(replayed.Count).IsEqualTo(1);
        await Assert.That(replayed[0].DeliveryCount).IsEqualTo(2);
        consumer.Acknowledge(replayed[0], AcknowledgeType.Reject);
        await consumer.CommitAsync();
        await Assert.That(cluster.ReadRecords("dead-letters").Count).IsEqualTo(1);
        await Assert.That(cluster.GetCommittedShareOffset("workers", new("shared", 0))).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StaleAcquisition_DoesNotCompleteOrReleaseReplacement(bool recreateTopic)
    {
        var cluster = new InMemoryKafkaCluster();
        await ProduceRecords(cluster, 1);
        var partition = new TopicPartition("shared", 0);
        ShareGroupMemberRegistration member = cluster.RegisterShareGroupMember("workers", "member");
        await Assert.That(cluster.TryAcquireShareRecordForFault("workers", "member", member, partition, 0, out InMemoryRecord stale)).IsTrue();
        if (recreateTopic)
        {
            cluster.DeleteTopic("shared");
            await ProduceRecords(cluster, 1);
        }
        else
        {
            cluster.RollbackShareRecordAcquisition("workers", "member", member, partition, stale);
        }

        await Assert.That(cluster.TryAcquireShareRecordForFault("workers", "member", member, partition, 0, out InMemoryRecord current)).IsTrue();
        await Assert.That(cluster.TryCompleteShareRecordAcquisition("workers", "member", member, partition, stale, out _)).IsFalse();
        cluster.RollbackShareRecordAcquisition("workers", "member", member, partition, stale);
        cluster.ReleaseShareRecords("workers", "member", member, [stale]);
        ShareGroupMemberRegistration other = cluster.RegisterShareGroupMember("workers", "other");
        await Assert.That(cluster.TryAcquireShareRecord("workers", "other", other, partition, 0, out _, out _)).IsFalse();
        await Assert.That(cluster.TryCompleteShareRecordAcquisition("workers", "member", member, partition, current, out int count)).IsTrue();
        await Assert.That(count).IsEqualTo(1);
        cluster.ReleaseShareRecords("workers", "member", member, [current]);
        await Assert.That(cluster.TryAcquireShareRecord("workers", "other", other, partition, 0, out _, out count)).IsTrue();
        await Assert.That(count).IsEqualTo(2);
    }

    [Test]
    public async Task Commit_AdvancesEachPartitionAcrossUnorderedAcknowledgements()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("shared", 2);
        cluster.ConfigureShareOffsetReset(new InMemoryShareConsumerOptions { GroupId = "workers", AutoOffsetReset = AutoOffsetReset.Earliest });
        await using var producer = new InMemoryProducer<string, string>(cluster);
        ShareGroupMemberRegistration registration = cluster.RegisterShareGroupMember("workers", "member");
        var completions = new List<InMemoryShareRecordCompletion>();
        for (int partition = 0; partition < 2; partition++)
        {
            var topicPartition = new TopicPartition("shared", partition);
            for (int offset = 0; offset < 3; offset++)
            {
                await producer.ProduceAsync(new Dekaf.Producer.ProducerMessage<string, string>
                {
                    Topic = "shared",
                    Partition = partition,
                    Key = "key",
                    Value = "value"
                });
                cluster.TryAcquireShareRecord("workers", "member", registration, topicPartition, offset, out InMemoryRecord record, out _);
                completions.Add(new(record, AcknowledgeType.Accept));
            }
        }

        completions.Reverse();
        cluster.CompleteShareRecords("workers", "member", registration, completions.ToArray(), completions.Count);
        await Assert.That(cluster.GetCommittedShareOffset("workers", new("shared", 0))).IsEqualTo(3);
        await Assert.That(cluster.GetCommittedShareOffset("workers", new("shared", 1))).IsEqualTo(3);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task LegacyAdminOffsetMutation_RejectsActiveGroupAndPreservesLease(bool delete, bool joinsDuringMutation)
    {
        var cluster = new InMemoryKafkaCluster();
        await ProduceRecords(cluster, 2);
        await using var admin = new InMemoryAdminClient(cluster);
        await admin.AlterShareGroupOffsetsAsync("workers",
            [new() { TopicPartition = new("shared", 0), StartOffset = 1 }]);
        KafkaFaultBarrier? barrier = joinsDuringMutation
            ? cluster.FaultPlan.PauseNext(new(KafkaFaultOperation.Admin, topic: "shared", groupId: "workers"))
            : null;
        Task? pending = null;
        try
        {
            if (barrier is not null)
            {
                pending = MutateAsync();
                await barrier.WaitUntilEnteredAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            }

            await using InMemoryShareConsumer<string, string> first = CreateConsumer(cluster);
            ShareConsumeResult<string, string> acquired = await first.PollAsync().FirstAsync();
            await Assert.That(acquired.Offset).IsEqualTo(1);
            await Assert.That(acquired.DeliveryCount).IsEqualTo(1);
            pending ??= MutateAsync();
            barrier?.Release();
            KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(() => pending);
            await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.NonEmptyGroup);
            await Assert.That(cluster.GetCommittedShareOffset("workers", new("shared", 0))).IsEqualTo(1);

            await using InMemoryShareConsumer<string, string> second = CreateConsumer(cluster);
            await Assert.That(await second.PollAsync().ToListAsync()).IsEmpty();
            first.Acknowledge(acquired, AcknowledgeType.Release);
            await first.CommitAsync();
            ShareConsumeResult<string, string> redelivered = await second.PollAsync().FirstAsync();
            await Assert.That(redelivered.Offset).IsEqualTo(1);
            await Assert.That(redelivered.DeliveryCount).IsEqualTo(2);

            await first.CloseAsync();
            await second.CloseAsync();
            await MutateAsync();
            await using InMemoryShareConsumer<string, string> replacement = CreateConsumer(cluster);
            List<ShareConsumeResult<string, string>> replayed = await replacement.PollAsync().ToListAsync();
            await Assert.That(replayed.Select(record => record.Offset).ToArray()).IsEquivalentTo([0L, 1L]);
            await Assert.That(replayed.Select(record => record.DeliveryCount).ToArray()).IsEquivalentTo([1, 1]);
        }
        finally
        {
            barrier?.Release();
        }

        Task MutateAsync()
        {
            return delete
                ? admin.DeleteShareGroupOffsetsAsync("workers", ["shared"]).AsTask()
                : admin.AlterShareGroupOffsetsAsync("workers",
                    [new ShareGroupOffsetAlteration { TopicPartition = new("shared", 0), StartOffset = 0 }]).AsTask();
        }
    }

    private static async Task LeaveAcknowledgementGap(InMemoryKafkaCluster cluster)
    {
        await using InMemoryShareConsumer<string, string> consumer = CreateConsumer(cluster);
        List<ShareConsumeResult<string, string>> records = await consumer.PollAsync().ToListAsync();
        consumer.Acknowledge(records[0], AcknowledgeType.Release);
        consumer.Acknowledge(records[1], AcknowledgeType.Accept);
        await consumer.CommitAsync();
    }

    private static InMemoryShareConsumer<string, string> CreateConsumer(InMemoryKafkaCluster cluster)
    {
        var consumer = new InMemoryShareConsumer<string, string>(cluster,
            new InMemoryShareConsumerOptions { AutoOffsetReset = AutoOffsetReset.Earliest, GroupId = "workers" });
        consumer.Subscribe("shared");
        return consumer;
    }

    private static async Task ProduceRecords(InMemoryKafkaCluster cluster, int count)
    {
        cluster.ConfigureShareOffsetReset(new InMemoryShareConsumerOptions { GroupId = "workers", AutoOffsetReset = AutoOffsetReset.Earliest });
        await using var producer = new InMemoryProducer<string, string>(cluster);
        for (int index = 0; index < count; index++)
        {
            await producer.ProduceAsync("shared", "key", $"value-{index}");
        }
    }
}
