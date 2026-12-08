using System.Text;
using Dekaf.Consumer;
using Dekaf.Consumer.DeadLetter;
using Dekaf.Producer;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

public sealed class InMemoryShareDeadLetterQueueTests
{
    private static readonly Dictionary<string, string> s_enabledDeadLetterTopic =
        new()
        {
            ["errors.deadletterqueue.group.enable"] = "true"
        };

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RejectedRecord_IsWrittenToDeadLetterTopicWithContextHeaders(bool copyRecord)
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders");
        cluster.CreateTopic("dlq.orders", configs: s_enabledDeadLetterTopic);
        var producer = new InMemoryProducer<string, string>(cluster);
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = "orders",
            Key = "key",
            Value = "value",
            Headers = new Headers { { "app", "kept" }, { ShareGroupDeadLetterHeaders.GroupKey, "spoofed" } }
        });
        await producer.ProduceAsync("orders", "key", "accepted");
        await using var consumer = new InMemoryShareConsumer<string, string>(cluster, new InMemoryShareConsumerOptions
        {
            AutoOffsetReset = AutoOffsetReset.Earliest,
            GroupId = "workers",
            DeadLetterQueueTopic = "dlq.orders",
            DeadLetterQueueCopyRecord = copyRecord
        });
        consumer.Subscribe("orders");

        await foreach (ShareConsumeResult<string, string> record in consumer.PollAsync())
        {
            consumer.Acknowledge(record, record.Offset == 0 ? AcknowledgeType.Reject : AcknowledgeType.Accept);
            if (record.Offset == 1)
            {
                break;
            }
        }

        await consumer.CommitAsync();

        InMemoryRecord deadLetter = cluster.ReadRecords("dlq.orders").Single();
        await Assert.That(ShareGroupDeadLetterHeaders.TryParse(deadLetter.Headers, out ShareGroupDeadLetterContext context)).IsTrue();
        await Assert.That(context).IsEqualTo(new ShareGroupDeadLetterContext(
            "orders", 0, 0, "workers", 1, "Offset rejected by client."));
        await Assert.That(deadLetter.IsKeyNull).IsEqualTo(!copyRecord);
        await Assert.That(deadLetter.IsValueNull).IsEqualTo(!copyRecord);
        await Assert.That(deadLetter.Headers.Count).IsEqualTo(6);
        await Assert.That(deadLetter.Headers.Any(header => header.Key == "app")).IsFalse();
        if (copyRecord)
        {
            await Assert.That(Encoding.UTF8.GetString(deadLetter.Value)).IsEqualTo("value");
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task StaleReject_DoesNotDeadLetterOrCompleteReplacementLease(bool withFault, bool sameMemberId)
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders");
        cluster.CreateTopic("dlq.orders", configs: s_enabledDeadLetterTopic);
        var producer = new InMemoryProducer<string, string>(cluster);
        await producer.ProduceAsync("orders", "key", "first");
        await producer.ProduceAsync("orders", "key", "replacement");
        await using var consumer = new InMemoryShareConsumer<string, string>(cluster, new InMemoryShareConsumerOptions
        {
            AutoOffsetReset = AutoOffsetReset.Earliest,
            GroupId = "workers",
            MemberId = "first",
            DeadLetterQueueTopic = "dlq.orders"
        });
        consumer.Subscribe("orders");

        // Populate the completion buffer with a valid Reject before reusing it for a stale one.
        ShareConsumeResult<string, string> first = await consumer.PollAsync().FirstAsync();
        consumer.Acknowledge(first, AcknowledgeType.Reject);
        await consumer.CommitAsync();
        await Assert.That(cluster.ReadRecords("dlq.orders").Count).IsEqualTo(1);

        ShareConsumeResult<string, string> stale = await consumer.PollAsync().FirstAsync();
        consumer.Acknowledge(stale, AcknowledgeType.Reject);
        KafkaFaultBarrier? barrier = withFault
            ? cluster.FaultPlan.PauseNext(new KafkaFaultScope(KafkaFaultOperation.ShareAcknowledge,
                "orders", partition: 0, groupId: "workers"))
            : null;
        Task? pendingCommit = withFault ? consumer.CommitAsync().AsTask() : null;
        if (barrier is not null)
        {
            await barrier.WaitUntilEnteredAsync();
        }

        // Invalidate only the cluster registration, retaining the old consumer's pending Reject.
        var registration = (ShareGroupMemberRegistration)typeof(InMemoryShareConsumer<string, string>)
            .GetField("_registration", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(consumer)!;
        cluster.UnregisterShareGroupMember("workers", "first", registration);
        await using var replacement = new InMemoryShareConsumer<string, string>(cluster, new InMemoryShareConsumerOptions
        {
            AutoOffsetReset = AutoOffsetReset.Earliest,
            GroupId = "workers",
            MemberId = sameMemberId ? "first" : "second",
            DeadLetterQueueTopic = "dlq.orders"
        });
        replacement.Subscribe("orders");
        ShareConsumeResult<string, string> current = await replacement.PollAsync().FirstAsync();
        await Assert.That(current.Offset).IsEqualTo(stale.Offset);
        await Assert.That(current.DeliveryCount).IsEqualTo(2);

        if (barrier is not null)
        {
            barrier.Release();
        }

        if (pendingCommit is not null)
        {
            await pendingCommit;
        }
        else
        {
            await consumer.CommitAsync();
        }

        await Assert.That(cluster.ReadRecords("dlq.orders").Count).IsEqualTo(1);
        var partition = new TopicPartition("orders", 0);
        await Assert.That(cluster.GetCommittedShareOffset("workers", partition)).IsEqualTo(1);
        await using var other = new InMemoryShareConsumer<string, string>(cluster,
            new InMemoryShareConsumerOptions { AutoOffsetReset = AutoOffsetReset.Earliest, GroupId = "workers", MemberId = "third" });
        other.Subscribe("orders");
        await Assert.That(await other.PollAsync().ToListAsync()).IsEmpty();

        replacement.Acknowledge(current, AcknowledgeType.Reject);
        await replacement.CommitAsync();
        await replacement.CommitAsync();
        IReadOnlyList<InMemoryRecord> deadLetters = cluster.ReadRecords("dlq.orders");
        await Assert.That(deadLetters.Count).IsEqualTo(2);
        await Assert.That(ShareGroupDeadLetterHeaders.TryParse(deadLetters[1].Headers, out ShareGroupDeadLetterContext context)).IsTrue();
        await Assert.That(context.Offset).IsEqualTo(stale.Offset);
        await Assert.That(context.DeliveryCount).IsEqualTo(2);
        await Assert.That(cluster.GetCommittedShareOffset("workers", partition)).IsEqualTo(2);
    }

    [Test]
    public async Task RejectedRecord_IsNotDeadLetteredWithoutConfiguredTopic()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        await producer.ProduceAsync("orders", "key", "value");
        await using var consumer = new InMemoryShareConsumer<string, string>(cluster, new InMemoryShareConsumerOptions { AutoOffsetReset = AutoOffsetReset.Earliest, GroupId = "workers" });
        consumer.Subscribe("orders");

        await foreach (ShareConsumeResult<string, string> record in consumer.PollAsync())
        {
            consumer.Acknowledge(record, AcknowledgeType.Reject);
            break;
        }

        await consumer.CommitAsync();

        await Assert.That(cluster.ListTopics().Single()).IsEqualTo("orders");
    }

    [Test]
    public async Task MissingDeadLetterTopic_DoesNotFailAcknowledgementWithoutAutoCreate()
    {
        var cluster = new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions { AutoCreateTopics = false });
        cluster.CreateTopic("orders");
        var producer = new InMemoryProducer<string, string>(cluster);
        await producer.ProduceAsync("orders", "key", "value");
        await using var consumer = new InMemoryShareConsumer<string, string>(cluster, new InMemoryShareConsumerOptions
        {
            AutoOffsetReset = AutoOffsetReset.Earliest,
            GroupId = "workers",
            DeadLetterQueueTopic = "dlq.orders"
        });
        consumer.Subscribe("orders");

        await foreach (ShareConsumeResult<string, string> record in consumer.PollAsync())
        {
            consumer.Acknowledge(record, AcknowledgeType.Reject);
            break;
        }

        await consumer.CommitAsync();

        await Assert.That(cluster.ListTopics().Single()).IsEqualTo("orders");
    }

    [Test]
    public async Task MissingDeadLetterTopic_IsNotAutoCreated()
    {
        var cluster = new InMemoryKafkaCluster();
        var producer = new InMemoryProducer<string, string>(cluster);
        await producer.ProduceAsync("orders", "key", "value");
        await using var consumer = new InMemoryShareConsumer<string, string>(cluster, new InMemoryShareConsumerOptions
        {
            AutoOffsetReset = AutoOffsetReset.Earliest,
            GroupId = "workers",
            DeadLetterQueueTopic = "dlq.orders"
        });
        consumer.Subscribe("orders");

        await foreach (ShareConsumeResult<string, string> record in consumer.PollAsync())
        {
            consumer.Acknowledge(record, AcknowledgeType.Reject);
            break;
        }

        await consumer.CommitAsync();

        await Assert.That(cluster.ListTopics().Single()).IsEqualTo("orders");
    }

    [Test]
    [Arguments(null)]
    [Arguments("false")]
    public async Task DeadLetterTopicWithoutGroupEnable_ReceivesNoRecords(string? enabled)
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders");
        cluster.CreateTopic("dlq.orders", configs: enabled is null
            ? null
            : new Dictionary<string, string> { ["errors.deadletterqueue.group.enable"] = enabled });
        var producer = new InMemoryProducer<string, string>(cluster);
        await producer.ProduceAsync("orders", "key", "value");
        await using var consumer = new InMemoryShareConsumer<string, string>(cluster, new InMemoryShareConsumerOptions
        {
            AutoOffsetReset = AutoOffsetReset.Earliest,
            GroupId = "workers",
            DeadLetterQueueTopic = "dlq.orders"
        });
        consumer.Subscribe("orders");

        await foreach (ShareConsumeResult<string, string> record in consumer.PollAsync())
        {
            consumer.Acknowledge(record, AcknowledgeType.Reject);
            break;
        }

        await consumer.CommitAsync();

        await Assert.That(cluster.ReadRecords("dlq.orders")).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RecordReleasedAtDeliveryLimit_IsDeadLetteredOnce(bool copyRecord)
    {
        InMemoryKafkaCluster cluster = await CreateLimitedCluster(deliveryLimit: 2, s_enabledDeadLetterTopic);
        await using InMemoryShareConsumer<string, string> consumer = CreateConsumer(cluster, "first", "dlq.orders", copyRecord);

        for (int delivery = 1; delivery <= 2; delivery++)
        {
            await Assert.That(cluster.ReadRecords("dlq.orders")).IsEmpty();
            ShareConsumeResult<string, string> record = await consumer.PollAsync().FirstAsync();
            consumer.Acknowledge(record, AcknowledgeType.Release);
            await consumer.CommitAsync();
        }

        await Assert.That(await consumer.PollAsync().ToListAsync()).IsEmpty();
        await AssertDeliveryLimitRecord(cluster, deliveryCount: 2, copyRecord);
    }

    [Test]
    public async Task RecordAtDeliveryLimit_IsDeadLetteredWhenConsumerCloses()
    {
        InMemoryKafkaCluster cluster = await CreateLimitedCluster(deliveryLimit: 1, s_enabledDeadLetterTopic);
        await using (InMemoryShareConsumer<string, string> consumer = CreateConsumer(cluster, "first", "dlq.orders"))
        {
            await consumer.PollAsync().FirstAsync();
        }

        await AssertDeliveryLimitRecord(cluster, deliveryCount: 1, copyRecord: false);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task RecordAtDeliveryLimit_IsDeadLetteredAfterItsConsumerLeft(bool copyRecord, bool withFault)
    {
        InMemoryKafkaCluster cluster = await CreateLimitedCluster(deliveryLimit: 1, s_enabledDeadLetterTopic);

        // The next member does not set a dead-letter topic, so the group's setting must still apply.
        await using InMemoryShareConsumer<string, string> configured = CreateConsumer(cluster, "configured", "dlq.orders", copyRecord);
        await AcquireAndLeave(cluster);
        if (withFault)
        {
            cluster.FaultPlan.PauseNext(new KafkaFaultScope(KafkaFaultOperation.ShareConsume)).Release();
        }

        await using InMemoryShareConsumer<string, string> next = CreateConsumer(cluster, "next", deadLetterTopic: null);
        await Assert.That(await next.PollAsync().ToListAsync()).IsEmpty();
        await Assert.That(await next.PollAsync().ToListAsync()).IsEmpty();

        await AssertDeliveryLimitRecord(cluster, deliveryCount: 1, copyRecord);
    }

    [Test]
    public async Task RecordAtDeliveryLimit_CanBeDeadLetteredToItsOwnPartition()
    {
        var cluster = new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions { DeliveryCountLimit = 1 });
        cluster.CreateTopic("orders", configs: s_enabledDeadLetterTopic);
        await new InMemoryProducer<string, string>(cluster).ProduceAsync("orders", "key", "value");
        await using InMemoryShareConsumer<string, string> consumer = CreateConsumer(cluster, "first", "orders", copyRecord: true);
        await AcquireAndLeave(cluster);

        ShareConsumeResult<string, string> deadLetter = await consumer.PollAsync().FirstAsync();

        await Assert.That(deadLetter.Offset).IsEqualTo(1);
        await Assert.That(deadLetter.DeliveryCount).IsEqualTo(1);
        consumer.Acknowledge(deadLetter);
        await consumer.CommitAsync();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task RecordAtDeliveryLimit_IsOnlyArchivedWithoutEnabledDeadLetterTopic(bool configured, bool consumerLeft)
    {
        // Either the group has no dead-letter topic, or the topic does not allow dead-letter writes.
        InMemoryKafkaCluster cluster = await CreateLimitedCluster(
            deliveryLimit: 1,
            configured ? null : s_enabledDeadLetterTopic);
        await using InMemoryShareConsumer<string, string> consumer = CreateConsumer(cluster, "first", configured ? "dlq.orders" : null);
        if (consumerLeft)
        {
            await AcquireAndLeave(cluster);
        }
        else
        {
            consumer.Acknowledge(await consumer.PollAsync().FirstAsync(), AcknowledgeType.Release);
            await consumer.CommitAsync();
        }

        await Assert.That(await consumer.PollAsync().ToListAsync()).IsEmpty();
        await Assert.That(cluster.GetCommittedShareOffset("workers", new TopicPartition("orders", 0))).IsEqualTo(1);
        await Assert.That(cluster.ReadRecords("dlq.orders")).IsEmpty();
    }

    [Test]
    public async Task InvalidDeadLetterTopic_IsRejected()
    {
        await Assert.That(() => new InMemoryShareConsumer<string, string>(new InMemoryKafkaCluster(),
            new InMemoryShareConsumerOptions { AutoOffsetReset = AutoOffsetReset.Earliest, DeadLetterQueueTopic = "__dlq" })).Throws<ArgumentException>();
    }

    private static async Task<InMemoryKafkaCluster> CreateLimitedCluster(
        int deliveryLimit,
        Dictionary<string, string>? deadLetterTopicConfigs)
    {
        var cluster = new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions { DeliveryCountLimit = deliveryLimit });
        cluster.CreateTopic("orders");
        cluster.CreateTopic("dlq.orders", configs: deadLetterTopicConfigs);
        await new InMemoryProducer<string, string>(cluster).ProduceAsync("orders", "key", "value");
        return cluster;
    }

    private static InMemoryShareConsumer<string, string> CreateConsumer(
        InMemoryKafkaCluster cluster,
        string memberId,
        string? deadLetterTopic,
        bool copyRecord = false)
    {
        var consumer = new InMemoryShareConsumer<string, string>(cluster, new InMemoryShareConsumerOptions
        {
            AutoOffsetReset = AutoOffsetReset.Earliest,
            GroupId = "workers",
            MemberId = memberId,
            DeadLetterQueueTopic = deadLetterTopic,
            DeadLetterQueueCopyRecord = copyRecord
        });
        consumer.Subscribe("orders");
        return consumer;
    }

    /// <summary>Delivers the first record to a member that leaves without releasing it.</summary>
    private static async Task AcquireAndLeave(InMemoryKafkaCluster cluster)
    {
        ShareGroupMemberRegistration departed = cluster.RegisterShareGroupMember("workers", "departed");
        bool acquired = cluster.TryAcquireShareRecord(
            "workers", "departed", departed, new TopicPartition("orders", 0), 0, out _, out _);
        await Assert.That(acquired).IsTrue();
        cluster.UnregisterShareGroupMember("workers", "departed", departed);
    }

    private static async Task AssertDeliveryLimitRecord(InMemoryKafkaCluster cluster, int deliveryCount, bool copyRecord)
    {
        InMemoryRecord deadLetter = cluster.ReadRecords("dlq.orders").Single();
        await Assert.That(ShareGroupDeadLetterHeaders.TryParse(deadLetter.Headers, out ShareGroupDeadLetterContext context)).IsTrue();
        await Assert.That(context).IsEqualTo(new ShareGroupDeadLetterContext(
            "orders", 0, 0, "workers", deliveryCount, "Offset delivery count exceeded the threshold."));
        await Assert.That(deadLetter.Headers.Count).IsEqualTo(6);
        await Assert.That(deadLetter.IsKeyNull).IsEqualTo(!copyRecord);
        await Assert.That(deadLetter.IsValueNull).IsEqualTo(!copyRecord);
        if (copyRecord)
        {
            await Assert.That(Encoding.UTF8.GetString(deadLetter.Key)).IsEqualTo("key");
            await Assert.That(Encoding.UTF8.GetString(deadLetter.Value)).IsEqualTo("value");
        }

        await Assert.That(cluster.GetCommittedShareOffset("workers", new TopicPartition("orders", 0))).IsEqualTo(1);
    }
}
