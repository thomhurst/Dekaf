using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Retry;
using Dekaf.Serialization;
using NSubstitute;

namespace Dekaf.Tests.Unit.Consumer;

public sealed class GetOffsetsForTimesTests
{
    private const string Topic = "test-topic";
    private static readonly TopicPartition s_partition0 = new(Topic, 0);
    private static readonly TopicPartition s_partition1 = new(Topic, 1);

    private static readonly TopicPartitionTimestamp[] s_timestamps =
    [
        new(s_partition0, 1_000),
        new(s_partition1, 1_000)
    ];

    [Test]
    public async Task GetOffsetsForTimesAsync_PartitionWithoutLeader_RetriesThenThrows()
    {
        await using var fixture = new Fixture();

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(
            async () => await fixture.Consumer.GetOffsetsForTimesAsync(s_timestamps));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.LeaderNotAvailable);
        await Assert.That(exception.Message).Contains(s_partition1.ToString());
        // Each attempt looks for the leader again, so there is at least one refresh per attempt.
        await Assert.That(fixture.MetadataCalls).IsGreaterThanOrEqualTo(RetryHelper.MaxRetries + 1);
        await Assert.That(fixture.ListOffsetsCalls).IsEqualTo(0);
    }

    [Test]
    public async Task GetOffsetsForTimesAsync_LeaderAppearsOnRetry_ReturnsEveryPartition()
    {
        // The first attempt refreshes once and still finds no leader. The next refresh finds it.
        await using var fixture = new Fixture { LeaderAppearsAtMetadataCall = 2 };

        IReadOnlyDictionary<TopicPartition, long> offsets = await fixture.Consumer.GetOffsetsForTimesAsync(s_timestamps);

        await Assert.That(offsets.Count).IsEqualTo(2);
        await Assert.That(offsets[s_partition0]).IsEqualTo(10L);
        await Assert.That(offsets[s_partition1]).IsEqualTo(11L);
        await Assert.That(fixture.MetadataCalls).IsGreaterThanOrEqualTo(2);
    }

    [Test]
    public async Task GetOffsetsForTimesAsync_ResponseWithoutRequestedPartition_Throws()
    {
        await using var fixture = new Fixture { LeaderAppearsAtMetadataCall = 1, OmittedPartition = 1 };

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(
            async () => await fixture.Consumer.GetOffsetsForTimesAsync(s_timestamps));

        await Assert.That(exception!.Message).Contains(s_partition1.ToString());
        await Assert.That(exception.Message).Contains("missing partition response");
    }

    /// <summary>A consumer of a topic whose partition 0 has a leader and whose partition 1 starts without one.</summary>
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly MetadataManager _metadataManager;

        public Fixture()
        {
            IConnectionPool pool = Substitute.For<IConnectionPool>();
            IKafkaConnection connection = Substitute.For<IKafkaConnection>();

            pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
                .Returns(new ValueTask<IKafkaConnection>(connection));
            pool.GetConnectionAsync(1, Arg.Any<CancellationToken>())
                .Returns(new ValueTask<IKafkaConnection>(connection));
            pool.GetConnectionByIndexAsync(1, 0, Arg.Any<CancellationToken>())
                .Returns(new ValueTask<IKafkaConnection>(connection));

            connection.SendAsync<MetadataRequest, MetadataResponse>(
                    Arg.Any<MetadataRequest>(),
                    Arg.Any<short>(),
                    Arg.Any<CancellationToken>())
                .Returns(_ => new ValueTask<MetadataResponse>(
                    CreateMetadataResponse(partition1HasLeader: ++MetadataCalls >= LeaderAppearsAtMetadataCall)));

            connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                    Arg.Any<ListOffsetsRequest>(),
                    Arg.Any<short>(),
                    Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    ListOffsetsCalls++;
                    return new ValueTask<ListOffsetsResponse>(CreateListOffsetsResponse(call.Arg<ListOffsetsRequest>()));
                });

            _metadataManager = new MetadataManager(pool, ["localhost:9092"]);
            _metadataManager.SetApiVersion(
                ApiKey.ListOffsets,
                ListOffsetsRequest.LowestSupportedVersion,
                ListOffsetsRequest.HighestSupportedVersion);
            SetField(_metadataManager, "_metadataApiVersion", MetadataRequest.HighestSupportedVersion);
            _metadataManager.Metadata.Update(CreateMetadataResponse(partition1HasLeader: false));

            Consumer = new KafkaConsumer<string, string>(
                new ConsumerOptions
                {
                    BootstrapServers = ["localhost:9092"],
                    ClientId = "test-consumer",
                    RetryBackoffMs = 1,
                    RetryBackoffMaxMs = 1
                },
                Serializers.String,
                Serializers.String,
                pool,
                _metadataManager);
            SetField(Consumer, "_initialized", true);
        }

        public KafkaConsumer<string, string> Consumer
        {
            get;
        }

        public int LeaderAppearsAtMetadataCall
        {
            get; init;
        } = int.MaxValue;

        public int? OmittedPartition
        {
            get; init;
        }

        public int MetadataCalls
        {
            get; private set;
        }

        public int ListOffsetsCalls
        {
            get; private set;
        }

        public async ValueTask DisposeAsync()
        {
            await Consumer.DisposeAsync();
            await _metadataManager.DisposeAsync();
        }

        private ListOffsetsResponse CreateListOffsetsResponse(ListOffsetsRequest request)
        {
            return new()
            {
                Topics =
                [
                    .. request.Topics.Select(topic => new ListOffsetsResponseTopic
                    {
                        Name = topic.Name,
                        Partitions =
                        [
                            .. topic.Partitions
                                .Where(partition => partition.PartitionIndex != OmittedPartition)
                                .Select(partition => new ListOffsetsResponsePartition
                                {
                                    PartitionIndex = partition.PartitionIndex,
                                    ErrorCode = ErrorCode.None,
                                    Offset = 10 + partition.PartitionIndex
                                })
                        ]
                    })
                ]
            };
        }

        private static MetadataResponse CreateMetadataResponse(bool partition1HasLeader)
        {
            return new()
            {
                ClusterId = "test-cluster",
                ControllerId = 1,
                Brokers =
                [
                    new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }
                ],
                Topics =
                [
                    new TopicMetadata
                    {
                        ErrorCode = ErrorCode.None,
                        Name = Topic,
                        Partitions =
                        [
                            CreatePartition(0, hasLeader: true),
                            CreatePartition(1, partition1HasLeader)
                        ]
                    }
                ]
            };
        }

        private static PartitionMetadata CreatePartition(int index, bool hasLeader)
        {
            return new()
            {
                ErrorCode = hasLeader ? ErrorCode.None : ErrorCode.LeaderNotAvailable,
                PartitionIndex = index,
                LeaderId = hasLeader ? 1 : -1,
                LeaderEpoch = hasLeader ? 2 : 1,
                ReplicaNodes = [1],
                IsrNodes = [1]
            };
        }

        private static void SetField<T>(T target, string name, object value)
            where T : class
        {
            FieldInfo field = typeof(T).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new InvalidOperationException($"{name} field not found");

            field.SetValue(target, value);
        }
    }
}
