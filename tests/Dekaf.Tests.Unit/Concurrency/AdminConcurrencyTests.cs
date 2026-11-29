using System.Collections.Concurrent;
using Dekaf.Metadata;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;

namespace Dekaf.Tests.Unit.Concurrency;

/// <summary>
/// Concurrency tests for admin subsystem components: ClusterMetadata snapshot
/// swapping, concurrent metadata reads during updates, and connection pool
/// access patterns used by AdminClient operations.
/// </summary>
[Repeat(5)]
public class AdminConcurrencyTests
{
    private static MetadataResponse CreateMetadataResponse(string clusterId, int topicCount, int partitionCount)
    {
        var brokers = new List<BrokerMetadata>
        {
            new() { NodeId = 0, Host = "broker-0", Port = 9092 },
            new() { NodeId = 1, Host = "broker-1", Port = 9092 },
            new() { NodeId = 2, Host = "broker-2", Port = 9092 }
        };

        var topics = new List<TopicMetadata>();
        for (int t = 0; t < topicCount; t++)
        {
            var partitions = new List<PartitionMetadata>();
            for (int p = 0; p < partitionCount; p++)
            {
                partitions.Add(new PartitionMetadata
                {
                    PartitionIndex = p,
                    LeaderId = p % 3,
                    LeaderEpoch = 1,
                    ReplicaNodes = [0, 1, 2],
                    IsrNodes = [0, 1, 2],
                    OfflineReplicas = [],
                    ErrorCode = ErrorCode.None
                });
            }

            topics.Add(new TopicMetadata
            {
                Name = $"topic-{t}",
                TopicId = Guid.NewGuid(),
                Partitions = partitions,
                ErrorCode = ErrorCode.None,
                IsInternal = false
            });
        }

        return new MetadataResponse
        {
            ClusterId = clusterId,
            ControllerId = 0,
            Brokers = brokers,
            Topics = topics
        };
    }

    [Test]
    public async Task ClusterMetadata_ConcurrentReadDuringUpdate_ReadsConsistentSnapshot()
    {
        // Readers must always see a consistent snapshot. They should never
        // see a partially-updated state. This tests the volatile reference swap.

        var metadata = new ClusterMetadata();
        const int ReaderCount = 8;
        const int UpdateCount = 100;
        var errors = new ConcurrentBag<string>();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Writer: rapidly updates metadata
        var writerTask = Task.Run(() =>
        {
            for (int i = 0; i < UpdateCount; i++)
            {
                MetadataResponse response = CreateMetadataResponse($"cluster-{i}", topicCount: 3, partitionCount: 4);
                metadata.Update(response);
            }
        });

        // Readers: continuously read metadata during updates
        Task[] readerTasks = Enumerable.Range(0, ReaderCount).Select(r => Task.Run(() =>
        {
            while (!writerTask.IsCompleted)
            {
                // Read various properties - all must come from the same snapshot
                IReadOnlyList<TopicInfo> topics = metadata.GetTopics();
                IReadOnlyList<BrokerNode> brokers = metadata.GetBrokers();

                // Consistency check: if topics exist, brokers must also exist
                if (topics.Count > 0 && brokers.Count == 0)
                {
                    errors.Add($"Reader {r}: Topics exist ({topics.Count}) but no brokers");
                }

                // Each topic must have consistent partitions
                foreach (TopicInfo topic in topics)
                {
                    if (topic.Partitions is null || topic.Partitions.Count == 0)
                    {
                        errors.Add($"Reader {r}: Topic {topic.Name} has no partitions");
                    }
                }
            }
        })).ToArray();

        await writerTask;
        await Task.WhenAll(readerTasks);

        await Assert.That(errors).IsEmpty();

        // Final state should reflect the last update
        IReadOnlyList<TopicInfo> finalTopics = metadata.GetTopics();
        await Assert.That(finalTopics.Count).IsEqualTo(3);
    }

