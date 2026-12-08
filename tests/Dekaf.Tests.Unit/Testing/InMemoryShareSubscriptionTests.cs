using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Extensions.DependencyInjection;
using Dekaf.Extensions.Hosting;
using Dekaf.Producer;
using Dekaf.ShareConsumer;
using Dekaf.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dekaf.Tests.Unit.Testing;

public sealed class InMemoryShareSubscriptionTests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task AddDekafInMemory_KeepsConfiguredTopicsAndLaterPartitionCount(bool keyed, bool calledTwice)
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder =>
        {
            if (keyed)
            {
                builder.AddShareConsumer<string, string>("worker", Configure);
            }
            else
            {
                builder.AddShareConsumer<string, string>(Configure);
            }
        });
        services.AddDekafInMemory();
        if (calledTwice)
        {
            services.AddDekafInMemory();
        }

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKafkaShareConsumer<string, string> consumer = keyed
            ? provider.GetRequiredKeyedService<IKafkaShareConsumer<string, string>>("worker")
            : provider.GetRequiredService<IKafkaShareConsumer<string, string>>();
        InMemoryKafkaCluster cluster = provider.GetRequiredService<InMemoryKafkaCluster>();

        await Assert.That(consumer.Subscription).IsEquivalentTo(["orders", "payments"]);
        await Assert.That(cluster.ListTopics()).IsEmpty();

        cluster.CreateTopic("orders", partitionCount: 3);
        await Assert.That(cluster.GetTopicPartitions("orders")).Count().IsEqualTo(3);
        await ProduceToEachPartitionAsync(cluster, "orders", partitionCount: 3);

        // Poll directly: the poll must find the new topic without an Assignment query.
        List<ShareConsumeResult<string, string>> records = await consumer.PollAsync().ToListAsync();
        await Assert.That(records.Select(record => record.Partition)).IsEquivalentTo([0, 1, 2]);
        await Assert.That(consumer.Assignment).Count().IsEqualTo(3);

        static void Configure(ShareConsumerBuilder<string, string> builder)
        {
            builder.WithBootstrapServers("unused:9092")
                .WithGroupId("orders-service")
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .SubscribeTo("orders")
                .SubscribeTo("payments");
        }
    }

    [Test]
    public async Task AddDekafInMemory_HostedShareConsumerKeepsConfiguredTopics()
    {
        var services = new ServiceCollection();
        services.AddDekaf(builder => builder.AddShareConsumerService<OrdersWorker, string, string>(consumer => consumer
            .WithBootstrapServers("unused:9092")
            .WithGroupId("orders-service")
            .SubscribeTo("orders")));
        services.AddDekafInMemory();
        await using ServiceProvider provider = services.BuildServiceProvider();

        OrdersWorker worker = provider.GetServices<IHostedService>().OfType<OrdersWorker>().Single();
        InMemoryKafkaCluster cluster = provider.GetRequiredService<InMemoryKafkaCluster>();

        await Assert.That(worker.Client.Subscription).IsEquivalentTo(["orders"]);
        cluster.CreateTopic("orders", partitionCount: 3);
        await Assert.That(worker.Client.Assignment).Count().IsEqualTo(3);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MissingTopic_IsAcceptedWithoutAutoCreation(bool autoCreate)
    {
        var cluster = new InMemoryKafkaCluster(new InMemoryKafkaClusterOptions { AutoCreateTopics = autoCreate });
        await using var consumer = new InMemoryShareConsumer<string, string>(cluster);

        consumer.Subscribe("orders");

        await Assert.That(await consumer.PollAsync().ToListAsync()).IsEmpty();
        await Assert.That(consumer.Subscription).IsEquivalentTo(["orders"]);
        await Assert.That(consumer.Assignment).IsEmpty();
        await Assert.That(cluster.ListTopics()).IsEmpty();
    }

    [Test]
    [Arguments(null)]
    [Arguments(AutoOffsetReset.Earliest)]
    [Arguments(AutoOffsetReset.Latest)]
    [Arguments(AutoOffsetReset.ByDuration)]
    public async Task TopicCreatedAfterPoll_DeliversItsFirstRecords(AutoOffsetReset? policy)
    {
        var cluster = new InMemoryKafkaCluster();
        await using var consumer = new InMemoryShareConsumer<string, string>(cluster, new()
        {
            AutoOffsetReset = policy,
            AutoOffsetResetDuration = policy == AutoOffsetReset.ByDuration ? TimeSpan.FromHours(1) : null
        });
        consumer.Subscribe("orders");
        await Assert.That(await consumer.PollAsync().ToListAsync()).IsEmpty();

        cluster.CreateTopic("orders", partitionCount: 3);
        await ProduceToEachPartitionAsync(cluster, "orders", partitionCount: 3);

        List<ShareConsumeResult<string, string>> records = await consumer.PollAsync().ToListAsync();
        await Assert.That(records.Select(record => record.Partition)).IsEquivalentTo([0, 1, 2]);
    }

    [Test]
    public async Task TopicCreatedBeforeFirstPoll_UsesLatestAtFirstPoll()
    {
        var cluster = new InMemoryKafkaCluster();
        await using var consumer = new InMemoryShareConsumer<string, string>(cluster);
        consumer.Subscribe("orders");
        await using var producer = new InMemoryProducer<string, string>(cluster);

        await producer.ProduceAsync("orders", "key", "before-poll");
        await Assert.That(await consumer.PollAsync().ToListAsync()).IsEmpty();
        await producer.ProduceAsync("orders", "key", "after-poll");

        await Assert.That((await consumer.PollAsync().SingleAsync()).Value).IsEqualTo("after-poll");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DeletedGroupState_IsNotRestoredWhenTopicIsCreated(bool deleteGroup)
    {
        var cluster = new InMemoryKafkaCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        var options = new InMemoryShareConsumerOptions { GroupId = "workers" };
        await using (var first = new InMemoryShareConsumer<string, string>(cluster, options))
        {
            first.Subscribe("orders");
            await Assert.That(await first.PollAsync().ToListAsync()).IsEmpty();
        }

        if (deleteGroup)
        {
            await admin.DeleteShareGroupsAsync(["workers"]);
        }
        else
        {
            cluster.DeleteShareGroupOffsets("workers", "orders");
        }

        await using var producer = new InMemoryProducer<string, string>(cluster);
        await producer.ProduceAsync("orders", "key", "before-poll");
        await using var second = new InMemoryShareConsumer<string, string>(cluster, options);
        second.Subscribe("orders");

        await Assert.That(await second.PollAsync().ToListAsync()).IsEmpty();
    }

    [Test]
    public async Task Expansion_DiscoversNewPartitionsAndKeepsPendingRecords()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders");
        await using var admin = new InMemoryAdminClient(cluster);
        await using InMemoryShareConsumer<string, string> consumer = CreateEarliestConsumer(cluster);
        consumer.Subscribe("orders");
        await ProduceToEachPartitionAsync(cluster, "orders", partitionCount: 1);
        ShareConsumeResult<string, string> pending = (await consumer.PollAsync().ToListAsync()).Single();

        await admin.CreatePartitionsAsync(new Dictionary<string, int> { ["orders"] = 2 });
        await Assert.That(consumer.Assignment).Count().IsEqualTo(2);
        consumer.Acknowledge(pending);
        await using var producer = new InMemoryProducer<string, string>(cluster);
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = "orders",
            Partition = 1,
            Key = "key",
            Value = "added"
        });

        await Assert.That((await consumer.PollAsync().SingleAsync()).Value).IsEqualTo("added");
    }

    [Test]
    public async Task DeletedTopic_LeavesAssignmentUntilItIsCreatedAgain()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders", partitionCount: 2);
        await using InMemoryShareConsumer<string, string> consumer = CreateEarliestConsumer(cluster);
        consumer.Subscribe("orders");

        cluster.DeleteTopic("orders");
        await Assert.That(consumer.Assignment).IsEmpty();
        await Assert.That(consumer.Subscription).IsEquivalentTo(["orders"]);
        cluster.CreateTopic("orders", partitionCount: 3);

        await Assert.That(consumer.Assignment).Count().IsEqualTo(3);
    }

    [Test]
    public async Task Fault_AppliesToTopicCreatedAfterSubscription()
    {
        var cluster = new InMemoryKafkaCluster();
        await using InMemoryShareConsumer<string, string> consumer = CreateEarliestConsumer(cluster);
        consumer.Subscribe("orders");
        cluster.FaultPlan.Fail(
            new KafkaFaultScope(KafkaFaultOperation.ShareConsume, "orders", 0, "workers"),
            new KafkaException("planned"));
        await Assert.That(await consumer.PollAsync().ToListAsync()).IsEmpty();

        cluster.CreateTopic("orders");
        await ProduceToEachPartitionAsync(cluster, "orders", partitionCount: 1);

        await Assert.That(async () => await consumer.PollAsync().ToListAsync()).Throws<KafkaException>();
        await Assert.That(await consumer.PollAsync().ToListAsync()).Count().IsEqualTo(1);
    }

    private static InMemoryShareConsumer<string, string> CreateEarliestConsumer(InMemoryKafkaCluster cluster)
    {
        return new InMemoryShareConsumer<string, string>(cluster, new()
        {
            GroupId = "workers",
            AutoOffsetReset = AutoOffsetReset.Earliest
        });
    }

    private static async Task ProduceToEachPartitionAsync(InMemoryKafkaCluster cluster, string topic, int partitionCount)
    {
        await using var producer = new InMemoryProducer<string, string>(cluster);
        for (int partition = 0; partition < partitionCount; partition++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Partition = partition,
                Key = "key",
                Value = $"value-{partition}"
            });
        }
    }

    private sealed class OrdersWorker(IKafkaShareConsumer<string, string> consumer)
        : KafkaShareConsumerService<string, string>(consumer, NullLogger.Instance)
    {
        public IKafkaShareConsumer<string, string> Client
        {
            get;
        } = consumer;

        protected override IEnumerable<string> Topics => ["orders"];

        protected override ValueTask ProcessAsync(ShareConsumeResult<string, string> result, CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }
    }
}
