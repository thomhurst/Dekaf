using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;

namespace Dekaf.Tests.Integration;

[Category("Redpanda")]
[ClassDataSource<RedpandaTestContainer>(Shared = SharedType.PerTestSession)]
public sealed class RedpandaCompatibilityTests(RedpandaTestContainer redpanda)
{
    [Test]
    public async Task ListConsumerGroups_BeforeListGroupsV5_ReturnsGroupsByProtocol()
    {
        string topic = $"redpanda-listing-{Guid.NewGuid():N}";
        string group = $"redpanda-simple-{Guid.NewGuid():N}";
        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(redpanda.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();
        await admin.CreateTopicsAsync([new NewTopic { Name = topic }]);
        // An offset commit without a member creates a simple consumer group with an empty protocol.
        await admin.AlterConsumerGroupOffsetsAsync(group, [new TopicPartitionOffset(topic, 0, 0)]);

        // Pins the precondition: this broker cannot filter by group type, so the listing
        // below takes the pre-v5 path.
        KafkaException? typeFilter = await Assert.That(async () =>
                await admin.ListGroupsAsync(new ListGroupsOptions { Types = ["classic"] }))
            .Throws<KafkaException>();
        await Assert.That(typeFilter!.ErrorCode).IsEqualTo(ErrorCode.UnsupportedVersion);

        IReadOnlyList<GroupListing> groups = await admin.ListConsumerGroupsAsync();

        GroupListing listed = groups.Single(listing => listing.GroupId == group);
        await Assert.That(listed.ProtocolType).IsEqualTo(string.Empty);
        await Assert.That(listed.GroupType).IsNull();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task SendOffsetsToTransaction_BeforeAddOffsetsToTxnV2_CommitsOrAbortsOffsets(bool commit, CancellationToken cancellationToken)
    {
        // Redpanda offers AddOffsetsToTxn v0-1 only, so this takes the non-flexible encoding
        // that a Kafka 4.x broker (v2-4) never negotiates.
        string topic = $"redpanda-txn-offsets-{Guid.NewGuid():N}";
        string group = $"redpanda-txn-group-{Guid.NewGuid():N}";
        await using IAdminClient admin = Kafka.CreateAdminClient()
            .WithBootstrapServers(redpanda.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();
        await admin.CreateTopicsAsync([new NewTopic { Name = topic }], cancellationToken: cancellationToken);
        var before = new TopicPartitionOffset(topic, 0, 1);
        var after = new TopicPartitionOffset(topic, 0, 7);
        await admin.AlterConsumerGroupOffsetsAsync(group, [before], cancellationToken);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(redpanda.BootstrapServers)
            .WithTransactionalId($"redpanda-txn-{Guid.NewGuid():N}")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        await producer.InitTransactionsAsync(cancellationToken);
        await using (ITransaction<string, string> transaction = producer.BeginTransaction())
        {
            await transaction.ProduceAsync(topic, "key", "value", cancellationToken);
            await transaction.SendOffsetsToTransactionAsync([after], group, cancellationToken);

            if (commit)
            {
                await transaction.CommitAsync(cancellationToken);
            }
            else
            {
                await transaction.AbortAsync(cancellationToken);
            }
        }

        IReadOnlyDictionary<TopicPartition, long> committed = await admin.ListConsumerGroupOffsetsAsync(group, cancellationToken);
        await Assert.That(committed[new TopicPartition(topic, 0)]).IsEqualTo(commit ? after.Offset : before.Offset);
    }
}
