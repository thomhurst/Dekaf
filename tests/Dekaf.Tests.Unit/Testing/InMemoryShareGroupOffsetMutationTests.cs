using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

public class InMemoryShareGroupOffsetMutationTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ActiveGroup_ThrowsWithoutChangingOffsets_ThenSucceedsAfterClose(bool delete)
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders");
        await using IAdminClient admin = new InMemoryAdminClient(cluster);
        var partition = new TopicPartition("orders", 0);
        await admin.AlterShareGroupOffsetsAsync("group", [new() { TopicPartition = partition, StartOffset = 7 }]);
        await using var consumer = new InMemoryShareConsumer<string, string>(cluster,
            new InMemoryShareConsumerOptions { GroupId = "group" });
        consumer.Subscribe("orders");

        GroupException? exception = await Assert.ThrowsAsync<GroupException>(() => MutateAsync());

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.NonEmptyGroup);
        await Assert.That(exception.GroupId).IsEqualTo("group");
        await Assert.That(cluster.GetShareGroupOffsets("group")[partition]).IsEqualTo(7);
        await consumer.CloseAsync();
        await MutateAsync();
        IReadOnlyDictionary<TopicPartition, long> stored = cluster.GetShareGroupOffsets("group");
        if (delete)
        {
            await Assert.That(stored).IsEmpty();
        }
        else
        {
            await Assert.That(stored[partition]).IsEqualTo(42);
        }

        Task MutateAsync()
        {
            return delete
                ? admin.DeleteShareGroupOffsetsAsync("group", ["orders"]).AsTask()
                : admin.AlterShareGroupOffsetsAsync("group", [new() { TopicPartition = partition, StartOffset = 42 }]).AsTask();
        }
    }

    [Test]
    [Arguments("missing", 0)]
    [Arguments("orders", 1)]
    public async Task Alter_MissingPartition_ThrowsWithoutStoringOffset(string topic, int partition)
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders");
        await using IAdminClient admin = new InMemoryAdminClient(cluster);

        GroupException? exception = await Assert.ThrowsAsync<GroupException>(() => admin.AlterShareGroupOffsetsAsync("group",
            [new() { TopicPartition = new(topic, partition), StartOffset = 42 }]).AsTask());

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(exception.GroupId).IsEqualTo("group");
        await Assert.That(cluster.GetShareGroupOffsets("group")).IsEmpty();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task Alter_NegativeOffset_ThrowsWithoutChangingOffsets(bool detailed, bool mixed)
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders", 2);
        await using IAdminClient admin = new InMemoryAdminClient(cluster);
        var first = new TopicPartition("orders", 0);
        var second = new TopicPartition("orders", 1);
        await admin.AlterShareGroupOffsetsAsync("group",
            [new() { TopicPartition = first, StartOffset = 7 }, new() { TopicPartition = second, StartOffset = 8 }]);
        ShareGroupOffsetAlteration[] offsets = mixed
            ? [new() { TopicPartition = first, StartOffset = 42 }, new() { TopicPartition = second, StartOffset = -1 }]
            : [new() { TopicPartition = second, StartOffset = -1 }];

        ArgumentOutOfRangeException? exception = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        {
            if (detailed)
            {
                await admin.AlterShareGroupOffsetsDetailedAsync("group", offsets);
            }
            else
            {
                await admin.AlterShareGroupOffsetsAsync("group", offsets);
            }
        });

        await Assert.That(exception!.ParamName).IsEqualTo("offsets");
        IReadOnlyDictionary<TopicPartition, long> stored = cluster.GetShareGroupOffsets("group");
        await Assert.That(stored[first]).IsEqualTo(7);
        await Assert.That(stored[second]).IsEqualTo(8);
    }

    [Test]
    [Arguments("group", "missing", ErrorCode.UnknownTopicOrPartition)]
    [Arguments("absent", "orders", ErrorCode.GroupIdNotFound)]
    public async Task Delete_InvalidGroupOrTopic_ThrowsWithoutDeletingOffsets(string group, string topic, ErrorCode expected)
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders");
        await using IAdminClient admin = new InMemoryAdminClient(cluster);
        var partition = new TopicPartition("orders", 0);
        await admin.AlterShareGroupOffsetsAsync("group", [new() { TopicPartition = partition, StartOffset = 7 }]);

        GroupException? exception = await Assert.ThrowsAsync<GroupException>(() => admin.DeleteShareGroupOffsetsAsync(group, [topic]).AsTask());

        await Assert.That(exception!.ErrorCode).IsEqualTo(expected);
        await Assert.That(exception.GroupId).IsEqualTo(group);
        await Assert.That(cluster.GetShareGroupOffsets("group")[partition]).IsEqualTo(7);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CancellationDuringFault_PreventsMutation(bool delete)
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders");
        await using IAdminClient admin = new InMemoryAdminClient(cluster);
        var partition = new TopicPartition("orders", 0);
        await admin.AlterShareGroupOffsetsAsync("group", [new() { TopicPartition = partition, StartOffset = 7 }]);
        KafkaFaultBarrier barrier = cluster.FaultPlan.PauseNext(new KafkaFaultScope(KafkaFaultOperation.Admin, "orders", groupId: "group"));
        using var cancellation = new CancellationTokenSource();
        Task pending = delete
            ? admin.DeleteShareGroupOffsetsAsync("group", ["orders"], cancellation.Token).AsTask()
            : admin.AlterShareGroupOffsetsAsync("group", [new() { TopicPartition = partition, StartOffset = 42 }], cancellation.Token).AsTask();
        try
        {
            await barrier.WaitUntilEnteredAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            cancellation.Cancel();
            await Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(10))).Throws<OperationCanceledException>();
            await Assert.That(cluster.GetShareGroupOffsets("group")[partition]).IsEqualTo(7);
        }
        finally
        {
            barrier.Release();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MixedBatch_AppliesValidEntriesAndThrowsFirstError(bool delete)
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic("orders", 2);
        cluster.CreateTopic("retained");
        await using IAdminClient admin = new InMemoryAdminClient(cluster);
        ShareGroupOffsetAlteration[] valid =
        [
            new() { TopicPartition = new("orders", 0), StartOffset = 7 },
            new() { TopicPartition = new("orders", 1), StartOffset = 8 },
            new() { TopicPartition = new("retained", 0), StartOffset = 9 }
        ];
        await admin.AlterShareGroupOffsetsAsync("group", valid);

        GroupException? exception = await Assert.ThrowsAsync<GroupException>(() => delete
            ? admin.DeleteShareGroupOffsetsAsync("group", ["missing", "orders"]).AsTask()
            : admin.AlterShareGroupOffsetsAsync("group",
                [new() { TopicPartition = new("missing", 0), StartOffset = 0 },
                 new() { TopicPartition = new("orders", 0), StartOffset = 42 },
                 new() { TopicPartition = new("orders", 2), StartOffset = 0 }]).AsTask());

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(exception.GroupId).IsEqualTo("group");
        IReadOnlyDictionary<TopicPartition, long> stored = cluster.GetShareGroupOffsets("group");
        await Assert.That(stored[new("retained", 0)]).IsEqualTo(9);
        if (delete)
        {
            await Assert.That(stored.Count).IsEqualTo(1);
        }
        else
        {
            await Assert.That(stored[new("orders", 0)]).IsEqualTo(42);
            await Assert.That(stored[new("orders", 1)]).IsEqualTo(8);
        }
    }
}
