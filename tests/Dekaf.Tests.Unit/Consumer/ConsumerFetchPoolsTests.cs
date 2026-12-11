using System.Collections.Concurrent;
using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;

namespace Dekaf.Tests.Unit.Consumer;

public sealed class ConsumerFetchPoolsTests
{
    private static readonly MethodInfo s_buildFetchRequestTopicsMethod =
        typeof(KafkaConsumer<string, string>).GetMethod(
            "BuildFetchRequestTopics",
            BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Could not find BuildFetchRequestTopics");
    private static readonly MethodInfo s_buildFetchRequestTopicsForConnectionMethod =
        typeof(KafkaConsumer<string, string>).GetMethod(
            "BuildFetchRequestTopicsForConnection",
            BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Could not find BuildFetchRequestTopicsForConnection");
    private static readonly FieldInfo s_fetchRequestTemplateCacheField =
        typeof(KafkaConsumer<string, string>).GetField(
            "_fetchRequestTemplateCache",
            BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Could not find _fetchRequestTemplateCache");
    private static readonly FieldInfo s_fetchPositionsField =
        typeof(KafkaConsumer<string, string>).GetField(
            "_fetchPositions",
            BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Could not find _fetchPositions");

    [Test]
    public async Task ReturnedPendingFetchDataLists_AreClearedBeforeRent()
    {
        var pending = PendingFetchData.Create("topic-a", 0, Array.Empty<RecordBatch>());
        List<PendingFetchData> list = ConsumerFetchPools.RentPendingFetchDataList();
        try
        {
            list.Add(pending);

            ConsumerFetchPools.ReturnPendingFetchDataList(list);

            List<PendingFetchData> returned = ConsumerFetchPools.RentPendingFetchDataList();
            try
            {
                await Assert.That(returned.Count).IsEqualTo(0);
            }
            finally
            {
                ConsumerFetchPools.ReturnPendingFetchDataList(returned);
            }
        }
        finally
        {
            pending.Dispose();
        }
    }

    [Test]
    public async Task ReturnedFetchRequestTopicLists_ClearNestedPartitionLists()
    {
        List<FetchRequestPartition> partitions = ConsumerFetchPools.RentFetchRequestPartitionList(1);
        partitions.Add(new FetchRequestPartition
        {
            Partition = 0,
            FetchOffset = 10,
            PartitionMaxBytes = 1024
        });

        List<FetchRequestTopic> topics = ConsumerFetchPools.RentFetchRequestTopicList(1);
        topics.Add(new FetchRequestTopic
        {
            Topic = "topic-a",
            Partitions = partitions
        });

        ConsumerFetchPools.ReturnFetchRequestTopics(topics);

        await AssertFetchPoolsRentClearedLists();
    }

    [Test]
    public async Task RecyclingList_ReusesEntriesItHeldWhenReturned()
    {
        var list = new ConsumerFetchPools.RecyclingList<FetchRequestPartition>();
        ConsumerFetchPools.AddFetchRequestPartition(list, 0, 10, 1, 1, -1, 1024);
        ConsumerFetchPools.AddFetchRequestPartition(list, 1, 20, 1, 1, -1, 1024);
        FetchRequestPartition first = list[0];
        FetchRequestPartition second = list[1];

        ConsumerFetchPools.RecyclingList<FetchRequestPartition>.Recycle(list);
        ConsumerFetchPools.AddFetchRequestPartition(list, 5, 50, 3, 2, 7, 2048);
        ConsumerFetchPools.RecyclingList<FetchRequestPartition>.Recycle(list);
        ConsumerFetchPools.AddFetchRequestPartition(list, 6, 60, 4, 3, 8, 4096);
        ConsumerFetchPools.AddFetchRequestPartition(list, 7, 70, 5, 4, 9, 8192);
        ConsumerFetchPools.AddFetchRequestPartition(list, 8, 80, 6, 5, 10, 16384);

        await Assert.That(list.Count).IsEqualTo(3);
        await Assert.That(list[0]).IsSameReferenceAs(first);
        await Assert.That(list[1]).IsSameReferenceAs(second);
        await Assert.That(list[2]).IsNotSameReferenceAs(first).And.IsNotSameReferenceAs(second);
        await Assert.That(list[0].Partition).IsEqualTo(6);
        await Assert.That(list[0].FetchOffset).IsEqualTo(60);
        await Assert.That(list[0].CurrentLeaderEpoch).IsEqualTo(4);
        await Assert.That(list[0].LastFetchedEpoch).IsEqualTo(3);
        await Assert.That(list[0].LogStartOffset).IsEqualTo(8);
        await Assert.That(list[0].PartitionMaxBytes).IsEqualTo(4096);
        await Assert.That(list[1].FetchOffset).IsEqualTo(70);
        await Assert.That(list[2].FetchOffset).IsEqualTo(80);
    }

    [Test]
    public async Task BuildFetchRequestTopics_LargeRange_HitsForEqualListAndRebuildsForChangedList()
    {
        await using IKafkaConsumer<string, string> built = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("group-a")
            .Build();
        var consumer = (KafkaConsumer<string, string>)built;
        var partitions = new List<TopicPartition>();
        for (int i = 0; i < 20; i++)
        {
            partitions.Add(new TopicPartition("topic-a", i));
        }

        List<TopicPartition> reordered = [.. partitions];
        reordered.Reverse();
        List<TopicPartition> changed = [.. partitions];
        changed[19] = new TopicPartition("topic-c", 0);

        List<FetchRequestTopic> miss = InvokeBuildFetchRequestTopics(consumer, partitions);
        ConsumerFetchPools.ReturnFetchRequestTopics(miss);
        List<FetchRequestTopic> sameList = InvokeBuildFetchRequestTopics(consumer, partitions);
        string sameListPartitions = GetSortedTopicPartitions(sameList);
        ConsumerFetchPools.ReturnFetchRequestTopics(sameList);
        List<FetchRequestTopic> equalList = InvokeBuildFetchRequestTopics(consumer, reordered);
        string equalListPartitions = GetSortedTopicPartitions(equalList);
        ConsumerFetchPools.ReturnFetchRequestTopics(equalList);
        List<FetchRequestTopic> changedList = InvokeBuildFetchRequestTopics(consumer, changed);
        string changedListPartitions = GetSortedTopicPartitions(changedList);
        ConsumerFetchPools.ReturnFetchRequestTopics(changedList);

        await Assert.That(equalListPartitions).IsEqualTo(sameListPartitions);
        await Assert.That(changedListPartitions).Contains("topic-c:0");
        await Assert.That(changedListPartitions).DoesNotContain("topic-a:19");
        await Assert.That(GetFetchRequestTemplateCacheCount(consumer)).IsEqualTo(1);
    }

    [Test]
    public async Task BuildFetchRequestTopics_CacheMissAndCacheHit_ReturnPooledLists()
    {
        await using IKafkaConsumer<string, string> built = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("group-a")
            .Build();
        var consumer = (KafkaConsumer<string, string>)built;
        var partitions = new List<TopicPartition>
        {
            new("topic-a", 0),
            new("topic-a", 1)
        };

        List<FetchRequestTopic> cacheMissResult = InvokeBuildFetchRequestTopics(consumer, partitions);
        await Assert.That(cacheMissResult[0].Partitions).IsTypeOf<List<FetchRequestPartition>>();
        ConsumerFetchPools.ReturnFetchRequestTopics(cacheMissResult);
        await AssertFetchPoolsRentClearedLists();

        List<FetchRequestTopic> cacheHitResult = InvokeBuildFetchRequestTopics(consumer, partitions);
        await Assert.That(cacheHitResult[0].Partitions).IsTypeOf<List<FetchRequestPartition>>();
        ConsumerFetchPools.ReturnFetchRequestTopics(cacheHitResult);
        await AssertFetchPoolsRentClearedLists();
    }

    [Test]
    public async Task BuildFetchRequestTopics_SubrangeCacheHit_ReturnPooledLists()
    {
        await using IKafkaConsumer<string, string> built = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("group-a")
            .Build();
        var consumer = (KafkaConsumer<string, string>)built;
        List<TopicPartition> partitions = CreateTemplateCachePartitions();

        List<FetchRequestTopic> cacheMissResult = InvokeBuildFetchRequestTopics(consumer, partitions, startIndex: 1, count: 2);
        await Assert.That(cacheMissResult.Sum(static topic => topic.Partitions.Count)).IsEqualTo(2);
        await Assert.That(GetFetchRequestTemplateCacheCount(consumer)).IsEqualTo(1);
        ConsumerFetchPools.ReturnFetchRequestTopics(cacheMissResult);
        await AssertFetchPoolsRentClearedLists();

        List<FetchRequestTopic> cacheHitResult = InvokeBuildFetchRequestTopics(consumer, partitions, startIndex: 1, count: 2);
        await Assert.That(cacheHitResult.Sum(static topic => topic.Partitions.Count)).IsEqualTo(2);
        await Assert.That(GetFetchRequestTemplateCacheCount(consumer)).IsEqualTo(1);
        await Assert.That(cacheHitResult[0].Partitions).IsTypeOf<List<FetchRequestPartition>>();
        ConsumerFetchPools.ReturnFetchRequestTopics(cacheHitResult);
        await AssertFetchPoolsRentClearedLists();
    }

    [Test]
    public async Task BuildFetchRequestTopics_DifferentSubranges_CacheSeparateTemplates()
    {
        await using IKafkaConsumer<string, string> built = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("group-a")
            .Build();
        var consumer = (KafkaConsumer<string, string>)built;
        List<TopicPartition> partitions = CreateTemplateCachePartitions();

        List<FetchRequestTopic> firstRange = InvokeBuildFetchRequestTopics(consumer, partitions, startIndex: 0, count: 2);
        ConsumerFetchPools.ReturnFetchRequestTopics(firstRange);

        List<FetchRequestTopic> secondRange = InvokeBuildFetchRequestTopics(consumer, partitions, startIndex: 2, count: 2);
        ConsumerFetchPools.ReturnFetchRequestTopics(secondRange);

        await Assert.That(GetFetchRequestTemplateCacheCount(consumer)).IsEqualTo(2);
    }

    [Test]
    public async Task BuildFetchRequestTopics_DifferentBrokersWithSameShape_CacheSeparateTemplates()
    {
        await using IKafkaConsumer<string, string> built = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("group-a")
            .Build();
        var consumer = (KafkaConsumer<string, string>)built;
        var brokerOnePartitions = new List<TopicPartition>
        {
            new("topic-a", 0),
            new("topic-a", 1)
        };
        var brokerTwoPartitions = new List<TopicPartition>
        {
            new("topic-b", 0),
            new("topic-b", 1)
        };

        List<FetchRequestTopic> brokerOneResult = InvokeBuildFetchRequestTopics(consumer, brokerOnePartitions, brokerId: 1);
        ConsumerFetchPools.ReturnFetchRequestTopics(brokerOneResult);

        List<FetchRequestTopic> brokerTwoResult = InvokeBuildFetchRequestTopics(consumer, brokerTwoPartitions, brokerId: 2);
        ConsumerFetchPools.ReturnFetchRequestTopics(brokerTwoResult);

        List<FetchRequestTopic> brokerOneHit = InvokeBuildFetchRequestTopics(consumer, brokerOnePartitions, brokerId: 1);
        ConsumerFetchPools.ReturnFetchRequestTopics(brokerOneHit);

        await Assert.That(GetFetchRequestTemplateCacheCount(consumer)).IsEqualTo(2);
    }

    [Test]
    public async Task BuildFetchRequestTopics_RepeatedBuilds_RotatePartitionOrder()
    {
        await using IKafkaConsumer<string, string> built = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("group-a")
            .Build();
        var consumer = (KafkaConsumer<string, string>)built;
        List<TopicPartition> partitions = CreateTemplateCachePartitions();

        List<FetchRequestTopic> first = InvokeBuildFetchRequestTopics(consumer, partitions);
        List<FetchRequestTopic> second = InvokeBuildFetchRequestTopics(consumer, partitions);
        List<FetchRequestTopic> third = InvokeBuildFetchRequestTopics(consumer, partitions);
        List<FetchRequestTopic> fourth = InvokeBuildFetchRequestTopics(consumer, partitions);
        try
        {
            await Assert.That(GetTopicPartitionOrder(first)).IsEqualTo("topic-a:0,topic-a:1,topic-b:0,topic-b:1");
            await Assert.That(GetTopicPartitionOrder(second)).IsEqualTo("topic-a:1,topic-a:0,topic-b:1,topic-b:0");
            await Assert.That(GetTopicPartitionOrder(third)).IsEqualTo("topic-b:0,topic-b:1,topic-a:0,topic-a:1");
            await Assert.That(GetTopicPartitionOrder(fourth)).IsEqualTo("topic-b:1,topic-b:0,topic-a:1,topic-a:0");
        }
        finally
        {
            ConsumerFetchPools.ReturnFetchRequestTopics(first);
            ConsumerFetchPools.ReturnFetchRequestTopics(second);
            ConsumerFetchPools.ReturnFetchRequestTopics(third);
            ConsumerFetchPools.ReturnFetchRequestTopics(fourth);
        }
    }

    [Test]
    public async Task BuildFetchRequestTopics_PreferredReplicaBroker_RotatesIndependently()
    {
        await using IKafkaConsumer<string, string> built = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("group-a")
            .Build();
        var consumer = (KafkaConsumer<string, string>)built;
        var partitions = new List<TopicPartition>
        {
            new("topic-a", 0),
            new("topic-a", 1),
            new("topic-a", 2)
        };

        List<FetchRequestTopic> brokerOneFirst = InvokeBuildFetchRequestTopics(consumer, partitions, brokerId: 1);
        List<FetchRequestTopic> brokerOneSecond = InvokeBuildFetchRequestTopics(consumer, partitions, brokerId: 1);
        List<FetchRequestTopic> brokerTwoFirst = InvokeBuildFetchRequestTopics(consumer, partitions, brokerId: 2);
        try
        {
            await Assert.That(GetPartitionOrder(brokerOneFirst)).IsEqualTo("0,1,2");
            await Assert.That(GetPartitionOrder(brokerOneSecond)).IsEqualTo("1,2,0");
            await Assert.That(GetPartitionOrder(brokerTwoFirst)).IsEqualTo("0,1,2");
        }
        finally
        {
            ConsumerFetchPools.ReturnFetchRequestTopics(brokerOneFirst);
            ConsumerFetchPools.ReturnFetchRequestTopics(brokerOneSecond);
            ConsumerFetchPools.ReturnFetchRequestTopics(brokerTwoFirst);
        }
    }

    [Test]
    public async Task BuildFetchRequestTopics_PrefetchConnections_RotateIndependently()
    {
        await using IKafkaConsumer<string, string> built = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("group-a")
            .Build();
        var consumer = (KafkaConsumer<string, string>)built;
        var partitions = new List<TopicPartition>
        {
            new("topic-a", 0),
            new("topic-a", 1),
            new("topic-a", 2)
        };

        List<FetchRequestTopic> connectionZeroFirst = InvokeBuildFetchRequestTopicsForConnection(consumer, partitions, connectionIndex: 0);
        List<FetchRequestTopic> connectionZeroSecond = InvokeBuildFetchRequestTopicsForConnection(consumer, partitions, connectionIndex: 0);
        List<FetchRequestTopic> connectionOneFirst = InvokeBuildFetchRequestTopicsForConnection(consumer, partitions, connectionIndex: 1);
        try
        {
            await Assert.That(GetPartitionOrder(connectionZeroFirst)).IsEqualTo("0,1,2");
            await Assert.That(GetPartitionOrder(connectionZeroSecond)).IsEqualTo("1,2,0");
            await Assert.That(GetPartitionOrder(connectionOneFirst)).IsEqualTo("0,1,2");
        }
        finally
        {
            ConsumerFetchPools.ReturnFetchRequestTopics(connectionZeroFirst);
            ConsumerFetchPools.ReturnFetchRequestTopics(connectionZeroSecond);
            ConsumerFetchPools.ReturnFetchRequestTopics(connectionOneFirst);
        }
    }

    [Test]
    public async Task BuildFetchRequestTopics_AssignmentChange_ContinuesRoundRobin()
    {
        await using IKafkaConsumer<string, string> built = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("group-a")
            .Build();
        var consumer = (KafkaConsumer<string, string>)built;

        List<FetchRequestTopic> original = InvokeBuildFetchRequestTopics(consumer,
        [
            new TopicPartition("topic-a", 0),
            new TopicPartition("topic-a", 1),
            new TopicPartition("topic-a", 2)
        ]);
        List<FetchRequestTopic> reassigned = InvokeBuildFetchRequestTopics(consumer,
        [
            new TopicPartition("topic-b", 10),
            new TopicPartition("topic-b", 11)
        ]);
        try
        {
            await Assert.That(GetPartitionOrder(original)).IsEqualTo("0,1,2");
            await Assert.That(GetPartitionOrder(reassigned)).IsEqualTo("11,10");
        }
        finally
        {
            ConsumerFetchPools.ReturnFetchRequestTopics(original);
            ConsumerFetchPools.ReturnFetchRequestTopics(reassigned);
        }
    }

    [Test]
    public async Task BuildFetchRequestTopics_FetchSessionReset_UsesNextRotation()
    {
        await using IKafkaConsumer<string, string> built = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("group-a")
            .Build();
        var consumer = (KafkaConsumer<string, string>)built;
        var partitions = new List<TopicPartition>
        {
            new("topic-a", 0),
            new("topic-a", 1),
            new("topic-a", 2)
        };
        var handler = new FetchSessionHandler();

        List<FetchRequestTopic> initialTopics = InvokeBuildFetchRequestTopics(consumer, partitions);
        handler.Build(initialTopics, clusterMetadata: null);
        handler.HandleResponse(new FetchResponse { SessionId = 42, ErrorCode = ErrorCode.None, Responses = [] });
        ConsumerFetchPools.ReturnFetchRequestTopics(initialTopics);

        List<FetchRequestTopic> incrementalTopics = InvokeBuildFetchRequestTopics(consumer, partitions);
        handler.Build(incrementalTopics, clusterMetadata: null);
        handler.HandleError();
        ConsumerFetchPools.ReturnFetchRequestTopics(incrementalTopics);

        List<FetchRequestTopic> resetTopics = InvokeBuildFetchRequestTopics(consumer, partitions);
        try
        {
            FetchSessionBuildResult resetBuild = handler.Build(resetTopics, clusterMetadata: null);

            await Assert.That(resetBuild.IsFull).IsTrue();
            await Assert.That(GetPartitionOrder(resetBuild.Topics)).IsEqualTo("2,0,1");
        }
        finally
        {
            ConsumerFetchPools.ReturnFetchRequestTopics(resetTopics);
        }
    }

    private static List<FetchRequestTopic> InvokeBuildFetchRequestTopics(
        KafkaConsumer<string, string> consumer,
        List<TopicPartition> partitions)
    {
        return InvokeBuildFetchRequestTopics(consumer, partitions, 0, partitions.Count, brokerId: 1);
    }

    private static List<FetchRequestTopic> InvokeBuildFetchRequestTopics(
        KafkaConsumer<string, string> consumer,
        List<TopicPartition> partitions,
        int brokerId)
    {
        return InvokeBuildFetchRequestTopics(consumer, partitions, 0, partitions.Count, brokerId);
    }

    private static List<FetchRequestTopic> InvokeBuildFetchRequestTopics(
        KafkaConsumer<string, string> consumer,
        List<TopicPartition> partitions,
        int startIndex,
        int count,
        int brokerId = 1)
    {
        var fetchPositions = (ConcurrentDictionary<TopicPartition, long>)s_fetchPositionsField.GetValue(consumer)!;
        for (int i = startIndex; i < startIndex + count; i++)
        {
            fetchPositions.TryAdd(partitions[i], 0);
        }

        return (List<FetchRequestTopic>)s_buildFetchRequestTopicsMethod.Invoke(
            consumer,
            [partitions, startIndex, count, brokerId])!;
    }

    private static List<FetchRequestTopic> InvokeBuildFetchRequestTopicsForConnection(
        KafkaConsumer<string, string> consumer,
        List<TopicPartition> partitions,
        int connectionIndex,
        int brokerId = 1)
    {
        var fetchPositions = (ConcurrentDictionary<TopicPartition, long>)s_fetchPositionsField.GetValue(consumer)!;
        for (int i = 0; i < partitions.Count; i++)
        {
            fetchPositions.TryAdd(partitions[i], 0);
        }

        return (List<FetchRequestTopic>)s_buildFetchRequestTopicsForConnectionMethod.Invoke(
            consumer,
            [partitions, 0, partitions.Count, brokerId, connectionIndex])!;
    }

    private static int GetFetchRequestTemplateCacheCount(KafkaConsumer<string, string> consumer)
    {
        object cache = s_fetchRequestTemplateCacheField.GetValue(consumer)
            ?? throw new InvalidOperationException("Fetch request template cache is null");
        return ((System.Collections.ICollection)cache).Count;
    }

    private static List<TopicPartition> CreateTemplateCachePartitions()
    {
        return [
        new("topic-a", 0),
        new("topic-a", 1),
        new("topic-b", 0),
        new("topic-b", 1)
    ];
    }

    private static string GetPartitionOrder(IReadOnlyList<FetchRequestTopic> topics)
    {
        return string.Join(',', topics.SelectMany(static topic => topic.Partitions).Select(static partition => partition.Partition));
    }

    private static string GetSortedTopicPartitions(IReadOnlyList<FetchRequestTopic> topics)
    {
        return string.Join(',', topics
            .SelectMany(static topic => topic.Partitions.Select(partition => $"{topic.Topic}:{partition.Partition}"))
            .Order(StringComparer.Ordinal));
    }

    private static string GetTopicPartitionOrder(IReadOnlyList<FetchRequestTopic> topics)
    {
        return string.Join(',', topics.SelectMany(static topic => topic.Partitions.Select(
            partition => $"{topic.Topic}:{partition.Partition}")));
    }

    private static async Task AssertFetchPoolsRentClearedLists()
    {
        List<FetchRequestTopic> topics = ConsumerFetchPools.RentFetchRequestTopicList(0);
        List<FetchRequestPartition> partitions = ConsumerFetchPools.RentFetchRequestPartitionList(0);

        try
        {
            await Assert.That(topics.Count).IsEqualTo(0);
            await Assert.That(partitions.Count).IsEqualTo(0);
        }
        finally
        {
            topics.Add(new FetchRequestTopic
            {
                Topic = "topic-a",
                Partitions = partitions
            });
            ConsumerFetchPools.ReturnFetchRequestTopics(topics);
        }
    }
}