    [Test]
    public async Task ClusterMetadata_ConcurrentUpdates_LastWriteWins()
    {
        // Multiple concurrent metadata updates should be serialized by the
        // write lock. The final state should be one of the updates (the last one).

        var metadata = new ClusterMetadata();
        const int WriterCount = 4;
        const int UpdatesPerWriter = 50;
        var allClusterIds = new ConcurrentBag<string>();

        Task[] tasks = Enumerable.Range(0, WriterCount).Select(w => Task.Run(() =>
        {
            for (int i = 0; i < UpdatesPerWriter; i++)
            {
                string clusterId = $"cluster-{w}-{i}";
                allClusterIds.Add(clusterId);
                MetadataResponse response = CreateMetadataResponse(clusterId, topicCount: 2, partitionCount: 2);
                metadata.Update(response);
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        // The final cluster ID must be one that was actually written
        string? finalClusterId = metadata.ClusterId;
        await Assert.That(finalClusterId).IsNotNull();
        await Assert.That(allClusterIds).Contains(finalClusterId!);
    }

    [Test]
    public async Task ClusterMetadata_GetTopic_DuringUpdate_ReturnsNullOrValidTopic()
    {
        // GetTopic should either return null (topic not yet in snapshot)
        // or a valid TopicInfo - never a partially constructed one.

        var metadata = new ClusterMetadata();
        const int Iterations = 200;
        var errors = new ConcurrentBag<string>();

        for (int i = 0; i < Iterations; i++)
        {
            var updateTask = Task.Run(() =>
            {
                MetadataResponse response = CreateMetadataResponse($"cluster-{i}", topicCount: 5, partitionCount: 3);
                metadata.Update(response);
            });

            var readTask = Task.Run(() =>
            {
                TopicInfo? topic = metadata.GetTopic("topic-0");
                if (topic is not null)
                {
                    // If topic exists, it must be fully initialized
                    if (string.IsNullOrEmpty(topic.Name))
                    {
                        errors.Add($"Iteration {i}: Topic has empty name");
                    }

                    if (topic.Partitions is null)
                    {
                        errors.Add($"Iteration {i}: Topic has null partitions");
                    }
                }
            });

            await Task.WhenAll(updateTask, readTask);
        }

        await Assert.That(errors).IsEmpty();
    }

    [Test]
    public async Task ClusterMetadata_ConcurrentGetBroker_ThreadSafe()
    {
        // Multiple threads reading broker info concurrently during updates
        // must all get valid data or null, never corrupt data.
        //
        // NOTE: This test validates thread-safe read access specifically. The metadata
        // is initialized once and only read concurrently — there are no concurrent writers.
        // For concurrent read-during-write scenarios, see
        // ClusterMetadata_ConcurrentReadDuringUpdate_ReadsConsistentSnapshot.

        var metadata = new ClusterMetadata();
        // Initialize with some data
        metadata.Update(CreateMetadataResponse("initial", topicCount: 2, partitionCount: 2));

        const int ReaderCount = 8;
        const int ReadsPerThread = 500;
        var errors = new ConcurrentBag<string>();

        Task[] tasks = Enumerable.Range(0, ReaderCount).Select(r => Task.Run(() =>
        {
            for (int i = 0; i < ReadsPerThread; i++)
            {
                int brokerId = i % 3;
                BrokerNode? broker = metadata.GetBroker(brokerId);

                // Broker should always exist since we initialized metadata
                if (broker is null)
                {
                    errors.Add($"Reader {r}, iteration {i}: Broker {brokerId} is null");
                    continue;
                }

                if (broker.NodeId != brokerId)
                {
                    errors.Add($"Reader {r}, iteration {i}: Expected broker {brokerId}, got {broker.NodeId}");
                }
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        await Assert.That(errors).IsEmpty();
    }

    [Test]
    public async Task ConnectionPool_ConcurrentRegisterBroker_NoCorruption()
    {
        // Multiple threads registering brokers concurrently should not
        // corrupt the internal dictionary.

        var pool = new Dekaf.Networking.ConnectionPool("admin-test");

        try
        {
            const int ThreadCount = 8;
            const int BrokersPerThread = 50;

            Task[] tasks = Enumerable.Range(0, ThreadCount).Select(t => Task.Run(() =>
            {
                for (int i = 0; i < BrokersPerThread; i++)
                {
                    int brokerId = t * BrokersPerThread + i;
                    pool.RegisterBroker(brokerId, $"host-{brokerId}", 9092);
                }
            })).ToArray();

            await Task.WhenAll(tasks);

            // This test verifies that concurrent RegisterBroker calls complete without exceptions.
            // ConnectionPool does not expose a public lookup API, so we cannot assert that all 400
            // registrations are individually reachable — the no-exception guarantee is the primary
            // correctness signal for concurrent registration.
        }
        finally
        {
            await pool.DisposeAsync();
        }
    }

    // NOTE: ConnectionPool_ConcurrentDispose is NOT tested here because
    // ConnectionPool.DisposeAsync has a known race condition where concurrent
    // calls deadlock on the internal SemaphoreSlim. Sequential disposal
    // (tested in ConnectionPoolTests) works correctly. A fix for concurrent
    // disposal should be tracked separately.
}
